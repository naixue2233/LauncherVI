using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using LauncherVI.Engine;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.UI.ViewManagement;
using VirtualKey = Windows.System.VirtualKey;

namespace LauncherVI;

public sealed partial class MainWindow : Window
{
    private readonly List<Control> _spatialControls = new();

    /// <summary>
    /// 方向键导航用的控件中心缓存。`TransformToVisual` 是布局相关操作，
    /// 每次按键对「源 + 每个候选项」各算一遍的话，快速连按就是几百次变换 → 界面卡。
    /// 布局变了就整体作废（下面 LayoutUpdated / SizeChanged 里置 false）。
    /// </summary>
    private readonly Dictionary<Control, Point> _spatialCenters = new();
    private bool _spatialCentersValid;
    private readonly LauncherFocusFrost _mainFocusFrost = new();
    // 语言 = 设置里的覆盖（空串跟随系统）交给 LauncherText 解析；它按系统区域收敛到四张词表之一。
    private readonly LauncherText _text = new(CultureInfo.CurrentUICulture, LauncherRuntime.Settings.Ui.Language);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherQueueTimer _greetingTimer;
    // 令牌到期前静默续期：五分钟看一次剩余时间，剩下不到一小时就在后台换新的。
    private readonly DispatcherQueueTimer _accountTimer;
    private LauncherConfiguration _configuration = LauncherConfiguration.BuiltIn();
    private LauncherAccount? _account;
    private ImageSource? _accountAvatar;
    private CancellationTokenSource? _signIn;
    private string? _accountStatus;
    private readonly bool _reduceMotion = !new UISettings().AnimationsEnabled;
    private bool _compactLayout;
    private bool _closed;
    private bool _themePlaybackHidesCaption;
    private bool _customTitleBarRegistered;

    public MainWindow()
    {
        InitializeComponent();
        Title = $"Launcher VI · v{LauncherBuildInfo.DisplayVersion}";
        VersionBadgeText.Text = "v" + LauncherBuildInfo.DisplayVersion;
        ConfigureNativeTitleBar();
        ConfigureSpatialNavigation();
        InitializeLabels();
        RepositoryPicker.AttachPanel(RepositoryPickerPanel);
        RepositoryPicker.OpenRequested += (_, _) => RepositoryPickerPanel.Show(SelectedRepository);
        // 面板里的进入/返回走主题音效，和键盘导航保持一致。
        RepositoryPickerPanel.SoundRequested += (_, id) => PlayThemeSound(id);
        // 日志页与画面参数浮层的 Esc / 返回 / 关闭 / 点背板：同一个入口，同一声音。
        ConsolePane.SoundRequested += (_, id) => PlayThemeSound(id);
        ParamsFlyout.SoundRequested += (_, id) => PlayThemeSound(id);
        // 目录刷新后记住的版本可能已经不存在，面板会清掉它；这里跟着把按钮与副标题重算一遍。
        RepositoryPickerPanel.SelectionAdjusted += (_, _) => RefreshSelectionAfterCatalog();
        RepositoryPickerPanel.CustomRepositoryRequested += async (_, _) => await ConfigureCustomRepositoryAsync();
        RepositoryPicker.SelectionChanged += RepositoryPicker_SelectionChanged;
        // 面板与按钮的过渡都尊重系统“减少动画”设置。
        RepositoryPicker.ReduceMotion = _reduceMotion;
        RepositoryPickerPanel.ReduceMotion = _reduceMotion;
        InitializeAvatarMenu();
        ShowGreetingPresence(null, loading: true);
        InitializeAppearance();
        InitializeThemeSystem();
        ApplyConfiguration(_configuration, deferPanelLoad: true);
        // 官网背景图在 Root_Loaded 之后再应用：窗口构造期间解码并赋值位图会和首次
        // 布局竞争，正是启动时 stowed exception（0xC000027B）的来源之一。
        UpdateAccountDisplay();
        InitializeTelemetryUi();
        PreferencesPane.AccountActionRequested += AccountActionRequested;
        PreferencesPane.AccountPreferencesLoadRequested += AccountPreferencesLoadRequested;
        PreferencesPane.AccountPreferencesSignOutRequested += (_, _) => AccountPreferencesSignedOut();
        PreferencesPane.AccountPreferencesSaveRequested += AccountPreferencesSaveRequested;
        PreferencesPane.AuthorizationPageRequested += AuthorizationPageRequested;
        PreferencesPane.UpdateCheckRequested += UpdateCheckRequested;
        PreferencesPane.UpdateInstallRequested += UpdateInstallRequested;
        // 设置 → 通用 → 语言：文案是各处现取 LauncherText 得来的，这里统一负责换词表与重刷。
        PreferencesPane.LanguageChangeRequested += LanguageChangeRequested;
        // 设置页「仓库」卸载 / 切换版本之后：先把首页面板的选择对齐到设置里真正的状态，
        // 再走同一套重算（RefreshRepositoryList → UpdateLaunchAvailability），
        // 卸载掉的仓库于是回到「一键部署」，切换过的版本不会再显示「切换版本」。
        PreferencesPane.RepositoryStateChanged += (_, _) =>
        {
            var settings = LauncherRuntime.Settings;
            RepositoryPickerPanel.AdoptSelection(settings.Ui.SelectedRepo, settings.Ui.SelectedVersion);
            RefreshRepositoryList();
        };
        // 「仓库」页空状态里的「前往选择仓库」：收起设置面板再打开首页仓库面板
        // （面板在设置页下面，不先关掉这一层就会被挡住）。
        PreferencesPane.RepositoryPickerRequested += async (_, _) =>
        {
            if (PreferencesPane.IsOpen)
                await PreferencesPane.DismissAsync();
            if (!_closed && !_launchLoadingScreenOpen)
                OpenRepositoryPicker();
        };
        Root.PreviewKeyDown += SettingsPane_GlobalPreviewKeyDown;
        Root.PreviewKeyDown += RepositoryPanel_GlobalPreviewKeyDown;
        InitializeDevMode();
        PreferencesPane.DeveloperActionRequested += OnDeveloperActionRequested;
        PreferencesPane.Opened += (_, _) => ApplySettingsRail(reconcileDismissFocus: false);
        // 每次打开设置面板都重读一份账号弹幕偏好：弹幕插件里的 🎨 面板可能刚改过颜色 / 标签，
        // 两边改的是同一份数据，这里不能拿上次那份糊弄玩家。
        PreferencesPane.Opened += (_, _) => RefreshAccountPreferences(force: true);
        PreferencesPane.Dismissed += (_, _) =>
        {
            // 关闭整个设置面板时分类切换回调不会再跑，连接页的延迟探测必须在这里收尾，
            // 否则它会继续跑并向已经隐藏的控件写状态。
            PreferencesPane.CancelPendingConnectionProbe();
            SetMainInteractive(true);
            ApplySettingsRail();
            RefreshRepositoryList();
        };
        // 运行日志二级界面关闭后恢复主界面交互与左侧快捷栏，与设置面板同一套语义。
        ConsolePane.Dismissed += (_, _) =>
        {
            SetMainInteractive(true);
            ApplySettingsRail(reconcileDismissFocus: false);
        };
        // 画面参数浮层关闭后恢复主界面交互与左侧快捷栏。
        ParamsFlyout.Dismissed += (_, _) =>
        {
            SetMainInteractive(true);
            ApplySettingsRail(reconcileDismissFocus: false);
        };
        RepositoryPickerPanel.Dismissed += (_, _) => ApplySettingsRail(reconcileDismissFocus: false);
        ParamsFlyout.ParamsChanged += (_, _) => UpdateLaunchHint();
        _greetingTimer = DispatcherQueue.CreateTimer();
        _greetingTimer.Interval = TimeSpan.FromSeconds(30);
        _greetingTimer.Tick += (_, _) =>
        {
            UpdateGreeting();
            _ = RefreshGreetingPresenceAsync();
            // 同一拍顺便把账号弹幕偏好拉齐（默认 ≥120 秒才真发请求，设置页开着时是 10 秒）：
            // 插件里改了颜色 / 标签，启动器这边的账号色块与昵称徽章不用等到下次登录才跟上。
            RefreshAccountPreferences(force: false);
        };
        _accountTimer = DispatcherQueue.CreateTimer();
        _accountTimer.Interval = TimeSpan.FromMinutes(5);
        _accountTimer.Tick += (_, _) => AccountRenewalTick();
        _accountTimer.Start();
        Closed += (_, _) =>
        {
            _closed = true;
            // 先掐掉生命周期令牌：之后任何依赖它的等待都会走取消分支，
            // 而不是在 _lifetime 已经 Dispose 之后还继续等下去。
            _lifetime.Cancel();
            // 关窗口时把端口进程树一起带走：Darner 会自己再拉起 preload 子进程，
            // 不收拾就会在任务管理器里越堆越多。
            CancelPendingLaunch();
            PreferencesPane.CancelPendingConnectionProbe();
            // 关窗口不再是退出登录：会话已加密落盘，下次启动续用（显式退出才 revoke）。
            if (Root.XamlRoot is { } root)
                root.Changed -= ContentRoot_Changed;
            SaveCurrentWindowBounds();
            DisposeHomeCanvas();
            DisposeAppearance();
            _themePreviewCancellation?.Cancel();
            _themePreviewCancellation = null;
            _themeSoundPlayer.Dispose();
            ThemePlayback.DisposePlayback();
            DisposeUpdateSupport();
            DisposePortUpdates();
            DisposeIconPrefetch();
            _infoWindowClient.Dispose();
            _greetingTimer.Stop();
            _accountTimer.Stop();
            _lifetime.Dispose();
        };
        ApplyWindowRatio();
        Root.Loaded += Root_Loaded;
        StartActivationListener();
        Root.SizeChanged += (_, args) => VersionBadge.Visibility = args.NewSize.Width >= 380 ? Visibility.Visible : Visibility.Collapsed;
        ContentViewport.SizeChanged += (_, args) => ResizeScaledContent(args.NewSize.Width, args.NewSize.Height);
        ControlPanel.Loaded += (_, _) => UpdateFocusTargets();
        ControlPanel.SizeChanged += (_, _) => UpdateFocusTargets();
    }

    /// <summary>
    /// 用户换了界面语言：先落盘，再把"设过文案的地方"沿现有路径重走一遍。
    ///
    /// 文案不是绑在属性上刷新的，而是各处调 <see cref="LauncherText.Get"/> 现取，
    /// 所以换语言只做两件事：换掉这一份 LauncherText 的语言（窗口里每个面板都持有它，
    /// 下一次取文案就是新语言），再让外壳与设置面板把当初写过的文案重设一次——
    /// 外壳走 InitializeLabels + ApplyConfiguration，设置面板与调色板走 ApplyAppearance
    /// （现有的重建路径），都不另起一套。
    /// </summary>
    private void LanguageChangeRequested(string language)
    {
        var settings = LauncherRuntime.Settings;
        settings.Ui.Language = LauncherText.NormalizeLanguage(language);
        LauncherRuntime.Save();
        if (!_text.SetLanguage(settings.Ui.Language))
            return;

        // 标题栏的加载动画自带一份语言标记，不走 LauncherText.Get。
        ThemePlayback.CaptionLanguage = _text.Language;
        InitializeLabels();
        ApplyConfiguration(_configuration);
        // 设置面板（含本次点开的那一页）、左侧快捷栏与各子页的文案都在这里面重设。
        ApplyAppearance();
        // 端口更新卡片的行是代码建出来的，不在 ApplyAppearance 的覆盖范围里。
        RefreshPortUpdatePanel();
        // 首页信息卡片的标题与内容是按上一次拉取时的语言算好的（内容还来自网站按语言出的数据），
        // 换语言后重取一份；卡片全关时不必拉，省一次请求。
        if (_dashboardCardOptions.AnyEnabled)
            UpdateDashboardCards(_dashboardCardOptions);
        _pluginHost?.Events.RaiseLanguageChanged(_text.Language);
        _widgetsSurface?.SetLanguage(_text.Language);
    }

    private void ConfigureNativeTitleBar()
    {
        ThemePlayback.CaptionLanguage = _text.Language;
        ThemePlayback.PlaybackPresentationChanged += SetThemePlaybackPresentation;
        TitleBar.Loaded += (_, _) => UpdateCaptionInset();
        TitleBar.SizeChanged += (_, _) => UpdateCaptionInset();
    }

    private void SetThemePlaybackPresentation(bool hideCaption)
    {
        if (_closed || _themePlaybackHidesCaption == hideCaption)
            return;

        _themePlaybackHidesCaption = hideCaption;
        ApplySettingsRail();
        if (hideCaption)
        {
            if (_launchLoadingScreenOpen)
                SetMainInteractive(false);
            OnMaximizeAllowedChanged(IsMaximizeAllowed);
            return;
        }

        // Restore after the playback layer finishes tearing down its XAML tree.
        _ = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (!_closed && !_themePlaybackHidesCaption)
                OnMaximizeAllowedChanged(IsMaximizeAllowed);
        });
    }

    /// <summary>
    /// 标题栏形态只跟「这套 Windows 支不支持自绘标题栏」有关，<b>和显示器比例无关</b>。
    /// <para>
    /// 这里曾经按显示器比例分叉：比例不兼容（例如标称 21:9、实际是 43:18 的 3440×1440）
    /// 就 SetBorderAndTitleBar(true, false) 拿掉系统标题栏、自己画最小化/关闭，拖动则交给
    /// 顶层 HWND 拦 WM_NCHITTEST 返回 HTCAPTION。那条路在 WinUI 3 里永远走不通：XAML 内容
    /// 住在 Microsoft.UI.Content.DesktopChildSiteBridge 子窗口里，真实鼠标命中落在子窗口上，
    /// 顶层窗口的 WM_NCHITTEST 根本不会被问到 —— 于是窗口既拖不动也最大不了。
    /// 现在显示器比例只决定「能不能最大化」（IsMaximizable，见 RefreshMaximizeEligibility），
    /// 标题栏一律交给框架，任何比例、任何显示器都能拖。
    /// </para>
    /// </summary>
    partial void OnMaximizeAllowedChanged(bool allowed)
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter)
            return;

        if (_themePlaybackHidesCaption)
        {
            TitleBarContainer.Visibility = Visibility.Collapsed;
            if (_customTitleBarRegistered)
            {
                SetTitleBar(null);
                _customTitleBarRegistered = false;
            }

            // Keep the current presenter and resize border; only remove its caption.
            if (presenter.HasTitleBar || !presenter.HasBorder)
                presenter.SetBorderAndTitleBar(true, false);
            return;
        }

        if (!AppWindowTitleBar.IsCustomizationSupported())
        {
            TitleBarContainer.Visibility = Visibility.Collapsed;
            return;
        }

        // 自绘标题栏生效期间 Presenter 报 HasTitleBar=false，所以只在还没接管时补一次边框与
        // 标题栏；否则每次状态刷新都会把刚接管的标题栏又还回系统。
        if (!_customTitleBarRegistered && (!presenter.HasTitleBar || !presenter.HasBorder))
            presenter.SetBorderAndTitleBar(true, true);

        TitleBarContainer.Visibility = Visibility.Visible;
        if (!ExtendsContentIntoTitleBar)
            ExtendsContentIntoTitleBar = true;
        if (!_customTitleBarRegistered)
        {
            SetTitleBar(TitleBar);
            _customTitleBarRegistered = true;
        }

        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        SetCaptionColors();
        UpdateCaptionInset();
    }

    private void UpdateCaptionInset()
    {
        if (TitleBar.XamlRoot is not { } root || root.RasterizationScale <= 0)
            return;

        double scale = root.RasterizationScale;
        CaptionInset.Width = new GridLength(ExtendsContentIntoTitleBar ? AppWindow.TitleBar.RightInset / scale : 0);
    }

    private void ResizeScaledContent(double width, double height)
    {
        if (width <= 0 || height <= 0)
            return;

        // The native viewport is fixed by the window. Change the layout space
        // before WinUI scales it, so scrolling and directional focus still fit.
        // WinUI already follows the monitor DPI. An explicit percentage replaces
        // that factor rather than multiplying it (125% on a 150% monitor is 125%).
        double scale = _appearance.UiScale is int percent ? percent / 100d : 1d;
        // Enable crisp pixel snapping at 100% while preserving smooth Viewbox scaling at non-100% ratios.
        ScaledContent.UseLayoutRounding = Math.Abs(scale - 1d) < 0.001;
        ScaledContent.Width = width / scale;
        ScaledContent.Height = height / scale;
        UpdateLayoutWidth(ScaledContent.Width);
    }

    private void UpdateLayoutWidth(double width)
    {
        const double compactBreakpoint = 600;
        bool compact = width < compactBreakpoint;
        double leftGutter = compact ? 18 : 31;
        double uiScale = _appearance.UiScale is int scalePercent && scalePercent > 0 ? scalePercent / 100d : 1d;
        double railGutter = _appearance.EnableSettingsRail ? 80 / uiScale : 0;
        BottomDock.Margin = compact
            ? new Thickness(leftGutter + railGutter, 0, 14, 14)
            : new Thickness(leftGutter + railGutter, 0, 22, 22);
        // The archive cards sit above the greeting on the left, so they share its gutter.
        DashboardCardsHost.Margin = compact
            ? new Thickness(leftGutter + railGutter, 14, 0, 0)
            : new Thickness(leftGutter + railGutter, 22, 0, 0);
        DashboardCardsHost.Width = compact ? 264 : 300;
        // 插件画布也要让出左侧快捷栏，否则默认卡片会直接叠在快捷栏下面。
        PluginSurfaceHost.Margin = new Thickness(railGutter, 0, 0, 0);
        if (_compactLayout == compact)
            return;

        _compactLayout = compact;
        BottomDock.ColumnSpacing = compact ? 0 : 14;
        Grid.SetRow(ControlPanel, compact ? 0 : 1);
        Grid.SetColumn(ControlPanel, compact ? 0 : 1);
        Grid.SetColumnSpan(ControlPanel, compact ? 2 : 1);
        Grid.SetColumnSpan(GreetingPanel, compact ? 2 : 1);
        ControlPanel.Width = compact ? double.NaN : ControlPanel.MaxWidth;
        ControlPanel.HorizontalAlignment = compact ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
    }

    private void Root_Loaded(object sender, RoutedEventArgs args)
    {
        Root.Loaded -= Root_Loaded;
        if (Root.XamlRoot is { } xamlRoot)
            xamlRoot.Changed += ContentRoot_Changed;
        ResizeScaledContent(ContentViewport.ActualWidth, ContentViewport.ActualHeight);
        LaunchButton.Focus(FocusState.Programmatic);
        _greetingTimer.Start();

        if (!_reduceMotion)
        {
            AnimateEntrance(TitleBarContent, TimeSpan.Zero, fadeFrom: 1);
            // Keep the two full-content groups opaque; only translate them on entry.
            AnimateEntrance(GreetingPanel, TimeSpan.Zero, fadeFrom: 1);
            AnimateEntrance(ControlPanel, TimeSpan.FromMilliseconds(20), fadeFrom: 1);
        }
        UpdateFocusTargets();
        UpdateCaptionInset();
        WireRenderSuspension();

        // 非首屏所需的网络/更新检查与图标预热放到首帧绘制之后，避免抢占启动首屏渲染。
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_closed)
                return;
            RefreshRepositoryList();
            InitializeUpdateSupport();
            InitializePortUpdates();
            InitializeHomeCanvas();
            StartIconPrefetch();
            _ = StartupStepAsync("greeting", RefreshGreetingPresenceAsync());
            _ = StartupStepAsync("account-session", RestoreAccountAsync());
            _ = StartupStepAsync("configuration", RefreshConfigurationAsync(_lifetime.Token));
            _ = StartupStepAsync("health", ReportUpdateHealthIfRequestedAsync());
            _ = StartupStepAsync("telemetry-install", LauncherTelemetryClient.ReportInstallAsync(LauncherBuildInfo.DisplayVersion, _lifetime.Token));
            _ = StartupStepAsync("telemetry-consent", InitializeTelemetryConsentAsync());
            _ = StartupStepAsync("dashboard-cards", RefreshDashboardCardsAsync());
            _ = StartupStepAsync("theme-intro", PlayStartupThemeIntroAsync());
            RunUiProbe();
        });
    }

    /// <summary>
    /// Awaits a startup task and logs a failure. Startup work is fire-and-forget, so
    /// without this an exception inside one of these tasks disappears silently.
    /// </summary>
    private static async Task StartupStepAsync(string name, Task work)
    {
        try
        {
            await work.ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Window closed or superseded while the step was running.
        }
        catch (Exception error)
        {
            Engine.LauncherLog.Write("startup", $"{name} 失败：{error.GetType().Name}: {error.Message}");
        }
    }

    /// <summary>
    /// Automation hook for UI verification: LAUNCHER_VI_PROBE=repository opens the
    /// repository sheet once loaded so a screenshot can capture it headlessly;
    /// <c>crash</c> opens the game crash dialog with the screenshot decoy armed,
    /// <c>crashraw</c> opens the same dialog without it (the control group for
    /// proving the capture exclusion actually changed what a screenshot contains).
    /// </summary>
    private void RunUiProbe()
    {
        string probe = Environment.GetEnvironmentVariable("LAUNCHER_VI_PROBE") ?? string.Empty;
        if (probe.Length == 0)
            return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_closed)
                return;
            if (string.Equals(probe, "repository", StringComparison.OrdinalIgnoreCase))
                RepositoryPickerPanel.Show(SelectedRepository);
            else if (string.Equals(probe, "console", StringComparison.OrdinalIgnoreCase))
                OpenConsolePane();
            else if (string.Equals(probe, "crash", StringComparison.OrdinalIgnoreCase))
                _ = RunCrashDialogProbeAsync(decoys: true);
            else if (string.Equals(probe, "crashraw", StringComparison.OrdinalIgnoreCase))
                _ = RunCrashDialogProbeAsync(decoys: false);
        });
    }

    /// <summary>UI 探针专用：等首页画完再弹崩溃弹窗，否则截图会和入场动画抢时间。</summary>
    private async Task RunCrashDialogProbeAsync(bool decoys)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), _lifetime.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (_closed)
            return;
        LauncherLog.Write("ui", $"UI 探针：打开崩溃弹窗（截图诱饵={(decoys ? "开" : "关")}）");
        await ShowGameCrashDialogAsync("UI 探针模拟的崩溃原因", unchecked((int)0xC0000005),
            "UI 探针模拟的错误报告正文", decoys).ConfigureAwait(true);
        LauncherLog.Write("ui", "UI 探针：崩溃弹窗已关闭");
    }

    private void ContentRoot_Changed(XamlRoot root, XamlRootChangedEventArgs args)
    {
        if (_closed)
            return;

        ResizeScaledContent(ContentViewport.ActualWidth, ContentViewport.ActualHeight);
        UpdateCaptionInset();
    }

    private static void AnimateEntrance(FrameworkElement element, TimeSpan delay, double fadeFrom = 0)
    {
        var translation = new TranslateTransform { Y = 6 };
        element.RenderTransform = translation;
        var storyboard = new Storyboard();
        if (fadeFrom < 1)
        {
            var opacity = new DoubleAnimation { From = fadeFrom, To = 1, BeginTime = delay, Duration = TimeSpan.FromMilliseconds(160), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            Storyboard.SetTarget(opacity, element);
            Storyboard.SetTargetProperty(opacity, "Opacity");
            storyboard.Children.Add(opacity);
        }
        var movement = new DoubleAnimation { From = 6, To = 0, BeginTime = delay, Duration = TimeSpan.FromMilliseconds(240), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        Storyboard.SetTarget(movement, translation);
        Storyboard.SetTargetProperty(movement, "Y");
        storyboard.Children.Add(movement);
        storyboard.Begin();
    }

    private void SettingsPane_GlobalPreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || !PreferencesPane.IsOpen || args.Key != VirtualKey.Escape || Root.XamlRoot is not { } root)
            return;

        if (PreferencesPane.HasOpenTransientPopup)
            return;

        var focused = FocusManager.GetFocusedElement(root);
        if (PreferencesPane.IsFocusWithinPane(focused))
            return;

        args.Handled = true;
        PreferencesPane.HandleEscapeFromOutside();
    }

    /// <summary>
    /// 仓库面板是覆盖层：正常情况下键盘焦点在面板里，Esc 由面板自己处理。
    /// 一旦焦点被空间导航漏到外壳上（例如列表到边界后按 ↑），这里兜住 Esc / Back，
    /// 免得面板开着却关不掉。
    /// </summary>
    private void RepositoryPanel_GlobalPreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || !RepositoryPicker.IsOpen || Root.XamlRoot is not { } root)
            return;
        if (args.Key is not (VirtualKey.Escape or VirtualKey.Back))
            return;
        if (RepositoryPickerPanel.IsFocusWithin(FocusManager.GetFocusedElement(root)))
            return;

        args.Handled = true;
        // 焦点漏到外壳时也是用户在按 Esc 关面板，所以走面板自己的返回入口，
        // 免得这条兜底路径关得掉面板却没有声音。
        RepositoryPickerPanel.RequestBack();
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs args)    {
        if (PreferencesPane.IsOpen || _launchLoadingScreenOpen)
            return;
        RepositoryPickerPanel.Dismiss();
        AnimateSettingsGear();
        SetMainInteractive(false);
        PreferencesPane.Open(SettingsButton, _reduceMotion, _text.Get);
    }

    private void AnimateSettingsGear()
    {
        if (_reduceMotion)
            return;

        SettingsGearRotation.Angle = 0;
        var turn = new DoubleAnimation
        {
            To = 90,
            Duration = TimeSpan.FromMilliseconds(360),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(turn, SettingsGearRotation);
        Storyboard.SetTargetProperty(turn, "Angle");
        var storyboard = new Storyboard();
        storyboard.Children.Add(turn);
        storyboard.Begin();
    }

    private void SetMainInteractive(bool enabled)
    {
        enabled &= !_themePlaybackHidesCaption;
        Stage.IsHitTestVisible = enabled;
        foreach (Control control in _spatialControls)
            control.IsTabStop = enabled;
    }

    /// <summary>
    /// 按当前真正打开的面板/动画重算主界面交互，而不是依赖"进入时置灰、退出时恢复"是否配对。
    /// 任何可能被别的流程抢先改变状态的 finally 都应该调这个，而不是直接 SetMainInteractive(true)。
    /// </summary>
    private void RefreshMainInteractive() =>
        SetMainInteractive(!_closed && !_launchLoadingScreenOpen && !_inlineLaunchLoading);

    private void ConfigureSpatialNavigation()
    {
        // 登记表必须和「Tab 能停下来的控件」一一对应：漏一个，焦点停在它上面时方向键
        // 就整段失效（SpatialControl_PreviewKeyDown 只认这张表，不在表里就没人接），
        // 用户看到的就是「方向键不按预期走、回车打开的不是仓库列表」。
        // 标题栏的「运行日志 / 更新」两个按钮同样是 Tab 目标，之前漏登记了。
        _spatialControls.AddRange(new Control[]
        {
            GreetingAvatarButton, RepositoryPicker.FocusTargetButton, SettingsButton, LaunchButton, ForceStopButton,
            ParamsButton, ConsoleButton, UpdateChip
        });
        _mainFocusFrost.Attach(GreetingAvatarButton);
        _mainFocusFrost.Attach(RepositoryPicker.FocusTargetButton);
        _mainFocusFrost.Attach(SettingsButton);
        _mainFocusFrost.Attach(LaunchButton, isPrimaryAccent: true);
        _mainFocusFrost.Attach(ForceStopButton);
        _mainFocusFrost.Attach(ParamsButton);
        _mainFocusFrost.Attach(ConsoleButton);
        _mainFocusFrost.Attach(UpdateChip);
        _mainFocusFrost.Attach(SettingsRailButton);
        Root.PreviewKeyDown += SpatialControl_PreviewKeyDown;
        HookRepositoryKeyboardDiagnostics();
        foreach (Control control in _spatialControls)
        {
            control.GotFocus += FocusControl_GotFocus;
            control.LostFocus += FocusControl_LostFocus;
        }

        // 窗口失焦再回来时，XAML 常把焦点清掉：用户看到的是「原来那个选中框没了，
        // 还得重新 Tab 一次」。激活回来时若焦点不在任何可导航控件上，就把上一次的
        // 键盘焦点还给它；已经在别的可导航控件上就不动（别抢用户的选择）。
        Activated += (_, args) =>
        {
            if (args.WindowActivationState == WindowActivationState.Deactivated)
                return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_closed || Root.XamlRoot is not { } xamlRoot)
                    return;
                if (FocusManager.GetFocusedElement(xamlRoot) is Control current && _spatialControls.Contains(current))
                    return;
                if (_lastKeyboardFocus is { IsLoaded: true, Visibility: Visibility.Visible } restore)
                    restore.Focus(FocusState.Keyboard);
            });
        };
    }

    private void UpdateFocusTargets()
    {
        if (!ControlPanel.IsLoaded || !GreetingAvatarButton.IsLoaded)
            return;

        foreach (Control source in _spatialControls)
        {
            if (source.Visibility != Visibility.Visible)
            {
                source.XYFocusLeft = source.XYFocusRight = source.XYFocusUp = source.XYFocusDown = null;
                continue;
            }
            SetDirectionalTarget(source, FocusNavigationDirection.Left);
            SetDirectionalTarget(source, FocusNavigationDirection.Right);
            SetDirectionalTarget(source, FocusNavigationDirection.Up);
            SetDirectionalTarget(source, FocusNavigationDirection.Down);
        }

        // The rail sits outside the scaled shell, so give the gear an explicit way back
        // to the account entry instead of leaving the arrow to a window-wide search.
        SettingsRailButton.XYFocusRight = IsSettingsRailReachable ? GreetingAvatarButton : null;
    }

    /// <summary>
    /// The rail can take focus only while it is on screen: the optional rail stays
    /// collapsed whenever the feature is off, the settings pane is open, or a launch
    /// screen covers the shell.
    /// </summary>
    private bool IsSettingsRailReachable =>
        SettingsRail.Visibility == Visibility.Visible && SettingsRail.IsHitTestVisible;

    private void SetDirectionalTarget(Control source, FocusNavigationDirection direction)
    {
        Control? candidate = FindSpatialNeighbor(source, direction);
        switch (direction)
        {
            case FocusNavigationDirection.Left: source.XYFocusLeft = candidate; break;
            case FocusNavigationDirection.Right: source.XYFocusRight = candidate; break;
            case FocusNavigationDirection.Up: source.XYFocusUp = candidate; break;
            case FocusNavigationDirection.Down: source.XYFocusDown = candidate; break;
        }
    }

    private Control? FindSpatialNeighbor(Control source, FocusNavigationDirection direction)
    {
        // Launch -> account entry -> left rail is the intended keyboard chain, so the
        // avatar stays out of the geometric search and is linked explicitly on both ends.
        if (ReferenceEquals(source, GreetingAvatarButton))
        {
            if (direction == FocusNavigationDirection.Left)
                return IsSettingsRailReachable ? SettingsRailButton : null;
            if (direction == FocusNavigationDirection.Right)
                return _appearance.EnableSettingsRail ? LaunchButton : SettingsButton;
            return null;
        }
        // 快捷栏关闭时，设置按钮占的就是最左那一格 —— 此时从「一键部署」往左应该先落在设置上，
        // 再往左才到账号；直接跳到账号等于把设置那一格跳过去了。
        if (ReferenceEquals(source, LaunchButton) && direction == FocusNavigationDirection.Left)
        {
            if (!_appearance.EnableSettingsRail && SettingsButton.Visibility == Visibility.Visible)
                return SettingsButton;
            return GreetingAvatarButton.Visibility == Visibility.Visible ? GreetingAvatarButton : null;
        }
        if (ReferenceEquals(source, SettingsButton) && direction == FocusNavigationDirection.Left)
            return SettingsButton.Visibility == Visibility.Visible ? GreetingAvatarButton : null;

        // The repository selector sits directly above the primary action. Make that
        // keyboard route explicit so Up works consistently with the wide custom button.
        if (ReferenceEquals(source, LaunchButton) && direction == FocusNavigationDirection.Up)
            return RepositoryPicker.FocusTargetButton;

        // Moving down from the wide repository selector should land on the primary action.
        if (ReferenceEquals(source, RepositoryPicker.FocusTargetButton) && direction == FocusNavigationDirection.Down)
            return LaunchButton;

        Point sourceCenter = GetCenter(source);
        Vector2 forward = direction switch
        {
            FocusNavigationDirection.Left => new Vector2(-1, 0),
            FocusNavigationDirection.Right => new Vector2(1, 0),
            FocusNavigationDirection.Up => new Vector2(0, -1),
            _ => new Vector2(0, 1)
        };

        Control? nearest = null;
        double bestScore = double.MaxValue;
        foreach (Control candidate in _spatialControls)
        {
            if (ReferenceEquals(candidate, source) || ReferenceEquals(candidate, GreetingAvatarButton) || !candidate.IsEnabled || !candidate.IsLoaded || candidate.Visibility != Visibility.Visible)
                continue;

            Point center = GetCenter(candidate);
            double dx = center.X - sourceCenter.X;
            double dy = center.Y - sourceCenter.Y;
            double forwardDistance = dx * forward.X + dy * forward.Y;
            if (forwardDistance <= 2)
                continue;

            double lateralDistance = Math.Abs(dx * forward.Y - dy * forward.X);
            double score = forwardDistance + (1.65 * lateralDistance) + (lateralDistance * lateralDistance / (forwardDistance + 1));
            if (score >= bestScore)
                continue;
            bestScore = score;
            nearest = candidate;
        }
        return nearest;
    }

    private Point GetCenter(FrameworkElement element)
    {
        if (_spatialCentersValid && element is Control cached && _spatialCenters.TryGetValue(cached, out Point known))
            return known;

        GeneralTransform transform = element.TransformToVisual(ControlPanel);
        Point center = transform.TransformPoint(new Point(element.ActualWidth / 2, element.ActualHeight / 2));
        if (element is Control control)
            _spatialCenters[control] = center;
        return center;
    }

    private void SpatialControl_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || PreferencesPane.IsOpen || RepositoryPicker.IsOpen || ParamsFlyout.IsOpen || args.KeyStatus.IsMenuKeyDown)
            return;

        FocusNavigationDirection? direction = args.Key switch
        {
            VirtualKey.Left => FocusNavigationDirection.Left,
            VirtualKey.Right => FocusNavigationDirection.Right,
            VirtualKey.Up => FocusNavigationDirection.Up,
            VirtualKey.Down => FocusNavigationDirection.Down,
            _ => null
        };
        if (direction is null || FocusManager.GetFocusedElement(Root.XamlRoot) is not Control focused
            || !_spatialControls.Contains(focused))
            return;

        // Consume arrows even at the edge so a closed ComboBox cannot change its selection.
        args.Handled = true;
        if (ReferenceEquals(focused, RepositoryPicker.FocusTargetButton) && direction == FocusNavigationDirection.Up &&
            TryFocusOverlayDock())
        {
            PlayThemeSound("select");
            return;
        }
        // 主界面的「选择」音在这里发：方向键的焦点移动就发生在这一句，而本处理器是 Root 隧道阶段
        // 最先跑的一个（注册早于音效判定的订阅），轮到时焦点已经挪完、Handled 也已是 true，
        // 音效判定那条「焦点变了没变」的比对永远是 false。谁移动焦点谁出声，前后才不会一边没声、
        // 一边又叠两声。（481d339 把注册从 Stage 挪到 Root 之后，主界面这段「选择」音就是断在这儿。）
        // 每按一次按键最多重算一轮中心点：缓存一整轮，下一次按键再重新算。
        _spatialCenters.Clear();
        _spatialCentersValid = true;
        Control? neighbor = FindSpatialNeighbor(focused, direction.Value);
        _spatialCentersValid = false;
        bool moved = neighbor is not null && neighbor.Focus(FocusState.Keyboard);
        ThemeKeySoundDiag($"主界面移动 key={args.Key} from={DescribeElement(focused)} " +
                          $"to={DescribeElement(neighbor)} moved={moved}");
        if (moved)
            PlayThemeSound("select");
    }

    /// <summary>最近一次拿到键盘焦点的内容控件：窗口失焦再回来时用它恢复。</summary>
    private Control? _lastKeyboardFocus;

    /// <summary>上一次焦点缩放动画的时间戳：快速连按时用它做节流。</summary>
    private DateTime _lastFocusPop;

    private void FocusControl_GotFocus(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement element)
            return;

        if (element is Control focusedControl)
            _lastKeyboardFocus = focusedControl;

        if (_reduceMotion)
            return;

        // 快速连按方向键时，每跳一格都起一个 Storyboard（缩放 1.025）会把合成队列塞满，
        // 表现就是「多次按下界面会卡」。120ms 内的连续跳格只做位移、不做放大。
        DateTime now = DateTime.UtcNow;
        if ((now - _lastFocusPop).TotalMilliseconds < 120)
            return;
        _lastFocusPop = now;

        AnimateFocus(element, 1.025, TimeSpan.FromMilliseconds(150));
    }

    private void FocusControl_LostFocus(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement element && !_reduceMotion)
            AnimateFocus(element, 1.0, TimeSpan.FromMilliseconds(190));
    }

    private static void AnimateFocus(FrameworkElement element, double targetScale, TimeSpan duration)
    {
        if (element.RenderTransform is not ScaleTransform scale)
            return;

        static SplineDoubleKeyFrame CreateFrame(double value, KeyTime time) => new()
        {
            Value = value,
            KeyTime = time,
            KeySpline = new KeySpline { ControlPoint1 = new Point(0.22, 1), ControlPoint2 = new Point(0.36, 1) }
        };

        var xAnimation = new DoubleAnimationUsingKeyFrames();
        xAnimation.KeyFrames.Add(CreateFrame(targetScale, KeyTime.FromTimeSpan(duration)));
        Storyboard.SetTarget(xAnimation, scale);
        Storyboard.SetTargetProperty(xAnimation, "ScaleX");

        var yAnimation = new DoubleAnimationUsingKeyFrames();
        yAnimation.KeyFrames.Add(CreateFrame(targetScale, KeyTime.FromTimeSpan(duration)));
        Storyboard.SetTarget(yAnimation, scale);
        Storyboard.SetTargetProperty(yAnimation, "ScaleY");

        var storyboard = new Storyboard();
        storyboard.Children.Add(xAnimation);
        storyboard.Children.Add(yAnimation);
        storyboard.Begin();
    }

    /// <summary>Remember the chosen project and build date so the shell reopens on them next launch.</summary>
    private void PersistSelectedRepository()
    {
        string repo = RepositoryPickerPanel.SelectedRepo;
        if (repo.Length == 0)
            return;
        string version = RepositoryPickerPanel.SelectedVersion;
        var ui = LauncherRuntime.Settings.Ui;
        _widgetsSurface?.SetSelectedRepo(repo);
        if (string.Equals(ui.SelectedRepo, repo, StringComparison.Ordinal)
            && string.Equals(ui.SelectedVersion, version, StringComparison.Ordinal))
            return;
        ui.SelectedRepo = repo;
        ui.SelectedVersion = version;
        LauncherRuntime.Save();
        _pluginHost?.Events.RaiseRepositoryChanged(repo, repo);
    }

    private void RepositoryPicker_SelectionChanged(object? sender, EventArgs args) => RefreshSelectionAfterCatalog();

    private async void LaunchButton_Click(object sender, RoutedEventArgs args)
    {
        if (PreferencesPane.IsOpen)
            return;
        PlayThemeSound("selected");
        // 没选游戏目录：这个按钮此刻写着「选择游戏目录」，先选目录，绝不进启动流程。
        if (!LauncherRuntime.HasGameDirectory)
        {
            await ChooseGameDirectoryAsync();
            return;
        }
        await RunLaunchFlowAsync();
    }

    private void ForceStopButton_Click(object sender, RoutedEventArgs args)
    {
        if (PreferencesPane.IsOpen)
            return;
        ForceStopCurrentLaunch();
    }
}
