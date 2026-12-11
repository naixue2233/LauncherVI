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
    private static readonly (string Key, int Value)[] FramegenModes = LauncherOptionSets.FramegenMultipliers;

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

    private readonly Control[] _focusStops;

    public LaunchParamsFlyoutPane()
    {
        InitializeComponent();
        PaneTranslation.X = PaneWidthValue;
        _focusStops = [CloseButton, OverrideGameSettingsToggle, PerRepoToggle, ResSelector, DlssSelector, RayTracingSelector,
            TextureQualitySelector, VSyncSelector, FgTypeSelector, FramegenSelector, FpsSlider,
            SeriesSToggle, ApplyButton];
        foreach (Control stop in _focusStops)
            stop.GotFocus += FocusStop_GotFocus;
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
        OverrideGameSettingsLabel.Text = Text("launchParamsOverrideTitle");
        OverrideGameSettingsHint.Text = Text("launchParamsOverrideHint");
        PerRepoLabel.Text = Text("launchParamsPerRepoTitle");
        PerRepoHint.Text = Text("launchParamsPerRepoHint");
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
        AutomationProperties.SetName(OverrideGameSettingsToggle, Text("launchParamsOverrideTitle"));
        AutomationProperties.SetName(PerRepoToggle, Text("launchParamsPerRepoTitle"));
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

        Color backdropTint = highContrast
            ? backdropColor
            : isDark
                ? backdropColor
                : LauncherPalette.Mix(elevated, backdropColor, 0.30);
        BackdropAcrylic.TintColor = backdropTint;
        BackdropAcrylic.TintOpacity = highContrast ? 1 : isDark ? 0.48 : 0.50;
        BackdropAcrylic.TintLuminosityOpacity = highContrast ? 1 : isDark ? 0.62 : 0.82;
        BackdropAcrylic.FallbackColor = highContrast
            ? backdropColor
            : LauncherPalette.WithAlpha(LauncherPalette.Mix(backdropTint, elevated, 0.18), isDark ? (byte)214 : (byte)222);
        Backdrop.Background = highContrast ? new SolidColorBrush(backdropColor) : BackdropAcrylic;

        PaneAcrylic.TintColor = elevated;
        PaneAcrylic.TintOpacity = highContrast ? 1 : isDark ? 0.88 : 0.88;
        PaneAcrylic.TintLuminosityOpacity = highContrast ? 1 : isDark ? 0.90 : 0.95;
        PaneAcrylic.FallbackColor = elevated;
        PaneSurface.Background = highContrast ? (Brush)Resources["FpSurfaceBrush"] : PaneAcrylic;
        PaneSurface.BorderBrush = (Brush)Resources["FpLineBrush"];
        PaneHeading.Foreground = (Brush)Resources["FpTitleBrush"];
        CloseButton.Foreground = (Brush)Resources["FpMutedBrush"];
        CloseButton.FocusVisualPrimaryBrush = (Brush)Resources["FpAccentBrush"];
        CloseButton.FocusVisualSecondaryBrush = (Brush)Resources["FpAccentSoftBrush"];
        FpsValue.Foreground = (Brush)Resources["FpTextBrush"];
        DlssHint.Foreground = (Brush)Resources["FpMutedBrush"];
        FgTypeHint.Foreground = (Brush)Resources["FpMutedBrush"];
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
        // 唯一进 alpha 动画的是这层压在合成表面上的遮罩，所以它必须始终是实色 tint；
        // 面板自己的 AcrylicBrush 只在「完整/极速」之间换引用，永远不参与 opacity 动画。
        // 高对比度同样要落成实色（不透明），否则毛玻璃会重新进入 opacity 动画的路径。
        _backdropSpeedTint ??= new SolidColorBrush();
        var backdropTint = _highContrast
            ? LauncherPalette.OpaqueSpeedTint(BackdropAcrylic)
            : LauncherPalette.SpeedTint(BackdropAcrylic);
        if (_backdropSpeedTint.Color != backdropTint)
            _backdropSpeedTint.Color = backdropTint;
        // 整窗遮罩在完整档用毛玻璃：实色 tint 会把桌面糊成一片白（「打开面板后背景没模糊了」）。
        // 遮罩固定实色：亚克力层做透明度动画 / 反复挂摘会让合成层重建（见 SettingsPane 注释）。
        Brush backdropWanted = _backdropSpeedTint;
        if (!ReferenceEquals(Backdrop.Background, backdropWanted))
            Backdrop.Background = backdropWanted;

        if (_highContrast)
            return;

        if (_motionEffects == AppearanceMotionEffects.Full)
        {
            if (!ReferenceEquals(PaneSurface.Background, PaneAcrylic))
                PaneSurface.Background = PaneAcrylic;
            return;
        }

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
        RestoreBackdropBrush();
        OverlayRoot.Opacity = 1;
        Backdrop.Opacity = 0;
        PaneTranslation.X = PaneWidthValue;
        Animate(opening: true, _animationGeneration);
        DeferFocus(CloseButton);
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
        LogBackdropState(opening ? "打开动画开始" : "返回主界面动画开始", opening, generation);
        if (_reduceMotion)
        {
            OverlayRoot.Opacity = 1;
            Backdrop.Opacity = opening ? 1 : 0;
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

        if (ScrimSnapsInsteadOfFading)
        {
            Backdrop.Opacity = opening ? 1 : 0;
        }
        else
        {
            var fade = new DoubleAnimation
            {
                From = opening ? 0 : 1,
                To = opening ? 1 : 0,
                Duration = duration,
                EasingFunction = easing,
            };
            Storyboard.SetTarget(fade, Backdrop);
            Storyboard.SetTargetProperty(fade, "Opacity");
            storyboard.Children.Add(fade);
        }

        storyboard.Completed += (_, _) => CompleteAnimation(opening, generation);
        _activeStoryboard = storyboard;
        storyboard.Begin();
    }

    /// <summary>遮罩是亚克力/未知画刷时不做 Opacity 动画，直接置位，避免合成层重采样 backdrop。</summary>
    private bool ScrimSnapsInsteadOfFading => Backdrop.Background is not SolidColorBrush;

    private void CompleteAnimation(bool opening, int generation)
    {
        if (generation != _animationGeneration)
            return;
        if (opening)
        {
            PaneTranslation.X = 0;
            OverlayRoot.Opacity = 1;
            Backdrop.Opacity = 1;
            return;
        }

        // 收尾：实色遮罩归零并摘掉画刷（不留半透明残值），再把整层折叠。
        // 参数面板的 AcrylicBrush 只是被折叠，全程没有参加过 alpha 动画。
        PaneTranslation.X = PaneWidthValue;
        Backdrop.Opacity = 0;
        // 不摘画刷：见 SettingsPane，亚克力摘挂会重建合成层。
        OverlayRoot.Opacity = 1;
        LogBackdropState("返回主界面收尾（折叠）", opening: false, generation);
        _isOpen = false;
        _isClosing = false;
        _activeStoryboard = null;
        Visibility = Visibility.Collapsed;
        Dismissed?.Invoke(this, EventArgs.Empty);
        _returnFocus?.Focus(FocusState.Programmatic);
    }

    /// <summary>
    /// 返回主界面时背景闪不闪，取决于「谁在做 alpha 动画」。这行日志留下证据：
    /// 遮罩是不是实色、当前不透明度、参数面板的毛玻璃层有没有被动画碰过。
    /// </summary>
    private void LogBackdropState(string stage, bool opening, int generation) =>
        LauncherLog.Write("backdrop",
            $"params {stage}: opening={opening} gen={generation} " +
            $"overlayOpacity={OverlayRoot.Opacity:0.###} scrimOpacity={Backdrop.Opacity:0.###} " +
            $"scrimBrush={LauncherPaneDiagnostics.DescribeBrush(Backdrop.Background)} " +
            $"paneBrush={LauncherPaneDiagnostics.DescribeBrush(PaneSurface.Background)} " +
            $"paneOpacity={PaneSurface.Opacity:0.###}");

    /// <summary>收尾时摘掉了实色遮罩的画刷，重新打开要装回去（颜色由等效实色算好，不重算）。</summary>
    private void RestoreBackdropBrush()
    {
        if (Backdrop.Background is null)
            ApplySurfaceEffects();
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
        var settings = LauncherRuntime.Settings;
        string repo = settings.Ui.SelectedRepo;
        var p = settings.EffectiveParamsFor(repo);
        _loading = true;
        try
        {
            OverrideGameSettingsToggle.IsOn = p.OverrideGameSettings;
            PerRepoToggle.IsEnabled = LauncherSettings.SupportsRepoParamsOverride(repo);
            PerRepoToggle.IsOn = settings.HasRepoParamsOverride(repo);
            ApplyPresetControlsEnabled(p.OverrideGameSettings);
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
        UpdateAdvisoryHints();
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

    private void UpdateAdvisoryHints()
    {
        string? dlss = (DlssSelector.SelectedItem as ComboBoxItem)?.Tag as string;
        string? dlssKey = LauncherGpuInventory.DlssAdvisoryKey(dlss);
        bool dlssEnabled = !string.IsNullOrEmpty(dlss) && !string.Equals(dlss, "off", StringComparison.OrdinalIgnoreCase);
        string dlssText = LauncherLaunch.CombineAdvisoryWithExtraReadiness(dlssKey, "dlss", dlssEnabled, Text);
        DlssHint.Text = dlssText;
        DlssHint.Visibility = dlssText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        string? fgType = (FgTypeSelector.SelectedItem as ComboBoxItem)?.Tag as string;
        string? fgKey = LauncherGpuInventory.FgTypeAdvisoryKey(fgType);
        string? fgExtraId = LauncherLaunch.ExtraIdForFramegenType(fgType);
        string fgText = LauncherLaunch.CombineAdvisoryWithExtraReadiness(fgKey, fgExtraId ?? string.Empty, fgExtraId is not null, Text);
        FgTypeHint.Text = fgText;
        FgTypeHint.Visibility = fgText.Length == 0 ? Visibility.Collapsed : Visibility.Visible;

        UpdateFramegenHint();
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
            string? fgType = (FgTypeSelector.SelectedItem as ComboBoxItem)?.Tag as string;
            bool explicitBackend = !string.IsNullOrEmpty(fgType)
                && !string.Equals(fgType, "auto", StringComparison.OrdinalIgnoreCase);
            FramegenHint.Text = Text(explicitBackend
                ? "launchParamsFgMultiplierNeededHint"
                : "launchParamsFgMultiplierOffHint");
            return;
        }

        bool supportsMulti = LauncherGpuVendors.HasBlackwell;
        FramegenHint.Text = supportsMulti
            ? string.Format(CultureInfo.CurrentCulture, Text("launchParamsFgMultiplierOkFormat"), multiplier)
            : string.Format(CultureInfo.CurrentCulture, Text("launchParamsFgMultiplierLimitedFormat"), multiplier);
    }

    private int GetFramegenMultiplier() =>
        FramegenSelector.SelectedItem is ComboBoxItem item && item.Tag is int value ? value : 0;

    private void ApplyPresetControlsEnabled(bool enabled)
    {
        ResSelector.IsEnabled = enabled;
        DlssSelector.IsEnabled = enabled;
        RayTracingSelector.IsEnabled = enabled;
        TextureQualitySelector.IsEnabled = enabled;
        VSyncSelector.IsEnabled = enabled;
        FgTypeSelector.IsEnabled = enabled;
        FramegenSelector.IsEnabled = enabled;
        FpsSlider.IsEnabled = enabled;
        SeriesSToggle.IsEnabled = enabled;
    }

    private void OverrideGameSettings_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        SoundRequested?.Invoke(this, "toggle");
        ApplyPresetControlsEnabled(OverrideGameSettingsToggle.IsOn);
        CommitIfReady();
    }

    private void PerRepo_Toggled(object sender, RoutedEventArgs args)
    {
        if (_loading)
            return;
        SoundRequested?.Invoke(this, "toggle");
        var settings = LauncherRuntime.Settings;
        settings.SetRepoParamsOverride(settings.Ui.SelectedRepo, PerRepoToggle.IsOn);
        LauncherSettingsStore.Save(settings);
        Refresh();
        ParamsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Res_Changed(object sender, SelectionChangedEventArgs args) => CommitIfReady();
    private void Dlss_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        UpdateAdvisoryHints();
        CommitIfReady();
    }
    private void RayTracing_Changed(object sender, SelectionChangedEventArgs args) => CommitIfReady();
    private void TextureQuality_Changed(object sender, SelectionChangedEventArgs args) => CommitIfReady();
    private void VSync_Changed(object sender, SelectionChangedEventArgs args) => CommitIfReady();
    private void FgType_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_loading)
            return;
        UpdateAdvisoryHints();
        CommitIfReady();
    }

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
        var p = settings.EffectiveParamsFor(settings.Ui.SelectedRepo);
        p.OverrideGameSettings = OverrideGameSettingsToggle.IsOn;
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

    private void ApplyButton_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is VirtualKey.Enter or VirtualKey.GamepadA or VirtualKey.Space)
        {
            args.Handled = true;
            Dismiss();
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs args) => RequestBack();

    private void CloseButton_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is VirtualKey.Enter or VirtualKey.GamepadA or VirtualKey.Space)
        {
            args.Handled = true;
            RequestBack();
        }
    }

    private void Backdrop_Tapped(object sender, TappedRoutedEventArgs args) => RequestBack();

    private void Pane_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (_isClosing)
            return;
        if (args.Key == VirtualKey.Escape)
        {
            args.Handled = true;
            RequestBack();
            return;
        }

        if (args.Key == VirtualKey.Tab)
        {
            args.Handled = true;
            bool backwards = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            MoveFocusStop(backwards ? -1 : 1);
        }
    }

    private void MoveFocusStop(int delta)
    {
        object? focused = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) : null;
        int index = Array.IndexOf(_focusStops, focused as Control);
        int start = index < 0 ? (delta > 0 ? -1 : _focusStops.Length) : index;
        for (int step = 0; step < _focusStops.Length; step++)
        {
            index = (start + delta * (step + 1) + _focusStops.Length * 2) % _focusStops.Length;
            Control candidate = _focusStops[index];
            if (candidate.Visibility == Visibility.Visible && candidate.IsEnabled && candidate.IsTabStop)
            {
                DeferFocus(candidate);
                return;
            }
        }
    }

    private void FocusStop_GotFocus(object sender, RoutedEventArgs args)
    {
        if (sender is Control control && !_reduceMotion)
            control.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = true });
    }

    private void DeferFocus(Control? control, FocusState state = FocusState.Programmatic, int attempts = 2)
    {
        if (control is null)
            return;

        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (Visibility != Visibility.Visible || _isClosing || !control.IsEnabled)
                    return;
                if (control.Focus(state) || attempts <= 1)
                    return;
                DeferFocus(control, state, attempts - 1);
            }))
        {
            control.Focus(state);
        }
    }
}
