using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Storage.Pickers;
using Windows.System;
using WinRT.Interop;

namespace LauncherVI;

/// <summary>
/// Game directory settings: point the launcher at the title, validate it, scan
/// the local drives for an existing copy, and choose where deployed ports live.
/// </summary>
public sealed partial class GameDirectoryPane : UserControl
{
    private Storyboard? _entranceStoryboard;

    private LauncherText? _text;
    private Func<string, string> _loc = key => key;
    private bool _loading = true;
    private CancellationTokenSource? _scanCancellation;
    // 校验结果的代次号：切页 / 重新刷新时自增，过期的后台结果据此丢弃。
    private int _validationGeneration;
    // 缓存目录统计的代次号：切页 / 改目录时自增，过期的后台结果据此丢弃。
    private int _cacheSizeGeneration;
    private static readonly (string Key, string Value)[] CacheModes = LauncherOptionSets.PrecompileCacheModes;

    public GameDirectoryPane()
    {
        InitializeComponent();
        Loaded += (_, _) => Refresh();
        Unloaded += (_, _) =>
        {
            _validationGeneration++;
            _cacheSizeGeneration++;
        };
    }

    internal void ApplyLocalization(LauncherText text)
    {
        _text = text;
        _loc = text.Get;
        DetectTitle.Text = _loc("gameDirDetectTitle");
        DetectHint.Text = _loc("gameDirDetectHint");
        BrowseButton.Content = _loc("gameDirBrowse");
        ScanButton.Content = _loc("gameDirScan");
        RevealButton.Content = _loc("gameDirReveal");
        ValidateTitle.Text = _loc("gameDirValidateTitle");
        ExeLabel.Text = _loc("gameDirExeLabel");
        TomlLabel.Text = _loc("gameDirTomlLabel");
        StorageTitle.Text = _loc("gameDirStorageTitle");
        StorageHint.Text = _loc("gameDirStorageHint");
        PortsBrowseButton.Content = _loc("gameDirBrowse");
        RepoDirLabel.Text = _loc("gameDirRepoLabel");
        ShaderDirLabel.Text = _loc("gameDirShaderLabel");
        CacheModeLabel.Text = _loc("precompileCacheModeLabel");
        CacheHint.Text = _loc("precompileCacheHint");
        ClearOnVersionToggle.Header = _loc("precompileClearOnVersion");
        ClearCacheButton.Content = _loc("precompileClearCache");
        FillCacheModes();
        DataDirLabel.Text = _loc("gameDirDataLabel");
        ShaderBrowseButton.Content = _loc("gameDirBrowse");
        DataDirBrowseButton.Content = _loc("gameDirBrowse");
        DataDirApplyButton.Content = _loc("gameDirDataApply");
        DataDirHint.Text = _loc("gameDirDataHint");
        PortsDirBox.PlaceholderText = _loc("gameDirRepoPlaceholder");
        ShaderDirBox.PlaceholderText = _loc("gameDirShaderPlaceholder");
        OpenDataButton.Content = _loc("gameDirOpenData");
        AutomationProperties.SetName(GameDirBox, DetectTitle.Text);
        AutomationProperties.SetName(PortsDirBox, StorageTitle.Text);
        AutomationProperties.SetName(DataDirBox, DataDirLabel.Text);
        AutomationProperties.SetName(DataDirBrowseButton, $"{DataDirLabel.Text} · {DataDirBrowseButton.Content}");
        AutomationProperties.SetName(DataDirApplyButton, DataDirApplyButton.Content?.ToString() ?? string.Empty);
        AutomationProperties.SetName(BrowseButton, $"{DetectTitle.Text} · {BrowseButton.Content}");
        AutomationProperties.SetName(PortsBrowseButton, $"{RepoDirLabel.Text} · {PortsBrowseButton.Content}");
        AutomationProperties.SetName(PortsDirBox, RepoDirLabel.Text);
        AutomationProperties.SetName(ShaderDirBox, ShaderDirLabel.Text);
        AutomationProperties.SetName(ShaderBrowseButton, $"{ShaderDirLabel.Text} · {ShaderBrowseButton.Content}");
        AutomationProperties.SetName(CacheModeSelector, CacheModeLabel.Text);
        AutomationProperties.SetName(ClearOnVersionToggle,
            $"{ClearOnVersionToggle.Header} · {ShaderDirLabel.Text}");
        Refresh();
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        ((SolidColorBrush)Resources["PaneCardBrush"]).Color = ((SolidColorBrush)surface).Color;
        ((SolidColorBrush)Resources["PaneLineBrush"]).Color = ((SolidColorBrush)line).Color;
        ((SolidColorBrush)Resources["PaneTextBrush"]).Color = ((SolidColorBrush)text).Color;
        ((SolidColorBrush)Resources["PaneMutedBrush"]).Color = ((SolidColorBrush)muted).Color;
        ((SolidColorBrush)Resources["PaneAccentBrush"]).Color = ((SolidColorBrush)accent).Color;
        ((SolidColorBrush)Resources["PaneAccentSoftBrush"]).Color = ((SolidColorBrush)accentSoft).Color;
    }

    internal Control[] FocusStops()
    {
        Control[] stops = [GameDirBox, BrowseButton, ScanButton, RevealButton, PortsDirBox, PortsBrowseButton,
            ShaderDirBox, ShaderBrowseButton, CacheModeSelector, ClearOnVersionToggle, ClearCacheButton,
            DataDirBox, DataDirBrowseButton, DataDirApplyButton, OpenDataButton];
        return stops.Where(control => control.IsEnabled && control.Visibility == Visibility.Visible).ToArray();
    }

    internal void Refresh()
    {
        var settings = LauncherRuntime.Settings;
        _loading = true;
        GameDirBox.Text = settings.GameDir;
        PortsDirBox.Text = settings.DeployRoot;
        ShaderDirBox.Text = settings.ShaderRoot;
        SelectByValue(CacheModeSelector, settings.Precompile.CacheMode);
        ClearOnVersionToggle.IsOn = settings.Precompile.ClearOnVersionChange;
        DataDirBox.Text = LauncherPaths.DataDir;
        _loading = false;
        UpdateStorageAvailability();
        UpdateValidation();
        UpdateDetected();
        UpdateCacheSize();
    }

    /// <summary>
    /// 「仓库位置 / 着色器位置」只有在选过游戏目录之后才有意义：没选时两项灰掉、不可编辑，
    /// 占位文字也换成「尚未设置」，免得看着像已经有一份默认路径（那两份默认位置是从游戏目录
    /// 推出来的，见 <see cref="LauncherSettings.DefaultDeployRootFor"/> / DefaultShaderRootFor）。
    /// </summary>
    private void UpdateStorageAvailability()
    {
        bool chosen = LauncherRuntime.HasGameDirectory;
        string unset = _loc("gameDirStatusUnset");
        PortsDirBox.IsEnabled = chosen;
        PortsBrowseButton.IsEnabled = chosen;
        ShaderDirBox.IsEnabled = chosen;
        ShaderBrowseButton.IsEnabled = chosen;
        PortsDirBox.PlaceholderText = chosen ? _loc("gameDirRepoPlaceholder") : unset;
        ShaderDirBox.PlaceholderText = chosen ? _loc("gameDirShaderPlaceholder") : unset;
        StorageHint.Text = chosen ? _loc("gameDirStorageHint") : _loc("gameDirStorageNeedGame");
    }

    private static void SelectByValue(ComboBox selector, string value)
    {
        for (int index = 0; index < selector.Items.Count; index += 1)
        {
            if (selector.Items[index] is ComboBoxItem item && item.Tag is string tag
                && string.Equals(tag, value, StringComparison.OrdinalIgnoreCase))
            {
                selector.SelectedIndex = index;
                return;
            }
        }
        selector.SelectedIndex = 0;
    }

    private void FillCacheModes()
    {
        _loading = true;
        CacheModeSelector.Items.Clear();
        foreach (var (key, value) in CacheModes)
            CacheModeSelector.Items.Add(new ComboBoxItem { Content = _loc(key), Tag = value });
        _loading = false;
    }

    /// <summary>
    /// 刷新缓存占用。UI 线程上只做零 IO 的赋值，目录遍历放到后台，
    /// 否则打开目录页会同步递归遍历最多 20 万个文件。
    /// </summary>
    private void UpdateCacheSize()
    {
        string dir = LauncherPrecompile.ResolveCacheDir(LauncherRuntime.Settings);
        int generation = ++_cacheSizeGeneration;
        CacheSizeValue.Text = $"{dir} · …";
        ClearCacheButton.IsEnabled = LauncherRuntime.InstalledFor(LauncherRuntime.Settings.Ui.SelectedRepo) is not null;
        if (!IsLoaded)
            return;
        _ = MeasureCacheSizeAsync(dir, generation);
    }

    private async Task MeasureCacheSizeAsync(string dir, int generation)
    {
        long bytes;
        try
        {
            bytes = await Task.Run(() => Directory.Exists(dir) ? LauncherPaths.DirSize(dir) : 0)
                .ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (generation == _cacheSizeGeneration)
                CacheSizeValue.Text = dir;
            return;
        }

        if (generation != _cacheSizeGeneration)
            return;
        CacheSizeValue.Text = $"{dir} · {LauncherPaths.FormatBytes(bytes)}";
    }

    private void CacheMode_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        if (CacheModeSelector.SelectedItem is ComboBoxItem { Tag: string tag })
            LauncherRuntime.Settings.Precompile.CacheMode = tag;
        LauncherRuntime.Save();
        UpdateCacheSize();
    }

    private void ClearOnVersion_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        LauncherRuntime.Settings.Precompile.ClearOnVersionChange = ClearOnVersionToggle.IsOn;
        LauncherRuntime.Save();
    }

    private void ClearCache_Click(object sender, RoutedEventArgs args)
    {
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        if (repo.Length == 0)
        {
            CacheStatus.Text = _loc("precompileNoRepo");
            return;
        }
        try
        {
            LauncherPrecompile.ClearCache(settings, repo);
            CacheStatus.Text = _loc("precompileCleared");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            CacheStatus.Text = error.Message;
        }
        UpdateCacheSize();
    }

    private void UpdateValidation()
    {
        var settings = LauncherRuntime.Settings;
        string gameDir = settings.GameDir;
        int generation = ++_validationGeneration;
        // 目录存在性与可执行文件路径都是单次 File.Exists，很廉价，同步给出即时反馈。
        string exePath = LauncherRuntime.GameExePath();
        ExeValue.Text = exePath.Length > 0 ? exePath : _loc("gameDirExeUnset");
        RevealButton.IsEnabled = gameDir.Length > 0 && Directory.Exists(gameDir);

        if (gameDir.Length == 0)
        {
            TomlValue.Text = _loc("gameDirTomlUnset");
            ValidateStatus.Text = _loc("gameDirStatusUnset");
            return;
        }
        if (!Directory.Exists(gameDir))
        {
            TomlValue.Text = _loc("gameDirTomlUnset");
            ValidateStatus.Text = _loc("gameDirStatusMissing");
            return;
        }

        // 读取 victory.toml 与枚举游戏目录里的 *.exe 是真正的同步磁盘 IO，
        // 放到后台线程执行，避免切页时卡住 UI。
        // 控件还没进可视树（启动阶段 ApplyLocalization 就会调到这里）时不启动校验：
        // Loaded 之后还会再 Refresh 一次，那时才真正读盘。
        if (!IsLoaded)
        {
            TomlValue.Text = _loc("gameDirTomlUnset");
            return;
        }
        _ = ValidateGameDirAsync(gameDir, generation);
    }

    private async Task ValidateGameDirAsync(string gameDir, int generation)
    {
        (string Toml, bool Ok, string Error, string Exe) result;
        try
        {
            result = await Task.Run(() =>
            {
                string toml = LauncherScan.ReadVictoryToml(gameDir);
                var (ok, error, exe) = LauncherScan.ValidateGameDir(gameDir);
                return (toml, ok, error, exe);
            }).ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (generation == _validationGeneration)
                ValidateStatus.Text = error.Message;
            return;
        }

        // 页面已切走、控件已卸载（Unloaded 会自增代次）或又发起了新的校验时，丢弃这次结果。
        if (generation != _validationGeneration)
            return;
        TomlValue.Text = result.Toml.Length > 0 ? result.Toml : _loc("gameDirTomlUnset");
        ValidateStatus.Text = result.Ok
            ? string.Format(_loc("gameDirStatusOk"), Path.GetFileName(result.Exe))
            : result.Error;
    }

    private void UpdateDetected()
    {
        DetectedList.Children.Clear();
        var settings = LauncherRuntime.Settings;
        var others = settings.Installed.Values
            .Where(entry => entry.PortDir.Length > 0 && Directory.Exists(entry.PortDir))
            .OrderBy(entry => entry.Repo, StringComparer.OrdinalIgnoreCase)
            .Take(12)
            .ToList();
        if (others.Count == 0)
        {
            DetectedList.Visibility = Visibility.Collapsed;
            return;
        }

        DetectedList.Visibility = Visibility.Visible;
        foreach (var entry in others)
        {
            var row = new Grid { ColumnSpacing = 8 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var label = new TextBlock
            {
                Text = $"{entry.Repo} · {entry.Version}",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)Resources["PaneMutedBrush"],
                VerticalAlignment = VerticalAlignment.Center,
            };
            var reveal = new Button
            {
                Content = _loc("gameDirReveal"),
                MinHeight = 30,
                Padding = new Thickness(10, 4, 10, 4),
            };
            string dir = entry.PortDir;
            reveal.Click += (_, _) => LauncherPaths.RevealInExplorer(dir);
            Grid.SetColumn(reveal, 1);
            row.Children.Add(label);
            row.Children.Add(reveal);
            DetectedList.Children.Add(row);
        }
    }

    private async void Browse_Click(object sender, RoutedEventArgs args)
    {
        string? picked = await PickFolderAsync();
        if (picked is null)
            return;
        GameDirBox.Text = picked;
        ApplyGameDir(picked);
    }

    private async Task<string?> PickFolderAsync()
    {
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.ComputerFolder };
            picker.FileTypeFilter.Add("*");
            if (App.MainWindowHandle() is { } handle && handle != IntPtr.Zero)
                InitializeWithWindow.Initialize(picker, handle);
            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        }
        catch (Exception error) when (error is InvalidOperationException or System.Runtime.InteropServices.COMException
                                          or UnauthorizedAccessException)
        {
            ScanStatus.Text = error.Message;
            return null;
        }
    }

    private void GameDirBox_LostFocus(object sender, RoutedEventArgs args) => ApplyGameDir(GameDirBox.Text);

    /// <summary>
    /// 回车就落盘。以前只有 LostFocus 一个时机，输入路径后按回车不会保存，
    /// 重启后又被读回「未设置」，看着像是「明明设过」。
    /// </summary>
    private void GameDirBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is not (VirtualKey.Enter or VirtualKey.GamepadA))
            return;
        args.Handled = true;
        ApplyGameDir(GameDirBox.Text);
    }

    private void ApplyGameDir(string value)
    {
        if (_loading)
            return;
        string cleaned = (value ?? string.Empty).Trim();
        if (cleaned.Length > 0 && !Directory.Exists(cleaned))
        {
            ScanStatus.Text = _loc("gameDirStatusMissing");
            return;
        }
        // 落盘 + 回填默认存储位置都走同一个入口：选了目录就把「仓库位置 / 着色器位置」里
        // 还没设过的两项定位到游戏目录下（用户改过的不动），然后整页刷新一次把新值显示出来。
        LauncherRuntime.SelectGameDirectory(cleaned);
        ScanStatus.Text = string.Empty;
        Refresh();
    }

    private void PortsDirBox_LostFocus(object sender, RoutedEventArgs args)
    {
        // 没选游戏目录时这一项是禁用的：值本来就是空，别去建目录、也别报错。
        if (_loading || !LauncherRuntime.HasGameDirectory)
            return;
        string cleaned = (PortsDirBox.Text ?? string.Empty).Trim();
        if (cleaned.Length > 0)
        {
            try
            {
                LauncherPaths.EnsureDir(cleaned);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
            {
                ScanStatus.Text = error.Message;
                return;
            }
        }
        LauncherRuntime.Settings.DeployRoot = cleaned;
        LauncherRuntime.Save();
        ScanStatus.Text = string.Empty;
        UpdateDetected();
    }

    private async void PortsBrowse_Click(object sender, RoutedEventArgs args)
    {
        string? picked = await PickFolderAsync();
        if (picked is null)
            return;
        PortsDirBox.Text = picked;
        PortsDirBox_LostFocus(PortsDirBox, new RoutedEventArgs());
    }

    private void ShaderDirBox_LostFocus(object sender, RoutedEventArgs args)
    {
        // 同上：没选游戏目录时这一项是禁用的，空值是正常状态，不建目录也不报错。
        if (_loading || !LauncherRuntime.HasGameDirectory)
            return;
        string cleaned = (ShaderDirBox.Text ?? string.Empty).Trim();
        if (cleaned.Length > 0)
        {
            try
            {
                LauncherPaths.EnsureDir(cleaned);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
            {
                ScanStatus.Text = error.Message;
                return;
            }
        }
        LauncherRuntime.Settings.ShaderRoot = cleaned;
        LauncherRuntime.Save();
        ScanStatus.Text = string.Empty;
        UpdateCacheSize();
    }

    private async void ShaderBrowse_Click(object sender, RoutedEventArgs args)
    {
        string? picked = await PickFolderAsync();
        if (picked is null)
            return;
        ShaderDirBox.Text = picked;
        ShaderDirBox_LostFocus(ShaderDirBox, new RoutedEventArgs());
    }
    private async void DataDirBrowse_Click(object sender, RoutedEventArgs args)
    {
        string? picked = await PickFolderAsync();
        if (picked is not null)
            DataDirBox.Text = picked;
    }

    private void DataDirApply_Click(object sender, RoutedEventArgs args)
    {
        string target = (DataDirBox.Text ?? string.Empty).Trim();
        if (target.Length == 0)
        {
            DataDirHint.Text = _loc("gameDirDataEmpty");
            return;
        }
        try
        {
            int copied = LauncherPaths.MigrateData(target);
            DataDirHint.Text = copied == 0
                ? _loc("gameDirDataSame")
                : string.Format(CultureInfo.CurrentCulture, _loc("gameDirDataMigrated"), copied);
            DataDirBox.Text = LauncherPaths.DataDir;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or InvalidOperationException or NotSupportedException)
        {
            DataDirHint.Text = string.Format(CultureInfo.CurrentCulture, _loc("gameDirDataFailed"), error.Message);
        }
    }
    private void Reveal_Click(object sender, RoutedEventArgs args)
    {
        string dir = LauncherRuntime.Settings.GameDir;
        if (dir.Length > 0 && Directory.Exists(dir))
            LauncherPaths.RevealInExplorer(dir);
    }

    private void OpenData_Click(object sender, RoutedEventArgs args) => LauncherPaths.RevealInExplorer(LauncherPaths.DataDir);

    private async void Scan_Click(object sender, RoutedEventArgs args)
    {
        if (_scanCancellation is not null)
        {
            _scanCancellation.Cancel();
            return;
        }

        _scanCancellation = new CancellationTokenSource();
        ScanButton.Content = _loc("gameDirScanCancel");
        ScanProgress.Visibility = Visibility.Visible;
        ScanStatus.Text = _loc("gameDirScanRunning");
        DetectedList.Children.Clear();
        DetectedList.Visibility = Visibility.Collapsed;
        var token = _scanCancellation.Token;

        try
        {
            var result = await Task.Run(() => LauncherScan.FindGameDirs(2, 6000, TimeSpan.FromSeconds(20), null, token), token)
                .ConfigureAwait(true);
            if (token.IsCancellationRequested)
            {
                ScanStatus.Text = _loc("gameDirScanCancelled");
                return;
            }

            if (result.Found.Count == 0)
            {
                ScanStatus.Text = result.TimedOut ? _loc("gameDirScanTimeout") : _loc("gameDirScanEmpty");
                return;
            }

            ScanStatus.Text = string.Format(_loc("gameDirScanFound"), result.Found.Count);
            DetectedList.Visibility = Visibility.Visible;
            foreach (string dir in result.Found.Take(20))
            {
                var button = new Button
                {
                    Content = dir,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    MinHeight = 32,
                    Padding = new Thickness(10, 4, 10, 4),
                };
                button.Click += (_, _) =>
                {
                    GameDirBox.Text = dir;
                    ApplyGameDir(dir);
                };
                DetectedList.Children.Add(button);
            }
        }
        catch (OperationCanceledException)
        {
            ScanStatus.Text = _loc("gameDirScanCancelled");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ScanStatus.Text = error.Message;
        }
        finally
        {
            _scanCancellation.Dispose();
            _scanCancellation = null;
            ScanButton.Content = _loc("gameDirScan");
            ScanProgress.Visibility = Visibility.Collapsed;
        }
    }

    internal void AnimateEntrance(bool reduceMotion)
    {
        _entranceStoryboard?.Stop();
        _entranceStoryboard = null;
        if (reduceMotion)
        {
            PaneBody.Opacity = 1;
            PaneMotion.Y = 0;
            return;
        }

        PaneBody.Opacity = 0;
        PaneMotion.Y = 8;
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            To = 1,
            Duration = TimeSpan.FromMilliseconds(230),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fade, PaneBody);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);
        var move = new DoubleAnimation
        {
            To = 0,
            Duration = TimeSpan.FromMilliseconds(290),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(move, PaneMotion);
        Storyboard.SetTargetProperty(move, "Y");
        storyboard.Children.Add(move);
        _entranceStoryboard = storyboard;
        storyboard.Begin();
    }
}
