using System.Linq;
using System.Runtime.InteropServices;
using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;
using WinRT;
using Color = Windows.UI.Color;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private const uint GetHighContrast = 0x42;
    private const int HighContrastOn = 1;
    private const uint SystemColorChangedMessage = 0x0015;
    private const uint SettingChangedMessage = 0x001A;
    private const uint ThemeChangedMessage = 0x031A;
    private readonly UISettings _systemColors = new();
    private DispatcherQueue? _appearanceDispatcher;
    private nint _appearanceHwnd;
    private WindowSubclassProc? _appearanceSubclass;
    private int _systemUpdateQueued;
    private LauncherAppearanceSettings _appearance = LauncherAppearanceSettings.Defaults;
    private LauncherPalette _palette;
    private AppearanceWindowStyle? _appliedWindowStyle;
    private ISystemBackdropControllerWithTargets? _backdropController;
    private SystemBackdropConfiguration? _backdropConfiguration;
    private AppearanceMaterial _appliedMaterial;
    private AppearanceMotionEffects? _appliedMotionEffects;
    private bool _windowActive;
    private bool _highContrast;

    private void InitializeAppearance()
    {
        _appearance = LauncherAppearanceFile.Load();
        _appearanceDispatcher = DispatcherQueue;
        _appearanceHwnd = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        _appearanceSubclass = HandleSystemAppearanceMessage;
        if (!SetWindowSubclass(_appearanceHwnd, _appearanceSubclass, 1, 0))
            _appearanceSubclass = null;
        PreferencesPane.BindShaderCleanup(ClearShadersAsync);
        PreferencesPane.BindStorageGuard(() => _closed || _clearingShaders ||
            Volatile.Read(ref _autoPruningShaders) != 0 || ShaderCacheInUse() ||
            Mcp.McpToolHelpers.DetectRunningGameProcesses(LauncherRuntime.Settings).Running);
        PreferencesPane.BindPortInUse(() => _closed || LauncherProcess.IsRunningNoPump(_gameProcess));
        PreferencesPane.AppearanceChanged += AppearanceChanged;
        _systemColors.ColorValuesChanged += SystemColorsChanged;
        ContentViewport.SizeChanged += AdaptiveViewportChanged;
        // 圆角同步要补几次：构造期那一遍跑在首次布局之前，XAML 里的字面角这时候有的还没进
        // 可视树；Root.Loaded 补一次，各覆盖层（设置页 / 画面参数 / 运行日志 / 仓库面板）
        // 每次展开再补一次 —— UserControl 的模板要到那时才实例化，否则 Win10 档会留着圆角。
        Root.Loaded += (_, _) => SyncCornerRadii(Root);
        PreferencesPane.Opened += (_, _) => SyncCornerRadiiAfterLayout(PreferencesPane);
        PreferencesPane.Loaded += (_, _) => SyncCornerRadiiAfterLayout(PreferencesPane);
        ParamsFlyout.Loaded += (_, _) => SyncCornerRadiiAfterLayout(ParamsFlyout);
        ConsolePane.Loaded += (_, _) => SyncCornerRadiiAfterLayout(ConsolePane);
        RepositoryPickerPanel.Loaded += (_, _) => SyncCornerRadiiAfterLayout(RepositoryPickerPanel);
        Activated += (_, args) =>
        {
            _windowActive = args.WindowActivationState != WindowActivationState.Deactivated;
            if (_backdropConfiguration is not null)
                _backdropConfiguration.IsInputActive = _windowActive;
        };
        ApplyAppearance();
    }

    private void DisposeAppearance()
    {
        _systemColors.ColorValuesChanged -= SystemColorsChanged;
        ContentViewport.SizeChanged -= AdaptiveViewportChanged;
        if (_appearanceSubclass is not null)
            RemoveWindowSubclass(_appearanceHwnd, _appearanceSubclass, 1);
        PreferencesPane.AppearanceChanged -= AppearanceChanged;
        ReleaseBackdrop();
    }

    private void AppearanceChanged(object? sender, LauncherAppearanceSettings settings)
    {
        if (!LauncherThemeSupport.IsSupported)
            settings = WithoutThemePack(settings);
        if (settings == _appearance)
            return;

        bool ratioChanged = settings.WindowRatio != _appearance.WindowRatio;
        _appearance = settings;
        if (ratioChanged)
            ApplyWindowRatio();
        ApplyAppearance();
        PreferencesPane.SetAppearanceSaveFailed(!LauncherAppearanceFile.Save(settings));
    }

    private void SystemColorsChanged(UISettings sender, object args) => QueueSystemAppearance();

    private void AdaptiveViewportChanged(object sender, SizeChangedEventArgs args)
    {
        if (_appearance.ScaleMode != AppearanceScaleMode.Adaptive || args.NewSize.Width <= 0 || args.NewSize.Height <= 0)
            return;

        int scale = _appearance.EffectiveScalePercent(args.NewSize.Width, args.NewSize.Height);
        if (_appearance.UiScale == scale)
            return;

        _appearance = _appearance with { UiScale = scale };
        ResizeScaledContent(args.NewSize.Width, args.NewSize.Height);
    }

    private nint HandleSystemAppearanceMessage(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        if (ShouldSuppressMaximize(message, wParam))
            return 0;

        if (message is SystemColorChangedMessage or SettingChangedMessage or ThemeChangedMessage or DpiChangedMessage)
            QueueSystemAppearance();
        nint result = DefSubclassProc(hwnd, message, wParam, lParam);
        return TryConstrainSizing(message, wParam, lParam) ? 1 : result;
    }

    private void QueueSystemAppearance()
    {
        if (Interlocked.Exchange(ref _systemUpdateQueued, 1) != 0)
            return;

        if (_appearanceDispatcher?.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _systemUpdateQueued, 0);
            if (!_closed)
                ApplyAppearance();
        }) != true)
            Interlocked.Exchange(ref _systemUpdateQueued, 0);
    }

    private void ApplyAppearance()
    {
        var contrast = new HighContrastInfo { Size = (uint)Marshal.SizeOf<HighContrastInfo>() };
        _highContrast = SystemParametersInfoW(GetHighContrast, contrast.Size, ref contrast, 0) && (contrast.Flags & HighContrastOn) != 0;
        var systemForeground = _systemColors.GetColorValue(UIColorType.Foreground);
        bool dark = _appearance.Theme == AppearanceTheme.Dark || (_appearance.Theme == AppearanceTheme.System &&
            2 * systemForeground.R + 5 * systemForeground.G + systemForeground.B > 8 * 128);
        _activeThemePack = _installedThemePacks.FirstOrDefault(theme => theme.Id == _appearance.ActiveThemePackId);
        var accountStyle = _account?.DanmakuStyle;
        string? themeAccent = _appearance.UseThemeColorOverride ? _activeThemePack?.DanmakuAccent : null;
        // Only change the unconfigured default. Keep explicit, theme and account accents intact.
        string? accentId = _appearance.LauncherAccentId;
        if (_appearance.ModernHome && accentId is null && !LauncherPalette.TryParseColor(themeAccent, out _) &&
            !LauncherPalette.TryParseColor(accountStyle?.DisplayAccent, out _))
            accentId = "tianyi-blue";
        _palette = LauncherPalette.Create(_systemColors, dark, _highContrast, accountStyle, themeAccent, accentId);
        ApplySystemAccentResources();
        ThemePlayback.SetPalette(_palette, _highContrast, themeAccent);
        ThemePlayback.SetLoadingScale(_appearance.LoadingStatusBarScalePercent);

        var requestedTheme = _highContrast ? ElementTheme.Default
            : dark ? ElementTheme.Dark : ElementTheme.Light;
        bool rounded = _appearance.WindowStyle == AppearanceWindowStyle.Windows11;
        bool changedStyle = ApplyWindowStyle(rounded);
        if (changedStyle && Root.IsLoaded && Root.RequestedTheme == requestedTheme)
        {
            // Re-resolve the native popup templates' corner resources in the same frame.
            Root.RequestedTheme = Root.ActualTheme == ElementTheme.Light ? ElementTheme.Dark : ElementTheme.Light;
        }
        Root.RequestedTheme = requestedTheme;

        var effectiveMaterial = _highContrast ? AppearanceMaterial.Solid : _appearance.EffectiveMaterial;
        ApplyWindowMaterial(effectiveMaterial);
        bool translucent = _backdropController is not null;

        Color surfaceColor = ResolveMaterialSurfaceColor(_palette.Surface, _palette.IsDark, effectiveMaterial, translucent, _highContrast);
        Color lineColor = ResolveMaterialLineColor(_palette.Line, _palette.IsDark, effectiveMaterial, translucent, _highContrast);

        SetBrush(Root.Resources, "SurfaceBrush", surfaceColor);
        SetBrush(Root.Resources, "SurfaceHoverBrush", _highContrast ? _palette.AccentSoft :
            WithAlpha(LauncherPalette.Mix(_palette.Surface, _palette.Accent, _palette.IsDark ? 0.12 : 0.06),
                translucent ? (byte)Math.Min(255, surfaceColor.A + 22) : (byte)255));
        SetBrush(Root.Resources, "SurfacePressedBrush", _highContrast ? _palette.AccentSoft :
            WithAlpha(LauncherPalette.Mix(_palette.Surface, _palette.Accent, _palette.IsDark ? 0.20 : 0.12),
                translucent ? (byte)Math.Min(255, surfaceColor.A + 34) : (byte)255));
        SetBrush(Root.Resources, "SurfaceHoverBorderBrush", _highContrast ? _palette.Accent :
            LauncherPalette.Mix(_palette.Line, _palette.AccentStrong, _palette.IsDark ? 0.35 : 0.28));
        SetBrush(Root.Resources, "RailButtonHoverBrush", _palette.AccentSoft);
        SetBrush(Root.Resources, "RailButtonPressedBrush", _highContrast ? _palette.AccentSoft :
            LauncherPalette.Mix(_palette.AccentSoft, _palette.Accent, _palette.IsDark ? 0.22 : 0.16));
        SetBrush(Root.Resources, "RailButtonHoverForegroundBrush", _palette.OnAccentSoft);
        SetBrush(Root.Resources, "LineBrush", lineColor);
        SetBrush(Root.Resources, "TextBrush", _palette.Text);
        SetBrush(Root.Resources, "MutedBrush", _palette.Muted);
        SetBrush(Root.Resources, "AccentBrush", _palette.Accent);
        SetBrush(Root.Resources, "AccentLabelBrush", _palette.AccentText);
        SetBrush(Root.Resources, "GreetingAccentBrush", _palette.AccentStrong);
        SetBrush(Root.Resources, "GreetingOnlineBrush", _highContrast ? _palette.Text
            : _palette.IsDark ? ColorHelper.FromArgb(255, 44, 203, 108) : ColorHelper.FromArgb(255, 22, 116, 71));
        SetBrush(Root.Resources, "FocusBrush", _palette.AccentStrong);
        SetBrush(Root.Resources, "FocusHaloBrush", _palette.Background);
        SetBrush(Root.Resources, "BadgeBrush", _palette.AccentSoft);
        SetBrush(Root.Resources, "BadgeLabelBrush", _palette.OnAccentSoft);
        // 仓库面板的语义色：浅色主题下「已部署」原来是系统警示黄，白底上几乎看不见，
        // 现在三种颜色都由 LauncherPalette 按当前表面算到 ≥4.5:1。
        SetBrush(Root.Resources, "RepositoryDeployableBrush", _palette.DeployableStatus);
        SetBrush(Root.Resources, "RepositoryInstalledBrush", _palette.InstalledStatus);
        SetBrush(Root.Resources, "RepositoryNewBadgeBrush", _palette.NewBadge);
        bool lightTextOnAccent = _palette.AccentText.R > 128;
        Color launchHover = _highContrast ? _palette.Accent
            : lightTextOnAccent ? LauncherPalette.Mix(_palette.Accent, Colors.White, 0.10)
            : LauncherPalette.Mix(_palette.Accent, Colors.White, 0.22);
        Color launchPressed = _highContrast ? _palette.Accent
            : lightTextOnAccent ? LauncherPalette.Mix(_palette.Accent, Colors.Black, 0.22)
            : LauncherPalette.Mix(_palette.Accent, Colors.Black, 0.10);
        Color launchBorder = _highContrast ? _palette.AccentText
            : LauncherPalette.Mix(_palette.Accent, Colors.White, _palette.IsDark ? 0.24 : 0.16);
        SetBrush(Root.Resources, "LaunchHoverBrush", launchHover);
        SetBrush(Root.Resources, "LaunchPressedBrush", launchPressed);
        SetBrush(Root.Resources, "LaunchBorderBrush", launchBorder);
        ApplyOnlineStatusAppearance(rounded);
        // Subtle vertical luminance gradient that keeps >=4.5:1 contrast for both white and dark ink labels.
        LaunchButton.Background = _highContrast
            ? new SolidColorBrush(_palette.Accent)
            : lightTextOnAccent
                ? VerticalGradient(_palette.Accent, LauncherPalette.Mix(_palette.Accent, Colors.Black, 0.16))
                : VerticalGradient(LauncherPalette.Mix(_palette.Accent, Colors.White, 0.14), _palette.Accent);
        Root.Background = new SolidColorBrush(translucent ? Colors.Transparent : _palette.Background);
        TitleBar.Background = new SolidColorBrush(translucent ? LauncherPalette.WithAlpha(_palette.Title, _palette.IsDark ? (byte)112 : (byte)138) : _palette.Title);
        SetCaptionColors();
        ApplyHomeLayout(rounded);
        ApplyStageAppearance();
        if (_appearance.ScaleMode == AppearanceScaleMode.Adaptive)
            _appearance = _appearance with { UiScale = _appearance.EffectiveScalePercent(ContentViewport.ActualWidth, ContentViewport.ActualHeight) };
        ResizeScaledContent(ContentViewport.ActualWidth, ContentViewport.ActualHeight);
        PreferencesPane.ApplyAppearance(_appearance, _palette, _text, _highContrast, _account is not null, accountStyle);
        ApplyMotionEffects();
        ApplyConsolePalette();
        ApplyParamsFlyoutPalette();
        ApplySettingsRail();
        _mainFocusFrost.UpdateTheme(_palette, _highContrast, _reduceMotion);
        ApplyDashboardCardsPalette(_palette, _highContrast);
        ApplyRepositoryPickerPalette(_palette, _highContrast);
        RefreshNicknameRankBadges();
        // Every repaint is also the moment a theme plugin should hear about, so a handler that
        // only wants the fresh palette does not have to poll.
        _pluginHost?.RaiseThemeChanged();
        _widgetsSurface?.SetModernHome(_appearance.ModernHome);
        _widgetsSurface?.RefreshContent(forceRebuild: true);
    }

    /// <summary>
    /// Writes one palette brush, after letting a plugin theme replace it.
    ///
    /// The override is applied here rather than at each call site so every brush the shell
    /// paints — including the ones set from other partials — goes through the same gate, and
    /// clearing an override simply restores the player's colour on the next repaint.
    /// </summary>
    private void SetBrush(ResourceDictionary resources, string key, Color color)
    {
        // 高对比度下插件配色会把对比度压回「普通」：系统无障碍设置优先于插件主题。
        if (!_highContrast && _pluginHost?.BrushOverrideFor(key) is { } overridden)
            color = overridden;
        if (resources[key] is SolidColorBrush brush && brush.Color != color)
            brush.Color = color;
    }

    /// <summary>
    /// 运行日志二级界面跟随外壳调色板。日志正文区用比卡片更深/更浅的专用底色，
    /// 保证等宽字体在小字号下也有足够对比度。
    /// </summary>
    private void ApplyConsolePalette()
    {
        var logSurface = _highContrast ? _palette.Surface
            : _palette.IsDark ? LauncherPalette.Mix(_palette.Surface, Colors.Black, 0.28)
            : LauncherPalette.Mix(_palette.Surface, Colors.White, 0.45);
        var logText = _highContrast ? _palette.Text
            : _palette.IsDark ? LauncherPalette.Mix(_palette.Text, Colors.White, 0.18)
            : LauncherPalette.Mix(_palette.Text, Colors.Black, 0.12);
        ConsolePane.ApplyPalette(
            new SolidColorBrush(_palette.Surface), new SolidColorBrush(_palette.Line),
            new SolidColorBrush(_palette.Text), new SolidColorBrush(_palette.Text),
            new SolidColorBrush(_palette.Muted), new SolidColorBrush(_palette.AccentStrong),
            new SolidColorBrush(_palette.AccentSoft), new SolidColorBrush(logSurface),
            new SolidColorBrush(logText), new SolidColorBrush(_palette.Background), _palette.IsDark, _highContrast);
        ConsolePane.SetReduceMotion(_reduceMotion);
    }

    /// <summary>画面参数浮层跟随外壳调色板。</summary>
    private void ApplyParamsFlyoutPalette()
    {
        ParamsFlyout.ApplyPalette(
            new SolidColorBrush(_palette.Surface), new SolidColorBrush(_palette.Line),
            new SolidColorBrush(_palette.Text), new SolidColorBrush(_palette.Text),
            new SolidColorBrush(_palette.Muted), new SolidColorBrush(_palette.Accent),
            new SolidColorBrush(_palette.AccentSoft), new SolidColorBrush(_palette.AccentText),
            new SolidColorBrush(_palette.Background), _palette.IsDark, _highContrast,
            new SolidColorBrush(_palette.AccentStrong), new SolidColorBrush(_palette.OnAccentSoft));
        ParamsFlyout.SetReduceMotion(_reduceMotion);
        AiChatDrawer.ApplyPalette(
            new SolidColorBrush(_palette.Surface), new SolidColorBrush(_palette.Line),
            new SolidColorBrush(_palette.Text), new SolidColorBrush(_palette.Text),
            new SolidColorBrush(_palette.Muted), new SolidColorBrush(_palette.Accent),
            new SolidColorBrush(_palette.AccentSoft), new SolidColorBrush(_palette.AccentText),
            _palette.IsDark, _highContrast,
            new SolidColorBrush(_palette.AccentStrong), new SolidColorBrush(_palette.OnAccentSoft));
        AiChatDrawer.SetReduceMotion(_reduceMotion);
        AiChatDrawer.ApplyCornerStyle(_appearance.WindowStyle == AppearanceWindowStyle.Windows11);
    }

    /// <summary>
    /// 「启动器动态效果」在窗口这一层的落点。
    /// 完整：所有 in-app 面继续用 AcrylicBrush 毛玻璃，窗口材质按用户选的原样生效。
    /// 极速：窗口材质已经由 <see cref="LauncherAppearanceSettings.EffectiveMaterial"/> 降级成纯色，
    /// 这里再把日志页、参数浮层、按钮焦点霜化这类 in-app 毛玻璃一起换成等效的半透明实色 tint。
    /// 切换立即生效：本方法只改笔刷引用，不重建控件，也不要求重启。
    /// </summary>
    private void ApplyMotionEffects()
    {
        var effects = _appearance.MotionEffects;
        ConsolePane.SetMotionEffects(effects);
        ParamsFlyout.SetMotionEffects(effects);
        AiChatDrawer.SetMotionEffects(effects);
        UpdateAiEntrySweep();
        RepositoryPickerPanel.SetMotionEffects(effects);
        _mainFocusFrost.SetMotionEffects(effects);

        if (_appliedMotionEffects == effects)
            return;

        _appliedMotionEffects = effects;
        LauncherLog.Write("appearance", effects == AppearanceMotionEffects.Speed
            ? "动态效果：极速（全部压暗，材质临时改为纯色）"
            : "动态效果：完整（毛玻璃）");
    }

    private void ApplySystemAccentResources()
    {
        Application.Current.Resources["SystemAccentColor"] = _palette.Accent;
    }

    private void SetCaptionColors()
    {
        if (!ExtendsContentIntoTitleBar || !AppWindowTitleBar.IsCustomizationSupported())
            return;

        var caption = AppWindow.TitleBar;
        caption.ButtonBackgroundColor = Colors.Transparent;
        caption.ButtonForegroundColor = _palette.Text;
        caption.ButtonInactiveBackgroundColor = Colors.Transparent;
        caption.ButtonInactiveForegroundColor = _palette.Muted;
        caption.ButtonHoverBackgroundColor = _palette.AccentSoft;
        caption.ButtonHoverForegroundColor = _palette.OnAccentSoft;
        caption.ButtonPressedBackgroundColor = _palette.Accent;
        caption.ButtonPressedForegroundColor = _palette.AccentText;
    }

    private static readonly FontFamily FluentIconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private static readonly FontFamily LegacyIconFont = new("Segoe MDL2 Assets");
    private FontFamily _iconFontFamily = FluentIconFont;

    /// <summary>
    /// Win11 用自己的那套图标（Fluent Icons，带 MDL2 回退），Win10 换成纯 MDL2。
    /// <para>
    /// 逐元素改而不是换资源字典：FontIcon 的 FontFamily 是静态资源，换字典不会重解析；
    /// 而窗口风格是运行时切换的，只能遍历可视树补一次。风格切换很少发生，代价可以忽略。
    /// 弹出层里的图标（菜单、下拉候选）挂在自己的可视树上，单独走一遍。
    /// </para>
    /// </summary>
    private void ApplyWindowStyleIconFont(bool windows11)
    {
        _iconFontFamily = windows11 ? FluentIconFont : LegacyIconFont;
        ApplyIconFontTo(Root, _iconFontFamily);
    }

    /// <summary>弹出层不挂在主可视树上，打开时单独补一次。</summary>
    internal void ApplyIconFontToFlyout(DependencyObject? flyoutRoot) => ApplyIconFontTo(flyoutRoot, _iconFontFamily);

    private void ApplyIconFontTo(DependencyObject? root, FontFamily family)
    {
        if (root is null)
            return;
        if (root is FontIcon icon)
        {
            // Tag="KeepLegacyIconFont" 的图标固定用 MDL2：同一个码位在 Fluent Icons 里
            // 是实心字形，跟着窗口风格切换会变成实心，和设计稿对不上。
            if (!string.Equals(icon.Tag as string, "KeepLegacyIconFont", StringComparison.Ordinal))
                icon.FontFamily = family;
        }
        int children = VisualTreeHelper.GetChildrenCount(root);
        for (int index = 0; index < children; index++)
            ApplyIconFontTo(VisualTreeHelper.GetChild(root, index), family);
    }

    private bool ApplyWindowStyle(bool rounded)
    {
        if (_appliedWindowStyle == _appearance.WindowStyle)
            return false;

        _appliedWindowStyle = _appearance.WindowStyle;
        // 图标字体跟着窗口风格走：Win11 用 Fluent 图标字体（带回退），Win10 上的
        // Fluent Icons 字体不一定存在，退回纯 MDL2，才不会出现方框或错位字形。
        ApplyWindowStyleIconFont(rounded);
        GreetingAvatarButton.Template = (ControlTemplate)Root.Resources[rounded ? "SolidSurfaceButtonTemplate" : "UnframedButtonTemplate"];
        // 圆角同理：Win10 档整窗直角，Win11 档回到设计稿的圆角。资源级 + 代码级 + 元素级一起改，
        // 原值登记在 MainWindow.CornerRadii.cs，切回 Win11 能逐元素还原。
        ApplyCornerRadii(rounded);

        // 窗口外框的 DWM 圆角只跟系统版本有关，和界面直角是两件事，保持原样。
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            int cornerPreference = rounded ? 2 : 1; // DWMWCP_ROUND / DWMWCP_DONOTROUND
            _ = DwmSetWindowAttribute(_appearanceHwnd, 33, ref cornerPreference, sizeof(int));
        }
        return true;
    }

    private void ApplyWindowMaterial(AppearanceMaterial material)
    {
        var theme = _palette.IsDark ? SystemBackdropTheme.Dark : SystemBackdropTheme.Light;
        if (_appliedMaterial == material)
        {
            if (_backdropController is MicaController existingMica)
                ConfigureMica(existingMica, material, theme);
            else if (_backdropController is DesktopAcrylicController existingAcrylic)
                ConfigureAcrylic(existingAcrylic, material, theme);
            else if (_backdropConfiguration is not null)
                _backdropConfiguration.Theme = theme;
            return;
        }
        _appliedMaterial = material;

        if ((material is AppearanceMaterial.Mica or AppearanceMaterial.MicaAlt) && _backdropController is MicaController mica)
        {
            ConfigureMica(mica, material, theme);
            return;
        }
        if ((material is AppearanceMaterial.AcrylicThin or AppearanceMaterial.AcrylicBase) && _backdropController is DesktopAcrylicController acrylic)
        {
            ConfigureAcrylic(acrylic, material, theme);
            return;
        }

        ReleaseBackdrop();
        if (material == AppearanceMaterial.Solid)
            return;

        try
        {
            DispatcherQueue.EnsureSystemDispatcherQueue();
            bool wantsMica = material is AppearanceMaterial.Mica or AppearanceMaterial.MicaAlt;
            if (wantsMica && MicaController.IsSupported())
            {
                var controller = new MicaController();
                ConfigureMica(controller, material, theme);
                if (ConnectBackdrop(controller, theme))
                    return;
            }
            if (DesktopAcrylicController.IsSupported())
            {
                var controller = new DesktopAcrylicController();
                ConfigureAcrylic(controller, material, theme);
                _ = ConnectBackdrop(controller, theme);
            }
        }
        catch (Exception error) when (error is COMException or InvalidOperationException or NotSupportedException)
        {
            ReleaseBackdrop(); // Unsupported environments retain the usable solid palette.
        }
    }

    private void ConfigureMica(MicaController mica, AppearanceMaterial material, SystemBackdropTheme theme)
    {
        mica.Kind = material == AppearanceMaterial.MicaAlt ? MicaKind.BaseAlt : MicaKind.Base;
        mica.TintColor = _palette.Background;
        mica.FallbackColor = _palette.Background;
        mica.TintOpacity = _palette.IsDark
            ? (material == AppearanceMaterial.MicaAlt ? 0.68f : 0.56f)
            : (material == AppearanceMaterial.MicaAlt ? 0.62f : 0.48f);
        mica.LuminosityOpacity = _palette.IsDark ? 0.94f : 0.96f;
        if (_backdropConfiguration is not null)
        {
            _backdropConfiguration.Theme = theme;
            _backdropConfiguration.IsInputActive = _windowActive;
        }
    }

    private void ConfigureAcrylic(DesktopAcrylicController acrylic, AppearanceMaterial material, SystemBackdropTheme theme)
    {
        bool thin = material == AppearanceMaterial.AcrylicThin;
        acrylic.Kind = thin ? DesktopAcrylicKind.Thin : DesktopAcrylicKind.Base;
        acrylic.TintColor = _palette.IsDark ? _palette.Background : _palette.Title;
        acrylic.FallbackColor = _palette.Background;
        acrylic.TintOpacity = thin
            ? (_palette.IsDark ? 0.24f : 0.26f)
            : (_palette.IsDark ? 0.52f : 0.50f);
        acrylic.LuminosityOpacity = thin
            ? (_palette.IsDark ? 0.56f : 0.78f)
            : (_palette.IsDark ? 0.82f : 0.88f);
        if (_backdropConfiguration is not null)
        {
            _backdropConfiguration.Theme = theme;
            _backdropConfiguration.IsInputActive = _windowActive;
        }
    }

    private bool ConnectBackdrop(ISystemBackdropControllerWithTargets controller, SystemBackdropTheme theme)
    {
        _backdropController = controller;
        _backdropConfiguration = new SystemBackdropConfiguration { IsInputActive = _windowActive, Theme = theme };
        controller.SetSystemBackdropConfiguration(_backdropConfiguration);
        if (controller.AddSystemBackdropTarget(this.As<ICompositionSupportsSystemBackdrop>()))
            return true;

        ReleaseBackdrop();
        return false;
    }

    private void ReleaseBackdrop()
    {
        var controller = _backdropController;
        _backdropController = null;
        _backdropConfiguration = null;
        (controller as IDisposable)?.Dispose();
    }

    private void ApplyStageAppearance()
    {
        var configured = _configuration.Background.Color;
        bool hasColor = !_highContrast && !string.Equals(configured, "#FFF7FA", StringComparison.OrdinalIgnoreCase) &&
            LauncherPalette.TryParseColor(configured, out _);
        var baseColor = _palette.Background;
        if (hasColor && LauncherPalette.TryParseColor(configured, out var color))
        {
            // Keep the operator's hue while maintaining contrast with launcher text.
            baseColor = LauncherPalette.Mix(_palette.Background, color, _palette.IsDark ? 0.22 : 0.4);
        }

        Stage.Background = !hasColor ? null : new SolidColorBrush(_backdropController is null ? baseColor
            : LauncherPalette.WithAlpha(baseColor, 145));
        // Operator-supplied media and OS contrast settings take precedence over the default artwork.
        bool showImage = !_highContrast && BackdropImage.Source is not null;
        BackdropLayer.Visibility = showImage ? Visibility.Visible : Visibility.Collapsed;
        // 极速档的材质生效值是纯色，背景也要跟着变成纯色：不铺渐变底图。
        // 完整档保留原来的渐变熏陶底图（就是那层随主题色走的背景）。
        bool speedEffects = _appearance.MotionEffects == AppearanceMotionEffects.Speed;
        bool defaultBackground = !speedEffects && !_highContrast && !showImage && !hasColor;
        bool showArtwork = defaultBackground && !_appearance.ModernHome && _appearance.EffectiveMaterial == AppearanceMaterial.Solid;
        UpdateModernBackdrop(defaultBackground && _appearance.ModernHome);
        BrandArtwork.Visibility = showArtwork ? Visibility.Visible : Visibility.Collapsed;
        if (speedEffects)
            Stage.Background = new SolidColorBrush(_palette.Background);
        if (showArtwork)
        {
            BrandArtwork.Background = VerticalGradient(
                LauncherPalette.Mix(_palette.Background, _palette.Line, 0.40),
                LauncherPalette.Mix(_palette.Background, _palette.Accent, _palette.IsDark ? 0.16 : 0.06));
        }
        UpdateSettingsRailSurface();
    }

    private static LinearGradientBrush VerticalGradient(Color top, Color bottom)
    {
        var brush = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(0, 1) };
        brush.GradientStops.Add(new GradientStop { Color = top, Offset = 0 });
        brush.GradientStops.Add(new GradientStop { Color = bottom, Offset = 1 });
        return brush;
    }

    private static Color ResolveMaterialSurfaceColor(Color baseSurface, bool isDark,
        AppearanceMaterial material, bool translucent, bool highContrast)
    {
        if (highContrast || !translucent || material == AppearanceMaterial.Solid)
            return baseSurface;

        if (isDark)
        {
            byte alpha = material switch
            {
                AppearanceMaterial.AcrylicThin => 0x76,  // ~46% glass
                AppearanceMaterial.AcrylicBase => 0x92,  // ~57% glass
                AppearanceMaterial.MicaAlt => 0xB0,      // ~69% MicaAlt
                _ => 0xBC,                               // ~74% Mica
            };
            return WithAlpha(baseSurface, alpha);
        }
        else
        {
            byte alpha = material switch
            {
                AppearanceMaterial.AcrylicThin => 0x98,  // ~60% frosted white
                AppearanceMaterial.AcrylicBase => 0xB2,  // ~70% frosted white
                AppearanceMaterial.MicaAlt => 0xC6,      // ~78% MicaAlt white
                _ => 0xD2,                               // ~82% Mica white
            };
            return ColorHelper.FromArgb(alpha, 0xFF, 0xFF, 0xFF);
        }
    }

    private static Color ResolveMaterialLineColor(Color baseLine, bool isDark,
        AppearanceMaterial material, bool translucent, bool highContrast)
    {
        if (highContrast || !translucent || material == AppearanceMaterial.Solid)
            return baseLine;

        if (isDark)
        {
            byte alpha = material switch
            {
                AppearanceMaterial.AcrylicThin => 0x2B,
                AppearanceMaterial.AcrylicBase => 0x24,
                _ => 0x1D,
            };
            return ColorHelper.FromArgb(alpha, 0xFF, 0xFF, 0xFF);
        }
        else
        {
            byte alpha = material switch
            {
                AppearanceMaterial.AcrylicThin => 0x1A,
                AppearanceMaterial.AcrylicBase => 0x17,
                _ => 0x14,
            };
            return ColorHelper.FromArgb(alpha, 0x00, 0x00, 0x00);
        }
    }

    private static Color WithAlpha(Color color, byte alpha) =>
        ColorHelper.FromArgb(alpha, color.R, color.G, color.B);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int valueSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct HighContrastInfo { public uint Size, Flags; public nint DefaultScheme; }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfoW(uint action, uint size, ref HighContrastInfo value, uint flags);

    private delegate nint WindowSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint hwnd, WindowSubclassProc callback, nuint id, nuint data);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint hwnd, WindowSubclassProc callback, nuint id);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern nint DefSubclassProc(nint hwnd, uint message, nuint wParam, nint lParam);
}
