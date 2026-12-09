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

    // 液态玻璃档的标题栏玻璃层。复用同一个实例：每次 ApplyAppearance 都 new 一个 AcrylicBrush
    // 会让 WinUI 反复重建合成层，切主题时肉眼可见地闪一下。
    private AcrylicBrush? _titleBarGlass;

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
        _palette = LauncherPalette.Create(_systemColors, dark, _highContrast, accountStyle, themeAccent, _appearance.LauncherAccentId);
        ApplySystemAccentResources();
        ThemePlayback.SetPalette(_palette, _highContrast, themeAccent);
        ThemePlayback.SetLoadingScale(_appearance.LoadingStatusBarScalePercent);

        var requestedTheme = _highContrast ? ElementTheme.Default
            : dark ? ElementTheme.Dark : ElementTheme.Light;
        // 玻璃配方必须在 ApplyWindowStyle → ApplyCornerRadii 之前配好：
        // 那一趟要读 LauncherGlass.RadiusScale 才能把 6/10 放大成玻璃档的 11/18。
        LauncherGlass.Configure(_appearance.WindowStyle, _highContrast, _appearance.MotionEffects, _palette.IsDark);
        bool rounded = _appearance.Rounded;
        bool changedStyle = ApplyWindowStyle(rounded);
        if (changedStyle && Root.IsLoaded && Root.RequestedTheme == requestedTheme)
        {
            // Re-resolve the native popup templates' corner resources in the same frame.
            Root.RequestedTheme = Root.ActualTheme == ElementTheme.Light ? ElementTheme.Dark : ElementTheme.Light;
        }
        Root.RequestedTheme = requestedTheme;

        ApplyWindowMaterial(_highContrast ? AppearanceMaterial.Solid : _appearance.EffectiveMaterial);
        bool translucent = _backdropController is not null;

        SetBrush(Root.Resources, "SurfaceBrush", _palette.Surface);
        SetBrush(Root.Resources, "SurfaceHoverBrush", _highContrast ? _palette.AccentSoft :
            LauncherPalette.Mix(_palette.Surface, _palette.Accent, _palette.IsDark ? 0.10 : 0.05));
        SetBrush(Root.Resources, "SurfacePressedBrush", _highContrast ? _palette.AccentSoft :
            LauncherPalette.Mix(_palette.Surface, _palette.Accent, _palette.IsDark ? 0.18 : 0.10));
        SetBrush(Root.Resources, "SurfaceHoverBorderBrush", _highContrast ? _palette.Accent :
            LauncherPalette.Mix(_palette.Line, _palette.AccentStrong, _palette.IsDark ? 0.35 : 0.28));
        SetBrush(Root.Resources, "RailButtonHoverBrush", _palette.AccentSoft);
        SetBrush(Root.Resources, "RailButtonPressedBrush", _highContrast ? _palette.AccentSoft :
            LauncherPalette.Mix(_palette.AccentSoft, _palette.Accent, _palette.IsDark ? 0.22 : 0.16));
        SetBrush(Root.Resources, "RailButtonHoverForegroundBrush", _palette.OnAccentSoft);
        SetBrush(Root.Resources, "LineBrush", _palette.Line);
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
        // Subtle vertical luminance gradient that keeps >=4.5:1 contrast for both white and dark ink labels.
        LaunchButton.Background = _highContrast
            ? new SolidColorBrush(_palette.Accent)
            : lightTextOnAccent
                ? VerticalGradient(_palette.Accent, LauncherPalette.Mix(_palette.Accent, Colors.Black, 0.16))
                : VerticalGradient(LauncherPalette.Mix(_palette.Accent, Colors.White, 0.14), _palette.Accent);
        Root.Background = new SolidColorBrush(translucent ? Colors.Transparent : _palette.Background);
        // 主按钮也浮一层：玻璃档下鼠标移上去会轻微抬升，和设置页卡片同一套手感。
        LauncherGlass.EnableHoverLift(LaunchButton, 1.02f);
        ApplyTitleBarSurface();
        ApplyInteractiveGlass();
        SetCaptionColors();
        ApplyStageAppearance();
        if (_appearance.ScaleMode == AppearanceScaleMode.Adaptive)
            _appearance = _appearance with { UiScale = _appearance.EffectiveScalePercent(ContentViewport.ActualWidth, ContentViewport.ActualHeight) };
        ResizeScaledContent(ContentViewport.ActualWidth, ContentViewport.ActualHeight);
        PreferencesPane.ApplyAppearance(_appearance, _palette, _text, _highContrast, _account is not null, accountStyle);
        ApplyMotionEffects();
        ApplyConsolePalette();
        ApplyParamsFlyoutPalette();
        ApplySettingsRail();
        // 主界面自己的下拉菜单（仓库选择等）也换成玻璃底，导航栏那块不动。
        LauncherGlass.StyleDropDowns(Root, LauncherPalette.Mix(_palette.Title, _palette.Background, _palette.IsDark ? 0.30 : 0.20));
        _mainFocusFrost.UpdateTheme(_palette, _highContrast, _reduceMotion);
        ApplyDashboardCardsPalette(_palette, _highContrast);
        ApplyRepositoryPickerPalette(_palette, _highContrast);
        RefreshNicknameRankBadges();
    }

    private static void SetBrush(ResourceDictionary resources, string key, Color color)
    {
        if (resources[key] is SolidColorBrush brush && brush.Color != color)
            brush.Color = color;
    }

    /// <summary>
    /// 可交互控件的玻璃。约定：正文（卡片、面板里的文字块）永远是实底白/黑，
    /// 只有能点、能选、能展开的东西才用液态玻璃 —— 头像胶囊、仓库选择器这类
    /// 按钮本就是"浮在内容上的功能层"，和 Apple HIG 里把材质留给控件而不是内容的思路一致。
    /// </summary>
    private void ApplyInteractiveGlass()
    {
        bool glass = LauncherGlass.Active;
        ApplyPillGlass(glass);
    }

    private void ApplyPillGlass(bool glass)
    {
        if (!glass)
        {
            if (Root.Resources["SurfaceBrush"] is Brush surface)
                GreetingAvatarButton.Background = surface;
            return;
        }

        _pillGlass ??= new AcrylicBrush();
        _pillGlass.TintColor = _palette.Surface;
        _pillGlass.FallbackColor = LauncherPalette.WithAlpha(_palette.Surface, 236);
        LauncherGlass.Tune(_pillGlass, LauncherGlass.Variant.Regular);
        GreetingAvatarButton.Background = _pillGlass;
        GreetingAvatarButton.BorderBrush = LauncherGlass.EdgeStroke(_palette.IsDark);
    }

    private AcrylicBrush? _pillGlass;

    /// <summary>
    /// 标题栏底色。液态玻璃档换成一层亚克力 —— 玻璃属于功能层，标题栏正是 HIG 点名的位置
    /// （toolbar / navigation bar），底下窗口材质透上来才是「悬浮玻璃条」；其余档保持原来的
    /// 实色或半透明实色。下沿同时也从调色板实线换成高光渐变：实线压在亚克力上像贴了张纸条。
    /// </summary>
    private void ApplyTitleBarSurface()
    {
        ApplyMenuGlass();
        bool translucent = _backdropController is not null;
        if (!LauncherGlass.Enabled)
        {
            TitleBar.Background = new SolidColorBrush(translucent
                ? LauncherPalette.WithAlpha(_palette.Title, _palette.IsDark ? (byte)112 : (byte)138)
                : _palette.Title);
            TitleBarContainer.BorderBrush = (Brush)Root.Resources["LineBrush"];
            return;
        }

        _titleBarGlass ??= new AcrylicBrush();
        _titleBarGlass.TintColor = _palette.Title;
        _titleBarGlass.FallbackColor = LauncherPalette.WithAlpha(_palette.Title, 236);
        LauncherGlass.Tune(_titleBarGlass, LauncherGlass.Variant.Regular);
        TitleBar.Background = _titleBarGlass;
        TitleBarContainer.BorderBrush = LauncherGlass.EdgeStroke(_palette.IsDark);
        // 标题栏浮在内容上面：投影让它从窗口背景里"抬"起来。
        LauncherGlass.Elevate(TitleBarContainer, 16f, Root);
    }

    /// <summary>
    /// 菜单玻璃的调色：MenuGlassBrush 是 XAML 里给 MenuFlyout 用的那一支亚克力。
    /// 玻璃档按常规配方算（66% 压暗 + 模糊），非玻璃档把不透明度拉满，
    /// 观感和原来的实色菜单一致，不必再换一套样式。
    /// </summary>
    private void ApplyMenuGlass()
    {
        if (Root.Resources["MenuGlassBrush"] is not AcrylicBrush menu)
            return;

        menu.TintColor = _palette.Surface;
        menu.FallbackColor = LauncherPalette.WithAlpha(_palette.Surface, 248);
        if (LauncherGlass.Active)
            LauncherGlass.Tune(menu, LauncherGlass.Variant.Regular);
        else
        {
            menu.TintOpacity = 1;
            menu.TintLuminosityOpacity = 1;
        }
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
            new SolidColorBrush(_palette.Background), _palette.IsDark, _highContrast);
        ParamsFlyout.SetReduceMotion(_reduceMotion);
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
        bool showArtwork = !speedEffects && !_highContrast && !showImage && !hasColor &&
            _appearance.EffectiveMaterial == AppearanceMaterial.Solid;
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
