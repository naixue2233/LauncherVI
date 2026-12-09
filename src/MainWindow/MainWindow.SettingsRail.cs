using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    // The rail is grouped so twelve icons do not read as one undifferentiated
    // column. Group names match the source launcher's sidebar headings.
    // The order must stay identical to LauncherAppearanceSettings.SettingsRailPageOrder:
    // that list drives the category menu, the rail page check boxes and the keyboard order.
    private static readonly (string Id, string Glyph, string Group)[] SettingsRailPages =
    [
        ("general", "\uE9E9", ""),
        ("account", "\uE77B", ""),
        ("personalization", "\uE790", ""),
        ("connection", "\uE839", ""),
        ("gameDirectory", "\uE8D5", "settingsGroupGame"),
        ("launchParams", "\uE9E9", "settingsGroupGame"),
        ("savesSection", "\uE74E", "settingsGroupGame"),
        ("precompile", "\uE945", "settingsGroupGame"),
        ("updates", "\uE895", "settingsGroupLauncher"),
        ("about", "\uE946", "settingsGroupLauncher")
    ];

    private Storyboard? _settingsRailStoryboard;
    private bool _settingsRailShown;
    private bool _cloudArchiveRefreshStarted;
    private SolidColorBrush? _settingsRailSurfaceBrush;
    private AcrylicBrush? _settingsRailAcrylic;
    private string _renderedRailKey = string.Empty;

    /// <summary>
    /// The cloud archive and the remote adapter manifest are fixed read-only sources:
    /// their settings page is gone, so the archive is fetched once per launch instead of
    /// on a user-facing refresh policy. The rail pass is the earliest settings-owned call
    /// on the startup path, so the one-shot hangs off it; if the startup path ever gains
    /// an explicit step for this, delete <see cref="StartCloudArchiveRefresh"/> from here.
    /// </summary>
    private void StartCloudArchiveRefresh()
    {
        if (_cloudArchiveRefreshStarted)
            return;

        _cloudArchiveRefreshStarted = true;
        _ = RefreshCloudArchiveAsync();
    }

    private async Task RefreshCloudArchiveAsync()
    {
        try
        {
            // Never throws for a network fault: an offline launch keeps the cached or
            // bundled snapshot, so a failure here must not surface as a startup error.
            var result = await LauncherRuntime.Catalog.RefreshAsync(force: true, _lifetime.Token).ConfigureAwait(true);
            // Show the fetched archive this session instead of on the next launch, but never
            // rebuild the picker under the pointer while the user is choosing a repository.
            if (result.Ok && !result.Cached && !_closed && !RepositoryPicker.IsOpen)
                RefreshRepositoryList();
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            LauncherLog.Write("catalog", $"启动时刷新云档案失败：{error.Message}");
        }
    }

    /// <summary>
    /// 侧栏的独立背景层。「完整」档保留原来的毛玻璃做法：只有铺了自定义背景图时才叠一层 in-app
    /// AcrylicBrush，否则让窗口自己的 Mica / DesktopAcrylic 透上来（叠两层会重新采样合成器背景，
    /// hover/focus 时会闪）。「极速」档两种面都不许有毛玻璃：自定义背景图那一路也直接走半透明实色 tint。
    /// 高对比度或纯色材质下始终用实色。
    /// </summary>
    private void UpdateSettingsRailSurface()
    {
        bool solid = _highContrast || _appearance.EffectiveMaterial == AppearanceMaterial.Solid;
        bool fullEffects = !_highContrast && _appearance.MotionEffects == AppearanceMotionEffects.Full;
        bool hasCustomBackdropImage = !_highContrast && BackdropLayer.Visibility == Visibility.Visible;

        if (!solid && fullEffects && hasCustomBackdropImage)
        {
            _settingsRailAcrylic ??= new AcrylicBrush();
            // 液态玻璃档按 HIG 常规档把填充降到 66%：侧栏是功能层，玻璃要透出背后的壁纸。
            double targetTintOpacity = LauncherGlass.Active ? 0.66 : _palette.IsDark ? 0.78 : 0.76;
            double targetLuminosity = LauncherGlass.Active ? 0.78 : _palette.IsDark ? 0.84 : 0.90;
            var fallback = LauncherPalette.WithAlpha(_palette.Surface, _palette.IsDark ? (byte)216 : (byte)224);
            if (_settingsRailAcrylic.TintColor != _palette.Surface)
                _settingsRailAcrylic.TintColor = _palette.Surface;
            if (Math.Abs(_settingsRailAcrylic.TintOpacity - targetTintOpacity) > 0.001)
                _settingsRailAcrylic.TintOpacity = targetTintOpacity;
            if (_settingsRailAcrylic.TintLuminosityOpacity is not double lum || Math.Abs(lum - targetLuminosity) > 0.001)
                _settingsRailAcrylic.TintLuminosityOpacity = targetLuminosity;
            if (_settingsRailAcrylic.FallbackColor != fallback)
                _settingsRailAcrylic.FallbackColor = fallback;
            if (!ReferenceEquals(SettingsRailSurface.Background, _settingsRailAcrylic))
                SettingsRailSurface.Background = _settingsRailAcrylic;
            return;
        }

        Windows.UI.Color surfaceColor;
        if (solid || _backdropController is null)
        {
            surfaceColor = _palette.Surface;
        }
        else
        {
            // Let the window's hardware-composited DesktopAcrylic / Mica shine cleanly through a
            // tinted translucent surface (matching TitleBar) with zero in-app Acrylic flicker.
            // 液态玻璃档再压一档：118 / 134 接近 HIG 的常规档填充，比 Win11 档的 172 / 188 明显更透，
            // 但仍走半透明实色而不是 in-app 亚克力——切主题时不会闪合成层。
            byte alpha = LauncherGlass.Active
                ? _palette.IsDark ? (byte)118 : (byte)134
                : _appearance.Material switch
                {
                    AppearanceMaterial.AcrylicThin => _palette.IsDark ? (byte)132 : (byte)148,
                    AppearanceMaterial.AcrylicBase => _palette.IsDark ? (byte)160 : (byte)176,
                    _ => _palette.IsDark ? (byte)172 : (byte)188
                };
            surfaceColor = LauncherPalette.WithAlpha(_palette.Surface, alpha);
        }

        _settingsRailSurfaceBrush ??= new SolidColorBrush(surfaceColor);
        if (_settingsRailSurfaceBrush.Color != surfaceColor)
            _settingsRailSurfaceBrush.Color = surfaceColor;
        if (!ReferenceEquals(SettingsRailSurface.Background, _settingsRailSurfaceBrush))
            SettingsRailSurface.Background = _settingsRailSurfaceBrush;
    }

    private void ApplySettingsRail(bool reconcileDismissFocus = true)
    {
        bool enabled = _appearance.EnableSettingsRail;
        UpdateSettingsRailSurface();

        // Read directly from Root.Resources (updated synchronously in ApplyAppearance) rather than
        // PreferencesPane.Resources, which defers palette updates while the settings pane is closed.
        var lineBrush = (Brush)Root.Resources["LineBrush"];
        var railForeground = (Brush)(_highContrast ? Root.Resources["TextBrush"] : Root.Resources["MutedBrush"]);
        var focusPrimary = (Brush)Root.Resources["FocusBrush"];
        var focusSecondary = (Brush)(_highContrast ? Root.Resources["FocusHaloBrush"] : Root.Resources["BadgeBrush"]);

        SettingsRailBorder.BorderBrush = LauncherGlass.Active
            ? LauncherGlass.EdgeStroke(_palette.IsDark)
            : lineBrush;
        // 主界面右侧的设置轨道也是玻璃：给它一层浅投影，和设置面板里的导航栏同一层次。
        LauncherGlass.Elevate(SettingsRailBorder, 16f, Root);
        SettingsRailButton.Foreground = railForeground;
        SettingsRailButton.FocusVisualPrimaryBrush = focusPrimary;
        SettingsRailButton.FocusVisualSecondaryBrush = focusSecondary;
        SettingsButton.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        ControlPanel.ColumnDefinitions[0].Width = new GridLength(enabled ? 0 : 60);
        if (ContentViewport.ActualWidth > 0)
            UpdateLayoutWidth(ScaledContent.Width);

        string railKey = enabled
            ? $"1|{_text.Language}|{string.Join(',', _appearance.PinnedSettingsPages)}"
            : "0";
        if (!string.Equals(_renderedRailKey, railKey, StringComparison.Ordinal))
        {
            _renderedRailKey = railKey;
            foreach (var child in SettingsRailItems.Children)
            {
                if (child is Button existingButton)
                    _mainFocusFrost.Detach(existingButton);
            }
            SettingsRailItems.Children.Clear();

            if (enabled)
            {
                var pinned = _appearance.PinnedSettingsPages.ToHashSet(StringComparer.Ordinal);
                var railButtonTemplate = (ControlTemplate)Root.Resources["RailButtonTemplate"];
                string lastGroup = string.Empty;
                foreach (var page in SettingsRailPages)
                {
                    if (!pinned.Contains(page.Id))
                        continue;

                    // A hairline separates groups; the first visible item never gets one.
                    if (page.Group.Length > 0 && lastGroup.Length > 0 && page.Group != lastGroup)
                    {
                        SettingsRailItems.Children.Add(new Border
                        {
                            Width = 32,
                            Height = 1,
                            Margin = new Thickness(0, 4, 0, 4),
                            Background = lineBrush,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            IsHitTestVisible = false,
                        });
                    }
                    if (page.Group.Length > 0)
                        lastGroup = page.Group;

                    string label = _text.Get(page.Id);
                    var stack = new StackPanel
                    {
                        Spacing = 2,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    stack.Children.Add(new FontIcon
                    {
                        Glyph = page.Glyph,
                        FontFamily = new FontFamily("Segoe MDL2 Assets"),
                        FontSize = 16,
                        HorizontalAlignment = HorizontalAlignment.Center
                    });
                    stack.Children.Add(new TextBlock
                    {
                        Text = label,
                        FontSize = 10,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        TextAlignment = TextAlignment.Center,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxLines = 1,
                        MaxWidth = 58
                    });
                    var button = new Button
                    {
                        Width = 62,
                        Height = 48,
                        Padding = new Thickness(0),
                        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                        BorderThickness = new Thickness(0),
                        Foreground = railForeground,
                        CornerRadius = new CornerRadius(10),
                        Template = railButtonTemplate,
                        UseSystemFocusVisuals = false,
                        Tag = page.Id,
                        Content = stack,
                        FocusVisualPrimaryBrush = focusPrimary,
                        FocusVisualSecondaryBrush = focusSecondary
                    };
                    button.Click += SettingsRailPage_Click;
                    AutomationProperties.SetName(button, label);
                    AutomationProperties.SetAutomationId(button, $"SettingsRail_{page.Id}");
                    ToolTipService.SetToolTip(button, label);
                    // 侧栏按钮是代码建的，写死的 10 也要跟着窗口风格走（Win10 档直角）。
                    LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, new CornerRadius(10));
                    _mainFocusFrost.Attach(button);
                    SettingsRailItems.Children.Add(button);
                }
            }
        }
        else if (enabled)
        {
            foreach (var child in SettingsRailItems.Children)
            {
                if (child is Button existingButton)
                {
                    existingButton.Foreground = railForeground;
                    existingButton.FocusVisualPrimaryBrush = focusPrimary;
                    existingButton.FocusVisualSecondaryBrush = focusSecondary;
                }
                else if (child is Border divider)
                {
                    divider.Background = lineBrush;
                }
            }
        }

        if (reconcileDismissFocus && PreferencesPane.IsOpen)
            PreferencesPane.SetDismissFocus(enabled ? SettingsRailButton : SettingsButton);

        bool overlayOpen = PreferencesPane.IsOpen
            || ConsolePane.Visibility == Visibility.Visible
            || ParamsFlyout.Visibility == Visibility.Visible
            || RepositoryPickerPanel.Visibility == Visibility.Visible;
        bool show = enabled && !overlayOpen && !_launchLoadingScreenOpen && !_themePlaybackHidesCaption;
        SetSettingsRailVisible(show, animate: !overlayOpen);
        UpdateFocusTargets();
        // Fixed cloud sources refresh once per launch (see StartCloudArchiveRefresh).
        StartCloudArchiveRefresh();
    }

    private void SettingsRailButton_Click(object sender, RoutedEventArgs args)
    {
        if (PreferencesPane.IsOpen || _launchLoadingScreenOpen)
            return;

        RepositoryPickerPanel.Dismiss();
        SetMainInteractive(false);
        SetSettingsRailVisible(false, animate: false);
        PreferencesPane.Open(SettingsRailButton, _reduceMotion, _text.Get);
    }

    private void SettingsRailPage_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button button || button.Tag is not string category || PreferencesPane.IsOpen || _launchLoadingScreenOpen)
            return;

        RepositoryPickerPanel.Dismiss();
        SetMainInteractive(false);
        SetSettingsRailVisible(false, animate: false);
        PreferencesPane.Open(button, _reduceMotion, _text.Get, category);
    }

    private void SetSettingsRailVisible(bool visible, bool animate)
    {
        _settingsRailStoryboard?.Stop();
        _settingsRailStoryboard = null;
        if (!visible && SettingsRail.Visibility == Visibility.Collapsed)
        {
            _settingsRailShown = false;
            return;
        }
        if (visible && _settingsRailShown && SettingsRail.Visibility == Visibility.Visible)
            return;

        if (!animate || _reduceMotion || !SettingsRail.IsLoaded)
        {
            _settingsRailShown = visible;
            SettingsRail.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            SettingsRail.IsHitTestVisible = visible;
            SettingsRail.Opacity = visible ? 1 : 0;
            SettingsRailTranslation.X = visible ? 0 : -14;
            return;
        }

        if (visible)
        {
            SettingsRail.Visibility = Visibility.Visible;
            SettingsRail.IsHitTestVisible = true;
        }

        var storyboard = new Storyboard();
        var opacity = new DoubleAnimation
        {
            From = SettingsRail.Opacity,
            To = visible ? 1 : 0,
            Duration = TimeSpan.FromMilliseconds(visible ? 240 : 150),
            EasingFunction = new CubicEase { EasingMode = visible ? EasingMode.EaseOut : EasingMode.EaseIn },
        };
        Storyboard.SetTarget(opacity, SettingsRail);
        Storyboard.SetTargetProperty(opacity, "Opacity");
        storyboard.Children.Add(opacity);

        var slide = new DoubleAnimation
        {
            From = SettingsRailTranslation.X,
            To = visible ? 0 : -14,
            Duration = TimeSpan.FromMilliseconds(visible ? 280 : 170),
            EasingFunction = new CubicEase { EasingMode = visible ? EasingMode.EaseOut : EasingMode.EaseIn },
        };
        Storyboard.SetTarget(slide, SettingsRailTranslation);
        Storyboard.SetTargetProperty(slide, "X");
        storyboard.Children.Add(slide);

        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_settingsRailStoryboard, storyboard))
                return;
            _settingsRailStoryboard = null;
            _settingsRailShown = visible;
            SettingsRail.Opacity = visible ? 1 : 0;
            SettingsRailTranslation.X = visible ? 0 : -14;
            if (!visible)
            {
                SettingsRail.IsHitTestVisible = false;
                SettingsRail.Visibility = Visibility.Collapsed;
            }
        };
        _settingsRailStoryboard = storyboard;
        storyboard.Begin();
    }
}
