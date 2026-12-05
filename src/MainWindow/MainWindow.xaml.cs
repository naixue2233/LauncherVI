using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Runtime.InteropServices;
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
    private readonly LauncherFocusFrost _mainFocusFrost = new();
    // 语言 = 设置里的覆盖（空串跟随系统）交给 LauncherText 解析；它按系统区域收敛到四张词表之一。
    private readonly LauncherText _text = new(CultureInfo.CurrentUICulture, LauncherRuntime.Settings.Ui.Language);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly DispatcherQueueTimer _greetingTimer;
    private LauncherConfiguration _configuration = LauncherConfiguration.BuiltIn();
    private LauncherAccount? _account;
    private ImageSource? _accountAvatar;
    private CancellationTokenSource? _signIn;
    private string? _accountStatus;
    private readonly bool _reduceMotion = !new UISettings().AnimationsEnabled;
    private bool _compactLayout;
    private bool _closed;
    private bool _usesFallbackCaption;
    private bool _themePlaybackHidesCaption;
    private bool _customTitleBarRegistered;
    private int _captionDragWidth;
    private int _captionDragHeight;
    private int _captionTopResizeInset;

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
        PreferencesPane.Opened += (_, _) => ApplySettingsRail(reconcileDismissFocus: false);
        PreferencesPane.Dismissed += (_, _) =>
        {
            // 关闭整个设置面板时分类切换回调不会再跑，连接页的延迟探测必须在这里收尾，
            // 否则它会继续跑并向已经隐藏的控件写状态。
            PreferencesPane.CancelPendingConnectionProbe();
            SetMainInteractive(true);
            ApplySettingsRail();
            RefreshRepositoryList();
        };
        // 运行日志二级界面关闭后恢复主界面交互，与设置面板同一套语义。
        ConsolePane.Dismissed += (_, _) => SetMainInteractive(true);
        // 画面参数浮层是轻量覆盖层，关闭后只恢复交互，不需要刷新整页。
        ParamsFlyout.Dismissed += (_, _) => SetMainInteractive(true);
        ParamsFlyout.ParamsChanged += (_, _) => UpdateLaunchHint();
        _greetingTimer = DispatcherQueue.CreateTimer();
        _greetingTimer.Interval = TimeSpan.FromSeconds(30);
        _greetingTimer.Tick += (_, _) =>
        {
            UpdateGreeting();
            _ = RefreshGreetingPresenceAsync();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            // 关窗口时把端口进程树一起带走：Darner 会自己再拉起 preload 子进程，
            // 不收拾就会在任务管理器里越堆越多。
            CancelPendingLaunch();
            PreferencesPane.CancelPendingConnectionProbe();
            // 关窗口不再是退出登录：会话已加密落盘，下次启动续用（显式退出才 revoke）。
            if (Root.XamlRoot is { } root)
                root.Changed -= ContentRoot_Changed;
            DisposeAppearance();
            _themePreviewCancellation?.Cancel();
            _themePreviewCancellation?.Dispose();
            _themeSoundPlayer.Dispose();
            ThemePlayback.DisposePlayback();
            DisposeUpdateSupport();
            DisposePortUpdates();
            DisposeIconPrefetch();
            _infoWindowClient.Dispose();
            _greetingTimer.Stop();
            _lifetime.Cancel();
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
        // 兜底标题栏按钮的名字只在 ConfigureNativeTitleBar 里设过一次；那边挂着事件订阅，
        // 不能为了刷文案再调一遍，这里只补名字与提示。
        AutomationProperties.SetName(FallbackMinimizeButton, _text.Get("captionMinimize"));
        AutomationProperties.SetName(FallbackCloseButton, _text.Get("close"));
        ToolTipService.SetToolTip(FallbackMinimizeButton, _text.Get("captionMinimize"));
        ToolTipService.SetToolTip(FallbackCloseButton, _text.Get("close"));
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
    }

    private void ConfigureNativeTitleBar()
    {
        ThemePlayback.CaptionLanguage = _text.Language;
        ThemePlayback.PlaybackPresentationChanged += SetThemePlaybackPresentation;
        TitleBar.Loaded += (_, _) => UpdateCaptionInset();
        TitleBar.SizeChanged += (_, _) => UpdateCaptionInset();
        TitleBarRight.SizeChanged += (_, _) => UpdateCaptionInset();
        AutomationProperties.SetName(FallbackMinimizeButton, _text.Get("captionMinimize"));
        AutomationProperties.SetName(FallbackCloseButton, _text.Get("close"));
        ToolTipService.SetToolTip(FallbackMinimizeButton, _text.Get("captionMinimize"));
        ToolTipService.SetToolTip(FallbackCloseButton, _text.Get("close"));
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

    partial void OnMaximizeAllowedChanged(bool allowed)
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter)
            return;

        if (_themePlaybackHidesCaption)
        {
            _usesFallbackCaption = false;
            FallbackCaptionButtons.Visibility = Visibility.Collapsed;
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

        // IsMaximizable disables the system control but can leave its slot drawn.
        // Remove the system caption entirely on incompatible monitors.
        _usesFallbackCaption = !allowed;
        if (!allowed)
        {
            if (presenter.HasTitleBar || !presenter.HasBorder)
                presenter.SetBorderAndTitleBar(true, false);
            TitleBarContainer.Visibility = Visibility.Visible;
            FallbackCaptionButtons.Visibility = Visibility.Visible;
        }
        else
        {
            FallbackCaptionButtons.Visibility = Visibility.Collapsed;
            if (!presenter.HasTitleBar || !presenter.HasBorder)
                presenter.SetBorderAndTitleBar(true, true);
            if (AppWindowTitleBar.IsCustomizationSupported())
            {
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
            }
            else
            {
                TitleBarContainer.Visibility = Visibility.Collapsed;
            }
        }
        UpdateCaptionInset();
    }

    private void UpdateCaptionInset()
    {
        if (TitleBar.XamlRoot is not { } root || root.RasterizationScale <= 0)
            return;

        double scale = root.RasterizationScale;
        CaptionInset.Width = new GridLength(ExtendsContentIntoTitleBar ? AppWindow.TitleBar.RightInset / scale : 0);
        // 标题栏右侧现在除了窗口控制按钮还有日志入口，两者都要从可拖拽区域里扣掉，
        // 否则拖动窗口会误触按钮。
        _captionDragWidth = (int)((TitleBar.ActualWidth - TitleBarRight.ActualWidth) * scale);
        _captionDragHeight = (int)(TitleBar.ActualHeight * scale);
        _captionTopResizeInset = (int)Math.Ceiling(5 * scale);
    }

    private void FallbackMinimize_Click(object sender, RoutedEventArgs args)
    {
        if (AppWindow.Presenter is OverlappedPresenter presenter)
            presenter.Minimize();
    }

    private void FallbackClose_Click(object sender, RoutedEventArgs args) => Close();

    private nint HitTestFallbackCaption(uint message, nint coordinates, nint hit)
    {
        const uint nonClientHitTest = 0x0084;
        const int client = 1, topResize = 12, caption = 2;
        if (!_usesFallbackCaption || message != nonClientHitTest || hit != client || _captionDragWidth <= 0)
            return hit;

        var point = new CaptionPoint { X = unchecked((short)(long)coordinates), Y = unchecked((short)((long)coordinates >> 16)) };
        if (!ScreenToClient(_appearanceHwnd, ref point) || point.X < 0 || point.X >= _captionDragWidth || point.Y < 0)
            return hit;

        if (point.Y < _captionTopResizeInset)
            return topResize;
        return point.Y < _captionDragHeight ? caption : hit;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CaptionPoint { public int X, Y; }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(nint hwnd, ref CaptionPoint point);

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
            AnimateEntrance(GreetingPanel, TimeSpan.Zero, fadeFrom: 0.75);
            AnimateEntrance(ControlPanel, TimeSpan.FromMilliseconds(20), fadeFrom: 0.75);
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
    /// repository sheet once loaded so a screenshot can capture it headlessly.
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
        });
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

    private void ConfigureSpatialNavigation()
    {
        _spatialControls.AddRange(new Control[]
        {
            GreetingAvatarButton, RepositoryPicker, SettingsButton, LaunchButton, ForceStopButton, ParamsButton
        });
        _mainFocusFrost.Attach(GreetingAvatarButton);
        _mainFocusFrost.Attach(RepositoryPicker.FocusTargetButton);
        _mainFocusFrost.Attach(SettingsButton);
        _mainFocusFrost.Attach(LaunchButton, isPrimaryAccent: true);
        _mainFocusFrost.Attach(ForceStopButton);
        _mainFocusFrost.Attach(ParamsButton);
        _mainFocusFrost.Attach(SettingsRailButton);
        Stage.PreviewKeyDown += SpatialControl_PreviewKeyDown;
        foreach (Control control in _spatialControls)
        {
            control.GotFocus += FocusControl_GotFocus;
            control.LostFocus += FocusControl_LostFocus;
        }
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

        // Moving down from the wide repository selector should land on the primary action.
        if (ReferenceEquals(source, RepositoryPicker) && direction == FocusNavigationDirection.Down)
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
        GeneralTransform transform = element.TransformToVisual(ControlPanel);
        return transform.TransformPoint(new Point(element.ActualWidth / 2, element.ActualHeight / 2));
    }

    private void SpatialControl_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Handled || PreferencesPane.IsOpen || RepositoryPicker.IsOpen || args.KeyStatus.IsMenuKeyDown)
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
        FindSpatialNeighbor(focused, direction.Value)?.Focus(FocusState.Keyboard);
    }

    private void FocusControl_GotFocus(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement element)
            return;

        if (!_reduceMotion)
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
        if (string.Equals(ui.SelectedRepo, repo, StringComparison.Ordinal)
            && string.Equals(ui.SelectedVersion, version, StringComparison.Ordinal))
            return;
        ui.SelectedRepo = repo;
        ui.SelectedVersion = version;
        LauncherRuntime.Save();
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
