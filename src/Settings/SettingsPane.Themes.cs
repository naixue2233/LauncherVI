using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;

namespace LauncherVI;

internal enum LauncherThemePreviewKind { LauncherIntro, GameLoading }

public sealed partial class SettingsPane
{
    private IReadOnlyList<LauncherThemePack> _themePacks = Array.Empty<LauncherThemePack>();
    private Storyboard? _themePackStatusStoryboard;
    private bool _themeControlsReady;

    internal event EventHandler? ThemePackInstallRequested;
    internal event Action<LauncherThemePreviewKind>? ThemePreviewRequested;
    internal event Action<string>? ThemePackUninstallRequested;

    /// <summary>在线主题包安装完成，主窗口据此重新读取已安装目录。</summary>
    internal event EventHandler? ThemePackStoreInstalled;

    internal LauncherThemePack? SelectedThemePack =>
        _themePacks.FirstOrDefault(theme => theme.Id == _appearance.ActiveThemePackId);

    /// <summary>把主题 store 交给在线主题列表控件（下载后仍走 store 的全部校验）。</summary>
    internal void InitializeThemeStore(LauncherThemePackStore? store, CancellationToken lifetime) =>
        ThemeStoreControl.Initialize(store, lifetime);

    private void ThemeStoreSetActiveRequested(string id)
    {
        if (!_themeControlsReady || string.IsNullOrEmpty(id))
            return;
        if (!_themePacks.Any(theme => theme.Id == id))
            return;
        // 与下拉框走同一条路径：SelectionChanged 会把 ActiveThemePackId 提交出去。
        ActiveThemePackComboBox.SelectedValue = id;
    }

    internal void SetThemePacks(IReadOnlyList<LauncherThemePack> themePacks)
    {
        _themePacks = themePacks ?? Array.Empty<LauncherThemePack>();
        UpdateThemePackControls();
    }

    internal void SetThemePackStatus(string message, bool error = false)
    {
        _themePackStatusStoryboard?.Stop();
        _themePackStatusStoryboard = null;
        ThemePackStatus.Text = message;
        if (error && !_highContrast && LauncherPalette.TryParseColor("#B42318", out var errorColor))
            ThemePackStatus.Foreground = Brush(errorColor);
        else
            ThemePackStatus.Foreground = (Brush)Resources["AccentStrongBrush"];
        ThemePackStatus.Visibility = Visibility.Visible;
        if (_reduceMotion || !_isOpen)
        {
            ThemePackStatus.Opacity = 1;
            return;
        }

        ThemePackStatus.Opacity = 0;
        var animation = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(200),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(animation, ThemePackStatus);
        Storyboard.SetTargetProperty(animation, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        _themePackStatusStoryboard = storyboard;
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_themePackStatusStoryboard, storyboard))
                return;
            ThemePackStatus.Opacity = 1;
            _themePackStatusStoryboard = null;
            storyboard.Stop();
        };
        storyboard.Begin();
    }

    private void ApplyThemePackLabels()
    {
        ThemePacksHeading.Text = _text("themePacksHeading");
        ThemePacksDescription.Text = _text("themePacksDescription");
        ThemePackLabel.Text = _text("themePackLabel");
        ThemeGroupsLabel.Text = _text("themeGroupsLabel");
        ThemeIntroToggle.Header = _text("themeIntroGroup");
        ThemeColorOverrideToggle.Header = _text("themeColorOverrideGroup");
        ThemeLoadingToggle.Header = _text("themeLoadingGroup");
        ThemeIntroToggle.OnContent = ThemeColorOverrideToggle.OnContent = ThemeLoadingToggle.OnContent = _text("themeGroupOn");
        ThemeIntroToggle.OffContent = ThemeColorOverrideToggle.OffContent = ThemeLoadingToggle.OffContent = _text("themeGroupOff");
        ThemePackInstallButton.Content = _text("themePackInstall");
        ThemePackPreviewIntroButton.Content = _text("themePackPreviewLauncher");
        ThemePackPreviewLoadingButton.Content = _text("themePackPreviewGame");
        ThemePackRemoveButton.Content = _text("themePackRemove");
        ThemeKeySoundLabel.Text = _text("themeKeySound");
        ThemeSoundDescription.Text = _text("themeSoundDescription");
        ThemeStatusBarScaleLabel.Text = _text("themeStatusBarScale");
        AutomationProperties.SetLabeledBy(ActiveThemePackComboBox, ThemePackLabel);
        AutomationProperties.SetLabeledBy(ThemeKeySoundComboBox, ThemeKeySoundLabel);
        AutomationProperties.SetLabeledBy(ThemeStatusBarScaleSlider, ThemeStatusBarScaleLabel);
        AutomationProperties.SetName(ThemePackColorSwatch, _text("themePackLabel"));
        UpdateThemePackControls();
    }

    private void UpdateThemePackControls()
    {
        if (ActiveThemePackComboBox is null)
            return;

        _themeControlsReady = false;
        try
        {
            var options = new List<ThemePackOption> { new(string.Empty, _text("themePackNone")) };
            options.AddRange(_themePacks.Select(theme => new ThemePackOption(theme.Id, theme.DisplayName)));
            ActiveThemePackComboBox.ItemsSource = options;
            ActiveThemePackComboBox.SelectedValue = options.Any(option => option.Id == _appearance.ActiveThemePackId)
                ? _appearance.ActiveThemePackId : string.Empty;

            var selectedTheme = _themePacks.FirstOrDefault(theme => theme.Id == _appearance.ActiveThemePackId);
            ThemeIntroToggle.IsEnabled = selectedTheme is not null && (selectedTheme.LauncherIntroFrames.Count > 0 || selectedTheme.LauncherIntroVideo is not null || selectedTheme.SupportsLayeredScenePlayback);
            ThemeIntroToggle.IsOn = selectedTheme is not null && _appearance.UseLauncherIntro;
            ThemeColorOverrideToggle.IsEnabled = selectedTheme?.DanmakuAccent is not null;
            ThemeColorOverrideToggle.IsOn = selectedTheme?.DanmakuAccent is not null && _appearance.UseThemeColorOverride;
            ThemeLoadingToggle.IsEnabled = selectedTheme is not null;
            ThemeLoadingToggle.IsOn = selectedTheme is not null && _appearance.UseGameLoadingScreen;
            if (selectedTheme is not null && selectedTheme.DanmakuAccent is { } accent && LauncherPalette.TryParseColor(accent, out var color))
            {
                ThemePackColorSwatch.Fill = Brush(color);
                ThemePackColorSwatch.Visibility = Visibility.Visible;
                ThemePackColorValue.Text = string.Format(_launcherText?.Language == "en" ? System.Globalization.CultureInfo.GetCultureInfo("en-US") :
                    _launcherText?.Language == "ja" ? System.Globalization.CultureInfo.GetCultureInfo("ja-JP") : System.Globalization.CultureInfo.CurrentCulture,
                    _text("themePackColorFormat"), ThemePackColorLabel(selectedTheme.DanmakuColorId, selectedTheme.GameVariant), accent.ToUpperInvariant());
                ThemePackColorValue.Visibility = Visibility.Visible;
            }
            else
            {
                ThemePackColorSwatch.Visibility = Visibility.Collapsed;
                ThemePackColorValue.Text = _text("themePackColorNone");
                ThemePackColorValue.Visibility = selectedTheme is null ? Visibility.Collapsed : Visibility.Visible;
            }

            var sounds = new List<ThemeSoundOption> { new(string.Empty, _text("themeKeySoundOff")) };
            sounds.AddRange(_themePacks.SelectMany(theme => theme.ButtonSounds)
                .GroupBy(sound => sound.ProfileId, StringComparer.Ordinal)
                .Select(group => new ThemeSoundOption(group.Key, SoundProfileLabel(group.First().ProfileLabel, group.Key))));
            if (!string.IsNullOrEmpty(_appearance.SelectedKeySoundProfileId) &&
                sounds.All(option => option.Id != _appearance.SelectedKeySoundProfileId))
            {
                sounds.Add(new ThemeSoundOption(_appearance.SelectedKeySoundProfileId,
                    string.Format(_text("themeKeySoundUnavailableFormat"), _appearance.SelectedKeySoundProfileId)));
            }
            ThemeKeySoundComboBox.ItemsSource = sounds;
            ThemeKeySoundComboBox.SelectedValue = sounds.Any(option => option.Id == _appearance.SelectedKeySoundProfileId)
                ? _appearance.SelectedKeySoundProfileId : string.Empty;
            ThemeKeySoundComboBox.IsEnabled = _themePacks.Any(theme => theme.ButtonSounds.Count > 0) ||
                !string.IsNullOrEmpty(_appearance.SelectedKeySoundProfileId);
            ThemePackPreviewIntroButton.IsEnabled = selectedTheme is not null && (selectedTheme.LauncherIntroFrames.Count > 0 || selectedTheme.LauncherIntroVideo is not null || selectedTheme.SupportsLayeredScenePlayback);
            ThemePackPreviewLoadingButton.IsEnabled = selectedTheme is not null;
            ThemePackRemoveButton.IsEnabled = selectedTheme is not null;
            ThemeStatusBarScaleSlider.Value = Math.Clamp(_appearance.LoadingStatusBarScalePercent, 75, 140);
            ThemeStatusBarScaleValue.Text = string.Format(_text("themeStatusBarScaleFormat"), (int)ThemeStatusBarScaleSlider.Value);
            if (_themePacks.Count == 0 && string.IsNullOrEmpty(ThemePackStatus.Text))
            {
                // 首帧可能在本地化之前就跑过一次，记下占位 key，等拿到真 localizer 再翻一遍。
                ThemePackStatus.Tag = "themePackEmpty";
                ThemePackStatus.Text = _text("themePackEmpty");
            }
            if (!ThemePackStatus.Visibility.Equals(Visibility.Visible))
                ThemePackStatus.Visibility = Visibility.Visible;
            ThemeStoreControl.SetInstalled(_themePacks, _appearance.ActiveThemePackId);
        }
        finally
        {
            _themeControlsReady = true;
        }
    }

    private void ActiveThemePackComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_themeControlsReady || ActiveThemePackComboBox.SelectedValue is not string id)
            return;
        string? selectedId = string.IsNullOrEmpty(id) ? null : id;
        var theme = _themePacks.FirstOrDefault(item => item.Id == selectedId);
        bool hasIntro = theme is not null && (theme.LauncherIntroFrames.Count > 0 || theme.LauncherIntroVideo is not null || theme.SupportsLayeredScenePlayback);
        bool hasColor = theme?.DanmakuAccent is not null;
        bool hasLoading = theme is not null && (theme.GameLaunchIntroFrames.Count > 0 || theme.GameLaunchLoopFrames.Count > 0 || theme.SupportsLayeredScenePlayback);
        ThemePackStatus.Text = string.Empty;
        Commit(_appearance with
        {
            ActiveThemePackId = selectedId,
            UseLauncherIntro = hasIntro,
            UseThemeColorOverride = hasColor,
            UseGameLoadingScreen = hasLoading
        });
        UpdateThemePackControls();
    }

    private void ThemeIntroToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (_themeControlsReady) Commit(_appearance with { UseLauncherIntro = ThemeIntroToggle.IsOn });
    }

    private void ThemeColorOverrideToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (_themeControlsReady) Commit(_appearance with { UseThemeColorOverride = ThemeColorOverrideToggle.IsOn });
    }

    private void ThemeLoadingToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (_themeControlsReady) Commit(_appearance with { UseGameLoadingScreen = ThemeLoadingToggle.IsOn });
    }

    private void ThemeKeySoundComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_themeControlsReady || ThemeKeySoundComboBox.SelectedValue is not string id)
            return;
        Commit(_appearance with { SelectedKeySoundProfileId = string.IsNullOrEmpty(id) ? null : id });
    }

    private void ThemeStatusBarScaleSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        int scale = Math.Clamp((int)Math.Round(args.NewValue / 5d, MidpointRounding.AwayFromZero) * 5, 75, 140);
        ThemeStatusBarScaleValue.Text = string.Format(_text("themeStatusBarScaleFormat"), scale);
        if (!_themeControlsReady || _appearance.LoadingStatusBarScalePercent == scale)
            return;
        Commit(_appearance with { LoadingStatusBarScalePercent = scale });
    }

    private void ThemePackInstallButton_Click(object sender, RoutedEventArgs args) => ThemePackInstallRequested?.Invoke(this, EventArgs.Empty);
    private void ThemePackPreviewIntroButton_Click(object sender, RoutedEventArgs args) => ThemePreviewRequested?.Invoke(LauncherThemePreviewKind.LauncherIntro);
    private void ThemePackPreviewLoadingButton_Click(object sender, RoutedEventArgs args) => ThemePreviewRequested?.Invoke(LauncherThemePreviewKind.GameLoading);
    private void ThemePackRemoveButton_Click(object sender, RoutedEventArgs args)
    {
        if (SelectedThemePack is { } theme)
            ThemePackUninstallRequested?.Invoke(theme.Id);
    }

    private string ThemePackColorLabel(string? colorId, string variant) => colorId switch
    {
        "liberty-city-yellow" => _text("styleLibertyCityYellow"),
        "los-santos-green" => _text("styleLosSantosGreen"),
        "vice-city-pink" => _text("styleViceCityPink"),
        _ => colorId ?? variant
    };

    private string SoundProfileLabel(string label, string id) => id switch
    {
        "gta-iv" => _text("soundProfileGtaIv"),
        "gta-v" => _text("soundProfileGtaV"),
        "gta-vi" => _text("soundProfileGtaVi"),
        "vi-extracted" => _text("soundProfileViExtracted"),
        _ => label
    };

    private sealed record ThemePackOption(string Id, string Label);
    private sealed record ThemeSoundOption(string Id, string Label);
}
