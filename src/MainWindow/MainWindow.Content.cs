using System.IO;
using System.Net.Http;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private void InitializeLabels()
    {
        LaunchLabel.Text = _text.Get("launch");
        RepositoryPicker.ApplyLocalization(_text);
        RepositoryPickerPanel.ApplyLocalization(_text);
        ConsolePane.ApplyLocalization(_text);
        ParamsFlyout.ApplyLocalization(_text);
        ApplyDashboardShortcutLocalization();
        string settings = _text.Get("settings");
        AutomationProperties.SetName(SettingsButton, settings);
        ToolTipService.SetToolTip(SettingsButton, settings);
        AutomationProperties.SetName(LaunchButton, LaunchLabel.Text);
        string forceStopLabel = _text.Get("launchForceStop");
        ForceStopLabel.Text = forceStopLabel;
        AutomationProperties.SetName(ForceStopButton, forceStopLabel);
        ToolTipService.SetToolTip(ForceStopButton, forceStopLabel);
        string paramsLabel = _text.Get("paramsFlyoutHeading");
        AutomationProperties.SetName(ParamsButton, paramsLabel);
        ToolTipService.SetToolTip(ParamsButton, paramsLabel);
        string consoleLabel = _text.Get("consoleHeading");
        AutomationProperties.SetName(ConsoleButton, consoleLabel);
        ToolTipService.SetToolTip(ConsoleButton, consoleLabel);
    }

    private void ApplyConfiguration(LauncherConfiguration config, bool deferPanelLoad = false)
    {
        _configuration = config;
        RefreshRepositoryList(deferPanelLoad);
        ApplyStageAppearance();
        UpdateGreeting();
        UpdateLaunchHint();
        UpdateLaunchAvailability();
    }

    private async Task RefreshConfigurationAsync(CancellationToken cancellation)
    {
        try
        {
            var config = await LauncherConfiguration.FetchAsync(cancellation);
            if (config is null || _closed)
                return;

            // Avoid rebuilding the list while the user is picking an item.
            if (RepositoryPicker.IsOpen)
            {
                void OnClosed(object? sender, EventArgs args)
                {
                    RepositoryPicker.SelectionChanged -= OnClosed;
                    if (!_closed)
                        ApplyConfiguration(config);
                }
                RepositoryPicker.SelectionChanged += OnClosed;
            }
            else
                ApplyConfiguration(config);

            if (Uri.TryCreate(config.Background.ImageUrl, UriKind.Absolute, out var uri) &&
                uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo))
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                attempt.CancelAfter(TimeSpan.FromSeconds(8));
                var data = await LauncherData.GetAsync(uri, 8 * 1024 * 1024, attempt.Token);
                if (_closed)
                    return;
                var image = await DecodeImageAsync(data, 1440);
                if (!_closed && image is not null)
                {
                    BackdropImage.Source = image;
                    ApplyStageAppearance();
                    if (!_reduceMotion && BackdropLayer.Visibility == Visibility.Visible)
                        AnimateEntrance(BackdropLayer, TimeSpan.Zero);
                }
            }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            // The built-in configuration keeps the window useful while the console is offline.
        }
    }

    private void UpdateGreeting()
    {
        var greeting = _text.Get(DateTime.Now.Hour switch
        {
            < 5 => "greetingLateNight",
            < 11 => "greetingMorning",
            < 14 => "greetingNoon",
            < 18 => "greetingAfternoon",
            < 23 => "greetingEvening",
            _ => "greetingLateNight",
        });
        if (GreetingText.Text != greeting)
        {
            bool animate = !_reduceMotion && GreetingText.IsLoaded && GreetingText.Text.Length != 0;
            GreetingText.Text = greeting;
            // 只位移、不淡入：这个元素在时段切换/登录重播时会被反复重放，
            // 窗口被遮挡时动画时钟会停，淡入就冻在半透明值上再也回不来。
            // GreetingPanel / ControlPanel / TitleBarContent 早就是 fadeFrom: 1，
            // 这里和 GreetingIdentity 是当时漏掉的两处。
            if (animate)
                AnimateEntrance(GreetingText, TimeSpan.Zero, fadeFrom: 1);
        }
    }

    /// <summary>
    /// 主界面副标题重算：没有瞬时提示时显示「构建版本 · 游戏路径 · 预热状态」三段
    /// （构建见 <see cref="ComposeLaunchStatus"/>）。切换仓库 / 参数变化都会走到这里，
    /// 于是瞬时提示（"游戏运行中" 之类）在这时让位给状态行，与以前"清掉提示"的语义一致。
    /// </summary>
    private void UpdateLaunchHint()
    {
        if (LaunchHint is null || _launchLoadingScreenOpen || _inlineLaunchLoading)
            return;
        // 预检拦下来的提示要留到用户处理为止（_launchHintSticky），别被一次状态重算冲掉。
        if (!_launchHintSticky)
            _launchHintOverride = null;
        RenderLaunchHint(_launchHintOverride ?? ComposeLaunchStatus());
    }

    private void SetLaunchHint(string? hint)
    {
        _launchHintSticky = false;
        _launchHintOverride = string.IsNullOrWhiteSpace(hint) ? null : hint;
        RenderLaunchHint(_launchHintOverride ?? ComposeLaunchStatus());
    }

    /// <summary>像「先指定游戏目录」这种要等用户处理的提示：状态重算不会把它冲掉。</summary>
    private void SetLaunchHintSticky(string hint)
    {
        _launchHintSticky = true;
        _launchHintOverride = hint;
        RenderLaunchHint(hint);
    }

    private static async Task<ImageSource?> DecodeImageAsync(byte[] data, int width)
    {
        try
        {
            using var memory = new MemoryStream(data, writable: false);
            using var stream = memory.AsRandomAccessStream();
            var image = new BitmapImage { DecodePixelWidth = width };
            await image.SetSourceAsync(stream);
            return image;
        }
        catch (Exception error) when (error is System.Runtime.InteropServices.COMException or ArgumentException or IOException)
        {
            return null;
        }
    }
}
