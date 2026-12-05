using System.Globalization;
using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

/// <summary>
/// 启动按钮右侧的画面参数浮层：从右侧滑出，直接改 <see cref="LaunchParamsSettings"/>。
/// 与设置页「画面参数」是同一份数据，只是把最常调的几项（分辨率 / DLSS / 帧生成倍率 / FPS 上限）
/// 放到主页一键可达，避免为了调一个帧生成档位开三层设置。
/// </summary>
public sealed partial class LaunchParamsFlyoutPane : UserControl
{
    private const double PaneWidthValue = 360;

    // 选项集统一来自 LauncherOptionSets：与 Normalize 白名单、adapters.json 契约同源。
    private static readonly (string Key, string Value)[] Resolutions = LauncherOptionSets.Resolutions;
    private static readonly (string Key, string Value)[] DlssModes = LauncherOptionSets.DlssModes;
    private static readonly (string Key, string Value)[] FgTypes = LauncherOptionSets.FgTypes;
    private static readonly (string Key, string Value)[] RayTracingModes = LauncherOptionSets.RayTracingModes;
    private static readonly (string Key, string Value)[] TextureQualityModes = LauncherOptionSets.TextureQualityModes;
    private static readonly (string Key, string Value)[] VSyncModes = LauncherOptionSets.VSyncModes;

    /// <summary>
    /// 帧生成倍率。0 = 关闭，2/3/4 = 多帧生成。
    /// 50 系（Blackwell）原生支持 2 倍以上多帧生成；其它卡可以选，但会给出兼容性提示。
    /// </summary>
    private static readonly (string Key, int Value)[] FramegenModes =
    [
        ("launchParamsFgMultiOff", 0),
        ("launchParamsFgMulti2x", 2),
        ("launchParamsFgMulti3x", 3),
        ("launchParamsFgMulti4x", 4),
    ];

    private Storyboard? _activeStoryboard;
    private bool _isOpen;
    private bool _isClosing;
    private bool _reduceMotion;
    private bool _loading = true;
    private AppearanceMotionEffects _motionEffects = AppearanceMotionEffects.Full;
    private bool _highContrast;
    private SolidColorBrush? _backdropSpeedTint;
    private SolidColorBrush? _paneSpeedTint;
    private int _animationGeneration;
    private Func<string, string> _text = key => key;
    private Control? _returnFocus;

    public LaunchParamsFlyoutPane()
    {
        InitializeComponent();
        PaneTranslation.X = PaneWidthValue;
    }

    internal event EventHandler? Dismissed;
    /// <summary>参数被改动并落盘后触发，外壳据此刷新主页的启动参数摘要。</summary>
    internal event EventHandler? ParamsChanged;

    /// <summary>
    /// 面板请求一声界面音效（当前只有 "back"）。播放器与音效档位只在外壳
    /// （MainWindow.PlayThemeSound）里有一份，这里只说「用户做了返回手势」。
    /// </summary>
    internal event EventHandler<string>? SoundRequested;

    internal bool IsOpen => _isOpen;

    private string Text(string key) => _text(key);

    internal void ApplyLocalization(LauncherText text)
    {
        _text = text.Get;
        PaneHeading.Text = Text("paramsFlyoutHeading");
        ResLabel.Text = Text("launchParamsResolution");
        DlssLabel.Text = Text("launchParamsDlss");
        RayTracingLabel.Text = Text("launchParamsRayTracing");
        TextureQualityLabel.Text = Text("launchParamsTextureQuality");
        VSyncLabel.Text = Text("launchParamsVSync");
        FgTypeLabel.Text = Text("launchParamsFramegen");
        FramegenLabel.Text = Text("launchParamsFramegenMultiplier");
        FpsLabel.Text = Text("launchParamsFpsLimit");
        SeriesSLabel.Text = Text("launchParamsSeriesSTitle");
        SeriesSHint.Text = Text("launchParamsSeriesSHint");
        ApplyHint.Text = Text("paramsFlyoutApplyHint");
        ApplyButton.Content = Text("paramsFlyoutApply");
        AutomationProperties.SetName(CloseButton, Text("close"));
        AutomationProperties.SetName(ApplyButton, Text("paramsFlyoutApply"));
        FillSelectors();
        Refresh();
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush title, Brush text, Brush muted,
        Brush accent, Brush accentSoft, Brush accentText, Brush backdrop, bool isDark, bool highContrast)
    {
        // 必须原地改 Color，不能替换 Resources 里的条目：
        // XAML 里的 {StaticResource} 在加载时就把 brush 对象抓走了，
        // 换字典条目只会让它们继续指向最初那个透明 brush，界面就成了「没有文字」。
        SetBrushColor("FpSurfaceBrush", surface);
        SetBrushColor("FpLineBrush", line);
        SetBrushColor("FpTitleBrush", title);
        SetBrushColor("FpTextBrush", text);
        SetBrushColor("FpMutedBrush", muted);
        SetBrushColor("FpAccentBrush", accent);
        SetBrushColor("FpAccentSoftBrush", accentSoft);

        // 滑块 / 开关跟随设置页的强调色。设置页用的是 palette.Accent 派生的
        // DetailAccent 三态 + DetailOnAccent 圆点，这里取同一来源，两处组件颜色才对得上。
        Color accentColor = (accent as SolidColorBrush)?.Color ?? Colors.Transparent;
        Color elevated = (surface as SolidColorBrush)?.Color ?? Colors.Transparent;
        Color backdropColor = (backdrop as SolidColorBrush)?.Color ?? elevated;
        SetBrushColor("FpControlAccent", accent);
        SetBrushColor("FpControlAccentHover", new SolidColorBrush(LauncherPalette.Mix(accentColor, elevated, 0.10)));
        SetBrushColor("FpControlAccentPressed", new SolidColorBrush(LauncherPalette.Mix(accentColor, elevated, 0.20)));
        SetBrushColor("FpControlOnAccent", accentText);

        BackdropAcrylic.TintColor = backdropColor;
        BackdropAcrylic.TintOpacity = highContrast ? 1 : isDark ? 0.56 : 0.44;
        BackdropAcrylic.TintLuminosityOpacity = highContrast ? 1 : isDark ? 0.60 : 0.74;
        BackdropAcrylic.FallbackColor = highContrast ? backdropColor : LauncherPalette.Mix(backdropColor, elevated, 0.34);
        Backdrop.Background = highContrast ? new SolidColorBrush(backdropColor) : BackdropAcrylic;

        PaneAcrylic.TintColor = elevated;
        PaneAcrylic.TintOpacity = highContrast ? 1 : isDark ? 0.90 : 0.92;
        PaneAcrylic.TintLuminosityOpacity = highContrast ? 1 : isDark ? 0.92 : 0.96;
        PaneAcrylic.FallbackColor = elevated;
        PaneSurface.Background = highContrast ? (Brush)Resources["FpSurfaceBrush"] : PaneAcrylic;
        PaneSurface.BorderBrush = (Brush)Resources["FpLineBrush"];
        PaneHeading.Foreground = (Brush)Resources["FpTitleBrush"];
        CloseButton.Foreground = (Brush)Resources["FpMutedBrush"];
        CloseButton.FocusVisualPrimaryBrush = (Brush)Resources["FpAccentBrush"];
        CloseButton.FocusVisualSecondaryBrush = (Brush)Resources["FpAccentSoftBrush"];
        FpsValue.Foreground = (Brush)Resources["FpTextBrush"];
        FramegenHint.Foreground = (Brush)Resources["FpMutedBrush"];
        ApplyHint.Foreground = (Brush)Resources["FpMutedBrush"];

        // 「完成」按钮：原来是 accentSoft 底 + title 前景，两者在深浅两个主题下都接近同色
        // （暗色是 #4D283F 底 + #1B1620 字，约 1.6:1），文字几乎读不到。改为实心强调色底
        // + 调色板算好的 AccentText 前景，与主页启动按钮同一套配色。
        Color accentTextColor = (accentText as SolidColorBrush)?.Color ?? Colors.White;
        // 悬停/按下的混色幅度：主页 LaunchButton 用的是 6% / 12%（对深色强调色几乎看不出），
        // 这里取 22% / 38%，保证在强调色底上有明确的亮度变化，同时不改变色相。
        Color hoverColor = LauncherPalette.Mix(accentColor, accentTextColor, 0.22);
        Color pressedColor = LauncherPalette.Mix(accentColor, accentTextColor, 0.38);
        ApplyButton.Background = (Brush)Resources["FpAccentBrush"];
        ApplyButton.Foreground = accentText;
        ApplyButton.FocusVisualPrimaryBrush = (Brush)Resources["FpAccentSoftBrush"];
        ApplyButton.FocusVisualSecondaryBrush = (Brush)Resources["FpTitleBrush"];

        // 悬停/按下底色交给自定义模板里的 FpApplyHoverBrush / FpApplyPressedBrush，
        // 由这里的原地改色写入。之所以不用 <Button.Resources> 覆盖 ButtonBackgroundPointerOver：
        // 默认模板的 VisualState 用的是 {ThemeResource ...}，ThemeResource 只查主题字典、
        // 不查控件自己的 Resources，写在控件里完全不生效（主页启动按钮就是这种无效写法）。
        SetBrushColor("FpApplyHoverBrush", new SolidColorBrush(hoverColor));
        SetBrushColor("FpApplyPressedBrush", new SolidColorBrush(pressedColor));

        _highContrast = highContrast;
        ApplySurfaceEffects();
    }

    /// <summary>
    /// 「启动器动态效果」的极速档：遮罩和参数面板改用等效半透明实色，不再留下任何
    /// in-app 毛玻璃。高对比度路径本来就强制实色，档位只决定非高对比度时的笔刷。
    /// </summary>
    internal void SetMotionEffects(AppearanceMotionEffects effects)
    {
        _motionEffects = effects;
        ApplySurfaceEffects();
    }

    private void ApplySurfaceEffects()
    {
        if (_highContrast)
            return;

        if (_motionEffects == AppearanceMotionEffects.Full)
        {
            if (!ReferenceEquals(Backdrop.Background, BackdropAcrylic))
                Backdrop.Background = BackdropAcrylic;
            if (!ReferenceEquals(PaneSurface.Background, PaneAcrylic))
                PaneSurface.Background = PaneAcrylic;
            return;
        }

        _backdropSpeedTint ??= new SolidColorBrush();
        var backdropTint = LauncherPalette.SpeedTint(BackdropAcrylic);
        if (_backdropSpeedTint.Color != backdropTint)
            _backdropSpeedTint.Color = backdropTint;
        if (!ReferenceEquals(Backdrop.Background, _backdropSpeedTint))
            Backdrop.Background = _backdropSpeedTint;

        _paneSpeedTint ??= new SolidColorBrush();
        var paneTint = LauncherPalette.SpeedTint(PaneAcrylic);
        if (_paneSpeedTint.Color != paneTint)
            _paneSpeedTint.Color = paneTint;
        if (!ReferenceEquals(PaneSurface.Background, _paneSpeedTint))
            PaneSurface.Background = _paneSpeedTint;
    }

    /// <summary>把资源里的 SolidColorBrush 改成目标颜色（保持对象标识不变）。</summary>
    private void SetBrushColor(string key, Brush source)
    {
        if (Resources[key] is SolidColorBrush brush && source is SolidColorBrush incoming)
            brush.Color = incoming.Color;
    }

    internal void SetReduceMotion(bool reduceMotion) => _reduceMotion = reduceMotion;

    internal void Open(Control? returnFocus, bool reduceMotion)
    {
        _returnFocus = returnFocus;
        _reduceMotion = reduceMotion;
        if (_isOpen && !_isClosing)
        {
            Refresh();
            return;
        }

        _isClosing = false;
        _isOpen = true;
        _animationGeneration++;
        Refresh();
        Visibility = Visibility.Visible;
        OverlayRoot.Opacity = 0;
        PaneTranslation.X = PaneWidthValue;
        Animate(opening: true, _animationGeneration);
        CloseButton.Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// 用户发起的返回：Esc、关闭按钮、点背板。关闭中（<see cref="_isClosing"/>）直接退出，
    /// 连按 Esc 只响一声。<c>ApplyButton</c> 不走这里 —— 那是确认，不是返回。
    /// </summary>
    private void RequestBack()
    {
        if (!_isOpen || _isClosing)
            return;
        SoundRequested?.Invoke(this, "back");
        Dismiss();
    }

    internal void Dismiss()
    {
        if (!_isOpen || _isClosing)
            return;
        _isClosing = true;
        Animate(opening: false, ++_animationGeneration);
    }

    private void Animate(bool opening, int generation)
    {
        _activeStoryboard?.Stop();
        _activeStoryboard = null;
        if (_reduceMotion)
        {
            OverlayRoot.Opacity = opening ? 1 : 0;
            PaneTranslation.X = opening ? 0 : PaneWidthValue;
            CompleteAnimation(opening, generation);
            return;
        }

        var duration = TimeSpan.FromMilliseconds(opening ? 260 : 190);
        var easing = new CubicEase { EasingMode = opening ? EasingMode.EaseOut : EasingMode.EaseIn };
        var storyboard = new Storyboard();

        var slide = new DoubleAnimation
        {
            From = PaneTranslation.X,
            To = opening ? 0 : PaneWidthValue,
            Duration = duration,
            EasingFunction = easing,
        };
        Storyboard.SetTarget(slide, PaneTranslation);
        Storyboard.SetTargetProperty(slide, "X");
        storyboard.Children.Add(slide);

        var fade = new DoubleAnimation
        {
            From = OverlayRoot.Opacity,
            To = opening ? 1 : 0,
            Duration = duration,
            EasingFunction = easing,
        };
        Storyboard.SetTarget(fade, OverlayRoot);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);

        storyboard.Completed += (_, _) => CompleteAnimation(opening, generation);
        _activeStoryboard = storyboard;
        storyboard.Begin();
    }

    private void CompleteAnimation(bool opening, int generation)
    {
        if (generation != _animationGeneration)
            return;
        if (opening)
        {
            PaneTranslation.X = 0;
            OverlayRoot.Opacity = 1;
            return;
        }

        PaneTranslation.X = PaneWidthValue;
        OverlayRoot.Opacity = 0;
        Visibility = Visibility.Collapsed;
        _isOpen = false;
        _isClosing = false;
        _activeStoryboard = null;
        Dismissed?.Invoke(this, EventArgs.Empty);
        _returnFocus?.Focus(FocusState.Programmatic);
    }

    private void FillSelectors()
    {
        _loading = true;
        try
        {
            ResSelector.Items.Clear();
            foreach (var (key, value) in Resolutions)
                ResSelector.Items.Add(new ComboBoxItem { Content = Text(key), Tag = value });
            DlssSelector.Items.Clear();
            foreach (var (key, value) in DlssModes)
                DlssSelector.Items.Add(new ComboBoxItem { Content = Text(key), Tag = value });
            RayTracingSelector.Items.Clear();
            foreach (var (key, value) in RayTracingModes)
                RayTracingSelector.Items.Add(new ComboBoxItem { Content = Text(key), Tag = value });
            TextureQualitySelector.Items.Clear();
            foreach (var (key, value) in TextureQualityModes)
                TextureQualitySelector.Items.Add(new ComboBoxItem { Content = Text(key), Tag = value });
            VSyncSelector.Items.Clear();
            foreach (var (key, value) in VSyncModes)
                VSyncSelector.Items.Add(new ComboBoxItem { Content = Text(key), Tag = value });
            FgTypeSelector.Items.Clear();
            foreach (var (key, value) in FgTypes)
                FgTypeSelector.Items.Add(new ComboBoxItem { Content = Text(key), Tag = value });
            FramegenSelector.Items.Clear();
            foreach (var (key, value) in FramegenModes)
                FramegenSelector.Items.Add(new ComboBoxItem { Content = Text(key), Tag = value });
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>从运行时设置回填控件；调用方保证在 UI 线程。</summary>
    internal void Refresh()
    {
        var p = LauncherRuntime.Settings.Params;
        _loading = true;
        try
        {
            SelectByValue(ResSelector, p.Res);
            SelectByValue(DlssSelector, p.Dlss);
            SelectByValue(RayTracingSelector, p.RayTracing);
            SelectByValue(TextureQualitySelector, p.TextureQuality);
            SelectByValue(VSyncSelector, p.VSync);
            SelectByValue(FgTypeSelector, p.FgType);
            FramegenSelector.SelectedIndex = Math.Max(0, Array.FindIndex(FramegenModes, m => m.Value == p.Framegen));
            FpsSlider.Value = Math.Clamp(p.Fps, 30, 1000);
            FpsValue.Text = p.Fps >= 1000 ? Text("launchParamsFpsUnlimited") : p.Fps.ToString(CultureInfo.CurrentCulture);
            SeriesSToggle.IsOn = p.SeriesS;
        }
        finally
        {
            _loading = false;
        }
        UpdateFramegenHint();
    }

    private static void SelectByValue(ComboBox combo, string value)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && string.Equals(item.Tag as string, value, StringComparison.Ordinal))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        combo.SelectedIndex = 0;
    }

    /// <summary>
    /// 50 系（Blackwell）原生支持 2 倍以上多帧生成，其它卡选择多倍率时会提示可能不生效。
    /// 检测不到显卡时按「未知」处理，不阻塞用户选择。
    /// </summary>
    private void UpdateFramegenHint()
    {
        int multiplier = GetFramegenMultiplier();
        if (multiplier <= 0)
        {
            FramegenHint.Text = Text("launchParamsFgMultiplierOffHint");
            return;
        }

        bool supportsMulti = LauncherGpuVendors.HasBlackwell;
        FramegenHint.Text = supportsMulti
            ? string.Format(CultureInfo.CurrentCulture, Text("launchParamsFgMultiplierOkFormat"), multiplier)
            : string.Format(CultureInfo.CurrentCulture, Text("launchParamsFgMultiplierLimitedFormat"), multiplier);
    }

    private int GetFramegenMultiplier() =>
        FramegenSelector.SelectedItem is ComboBoxItem item && item.Tag is int value ? value : 0;

    private void Res_Changed(object sender, SelectionChangedEventArgs args) => CommitIfReady();
    private void Dlss_Changed(object sender, SelectionChangedEventArgs args) => CommitIfReady();
    private void RayTracing_Changed(object sender, SelectionChangedEventArgs args) => CommitIfReady();
    private void TextureQuality_Changed(object sender, SelectionChangedEventArgs args) => CommitIfReady();
    private void VSync_Changed(object sender, SelectionChangedEventArgs args) => CommitIfReady();
    private void FgType_Changed(object sender, SelectionChangedEventArgs args) => CommitIfReady();

    private void Framegen_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        UpdateFramegenHint();
        CommitIfReady();
    }

    private void Fps_ValueChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (_loading)
            return;
        int fps = (int)Math.Round(args.NewValue / 10) * 10;
        FpsValue.Text = fps >= 1000 ? Text("launchParamsFpsUnlimited") : fps.ToString(CultureInfo.CurrentCulture);
        CommitIfReady();
    }

    private void SeriesS_Toggled(object sender, RoutedEventArgs args) => CommitIfReady();

    private void CommitIfReady()
    {
        if (_loading)
            return;
        var settings = LauncherRuntime.Settings;
        var p = settings.Params;
        p.Res = (ResSelector.SelectedItem as ComboBoxItem)?.Tag as string ?? p.Res;
        p.Dlss = (DlssSelector.SelectedItem as ComboBoxItem)?.Tag as string ?? p.Dlss;
        p.RayTracing = (RayTracingSelector.SelectedItem as ComboBoxItem)?.Tag as string ?? p.RayTracing;
        p.TextureQuality = (TextureQualitySelector.SelectedItem as ComboBoxItem)?.Tag as string ?? p.TextureQuality;
        p.VSync = (VSyncSelector.SelectedItem as ComboBoxItem)?.Tag as string ?? p.VSync;
        p.FgType = (FgTypeSelector.SelectedItem as ComboBoxItem)?.Tag as string ?? p.FgType;
        p.Framegen = GetFramegenMultiplier();
        p.Fps = (int)Math.Round(FpsSlider.Value / 10) * 10;
        p.SeriesS = SeriesSToggle.IsOn;
        // 多倍率帧生成需要运行时标记就绪，引擎侧据此决定是否下发对应开关。
        p.FramegenReady = p.Framegen > 0;
        settings.SyncParamsToLaunchProfile();
        LauncherSettingsStore.Save(settings);
        ParamsChanged?.Invoke(this, EventArgs.Empty);
    }

    // ApplyButton 保持 Dismiss()：它是「确认」，按规矩不套返回音效。
    private void ApplyButton_Click(object sender, RoutedEventArgs args) => Dismiss();

    private void CloseButton_Click(object sender, RoutedEventArgs args) => RequestBack();

    private void Backdrop_Tapped(object sender, TappedRoutedEventArgs args) => RequestBack();

    private void Pane_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != VirtualKey.Escape || _isClosing)
            return;
        args.Handled = true;
        RequestBack();
    }
}
