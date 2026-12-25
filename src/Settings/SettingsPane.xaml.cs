using System.Linq;
using System.Numerics;
using LauncherVI.Engine;
using LauncherVI.Updates;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.System;
using Windows.UI;

namespace LauncherVI;

public sealed partial class SettingsPane : UserControl
{
    /// <summary>转交插件宿主给「插件」页与「小组件」页。</summary>
    internal void AttachPluginHost(LauncherPluginHost host)
    {
        _pluginHost = host;
        PluginsControl.AttachHost(host);
        WorkshopControl.AttachPluginHost(host);
        ModsControl.CompanionWorkshop = WorkshopControl;
        ModsControl.PluginHost = host;
        RebuildPluginWidgetsList();
    }

    /// <summary>把「插件」页的状态变化冒泡给主窗口。</summary>
    internal event EventHandler? PluginsChanged
    {
        add
        {
            PluginsControl.PluginsChanged += value;
            WorkshopControl.PluginsChanged += value;
            DanmakuWidgetChanged += value;
        }
        remove
        {
            PluginsControl.PluginsChanged -= value;
            WorkshopControl.PluginsChanged -= value;
            DanmakuWidgetChanged -= value;
        }
    }

    /// <summary>各设置子页的音效请求，由主窗口统一播。</summary>
    internal event EventHandler<string>? PluginsSoundRequested
    {
        add
        {
            PluginsControl.SoundRequested += value;
            WorkshopControl.SoundRequested += value;
            ModsControl.SoundRequested += value;
            LaunchParamsControl.SoundRequested += value;
            NotificationSoundRequested += value;
        }
        remove
        {
            PluginsControl.SoundRequested -= value;
            WorkshopControl.SoundRequested -= value;
            ModsControl.SoundRequested -= value;
            LaunchParamsControl.SoundRequested -= value;
            NotificationSoundRequested -= value;
        }
    }

    private bool _highContrast;
    private bool _canEditAccountPreferences;
    private bool _accountLoadDeferred;
    private bool _accountPreferencesReady;
    private bool _accountPreferenceBusy;
    private bool _accountPreferenceLoadPending;
    // 玩家在这张卡上选过、但还没按「保存」：后台刷新此时不能把控件写回服务器上的旧值。
    private bool _accountPreferenceDirty;
    private readonly LauncherFocusFrost _focusFrost = new();
    private readonly Button[] _categories;
    private readonly Border[] _categoryMarkers;
    private readonly IconElement[] _categoryIcons;
    private readonly TextBlock[] _categoryTexts;
    private readonly FontIcon[] _categoryChevrons;
    private readonly Control[] _appearanceFields;
    private readonly Border[] _appearanceCards;
    private readonly Control[] _generalAppearanceFields;
    private readonly Border[] _generalAppearanceCards;
    private Control? _returnFocus;
    private Func<string, string> _text = static key => key;
    private LauncherText? _launcherText;
    private bool _reduceMotion;
    private bool _isOpen;
    private bool _isClosing;
    private int _pageTransitionGeneration;
    private bool _pageCompositionPrepared;
    private (double Width, double Height, bool NavigationOnly)? _lastResponsiveLayout;
    private (double Width, double Height)? _lastDetailResponsiveLayout;
    private bool _updatingResponsiveLayout;
    private bool _focusDetailAfterTransition;
    private bool _appearanceReady;
    private bool _trayCloseSyncing;
    private int _animationGeneration;
    private TaskCompletionSource<bool>? _pendingDismissal;
    // 最近一次应用静态文案时使用的词表。文案只在首次打开或词表变化（语言切换）时重设，
    // 后续 Open() 跳过这几百次属性赋值。用委托相等比较而不是引用比较：MainWindow 传进来的
    // 是 `_text.Get` 方法组，每次转换都会新建委托实例，但 Equals 比较的是目标对象 + 方法。
    private Func<string, string>? _categoryTextSource;
    // 已经执行过内容填充的打开代次，避免延后队列与动画完成回调重复填充。
    private int _openContentGeneration = -1;
    private int _selectedIndex = -1;
    private int _lastCategoryIndex;
    private readonly bool[] _markerInitialized;
    private Storyboard? _activeStoryboard;
    private Storyboard? _pageStoryboard;
    private Storyboard? _scaleFieldStoryboard;
    private Storyboard? _aboutStoryboard;
    private Storyboard? _accountStoryboard;
    private Storyboard? _emptyStoryboard;
    private Storyboard? _appearanceStoryboard;
    private Storyboard? _selectionStoryboard;
    private bool _scaleFieldShown;
    private string? _nickname;
    private string? _username;
    private string? _uid;
    private ImageSource? _avatar;
    private string? _statusKey;
    private string? _statusTextOverride;
    // 已经排版好的「已登录，有效期至 …」，由主窗口按令牌到期时刻算好传进来。
    private string? _expiresText;
    private bool _pending;
    private bool _authorizationPageReady;
    // 上一次落过的圆角档位：只在真的切换时记一行日志，换主题不该刷屏。
    private bool? _roundedSettingsApplied;
    private LauncherAppearanceSettings _appearance = LauncherAppearanceSettings.Defaults;
    private LauncherAccountPreferencesResponse? _accountPreferences;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _sliderRepeatTimer;

    public ImageSource? AccountAvatarSource => _avatar;
    public string AccountNickname => _nickname ?? string.Empty;
    public string AccountInitials => string.IsNullOrWhiteSpace(_nickname) ? string.Empty : _nickname.Trim()[..1];

    internal void BindPortInUse(Func<bool> inUse)
    {
        RepositoryManageControl.PortInUse = RepositorySettingsControl.PortInUse = inUse;
    }

    internal void BindStorageGuard(Func<bool> busy) => GameDirectoryControl.StorageInUse = busy;

    internal void BindShaderCleanup(Func<Task<string>> cleanup)
    {
        GameDirectoryControl.ClearShadersAsync = PrecompileControl.ClearShadersAsync = cleanup;
    }

    internal void SetShaderCleanupBusy(bool busy)
    {
        GameDirectoryControl.SetCleanupBusy(busy);
        PrecompileControl.SetCleanupBusy(busy);
    }

    public SettingsPane()
    {
        InitializeComponent();
        HomeBlur.Unloaded += (_, _) => ReleaseHomeBlur();
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            if (Visibility == Visibility.Collapsed)
                ReleaseHomeBlur();
        });
        // 「仓库」页的卸载 / 切换版本与「前往选择仓库」都从这里转给外壳：
        // 首页按钮的状态由外壳按真实登记重算，设置页不自己去改按钮。
        GameDirectoryControl.UninstallStorageVersion = RepositoryManageControl.RemoveAnalyzedVersionAsync;
        RepositoryManageControl.RepositoryStateChanged += (_, _) => RepositoryStateChanged?.Invoke(this, EventArgs.Empty);
        RepositoryManageControl.RepositoryPickerRequested += (_, _) => RepositoryPickerRequested?.Invoke(this, EventArgs.Empty);
        // 「仓库」页自己那层两级列表（仓库 ⇄ 版本）也要出声：退回报表 = 返回（back），
        // 进版本列表 = 按下（selected）。复用本页已有的两个事件，不另开一套播放路径。
        RepositoryManageControl.BackRequested += (_, _) => BackNavigationRequested?.Invoke(this, EventArgs.Empty);
        RepositoryManageControl.ForwardRequested += (_, _) => EnterLevelSoundRequested?.Invoke(this, EventArgs.Empty);
        // 「更新」面板只发出意图，真正的检查 / 安装仍由外壳执行；事件名与外壳订阅保持不变。
        UpdateControl.CheckRequested += (_, _) => UpdateCheckRequested?.Invoke(this, EventArgs.Empty);
        UpdateControl.InstallRequested += (_, _) => UpdateInstallRequested?.Invoke(this, EventArgs.Empty);
        UpdateControl.SourcePreferenceChanged += (_, pref) => UpdateSourcePreferenceChanged?.Invoke(this, pref);
        UpdateControl.UpdateModeChanged += (_, mode) => UpdateModeChanged?.Invoke(this, mode);
        InitializeUpdateCenter();
        PluginsControl.PluginsChanged += (_, _) => WorkshopControl.RefreshLocalStateIfLoaded();
        WorkshopControl.PluginsChanged += (_, _) => PluginsControl.Refresh();
        PluginsControl.PluginsChanged += (_, _) => RebuildPluginWidgetsList();
        WorkshopControl.PluginsChanged += (_, _) => RebuildPluginWidgetsList();
        PluginsControl.PluginsChanged += (_, _) => ModsControl.RefreshCompanions();
        WorkshopControl.PluginsChanged += (_, _) => ModsControl.RefreshCompanions();
        WorkshopControl.ThemePackInstalled += (_, _) => ThemePackStoreInstalled?.Invoke(this, EventArgs.Empty);
        WorkshopControl.ThemeSetActiveRequested += ThemeStoreSetActiveRequested;
        WorkshopControl.OpenPluginsRequested += (_, _) => SelectPluginsCategory();
        WorkshopControl.OpenRepositoryPickerRequested += repo => WorkshopRepositoryPickerRequested?.Invoke(repo);
        WorkshopControl.ModsChanged += (_, _) => ModsControl.Refresh();
        WorkshopControl.PresetApplied += (_, _) => LaunchParamsControl.Refresh();
        LaunchParamsControl.SharePresetRequested += async (_, _) =>
        {
            if (!IsOpenAndActive || LaunchParamsControl.Visibility != Visibility.Visible) return;
            OpenWorkshopCategoryFiltered("preset");
            await WorkshopControl.OpenPresetPublishAsync();
        };
        RepositorySettingsControl.ShareSaveRequested += (root, directory) =>
        {
            OpenWorkshopCategoryFiltered("save");
            WorkshopControl.ShareLocalSave(root, directory);
        };
        WorkshopControl.CanShowSummary = () => IsOpen &&
            (WorkshopControl.Visibility == Visibility.Visible || ModsControl.Visibility == Visibility.Visible);
        ModsControl.CanShowSync = () => IsOpen && ModsControl.Visibility == Visibility.Visible;
        ModsControl.StartTransfer = WorkshopControl.StartTransfer;
        WorkshopControl.CatalogChecked += ModsControl.SetCatalog;
        WorkshopControl.ModUpdateProgressChanged += ModsControl.ShowUpdateProgress;
        ModsControl.RefreshUpdatesAsync = WorkshopControl.RefreshUpdatesAsync;
        WorkshopControl.TransferChanged += ModsControl.ShowTransfer;
        WorkshopControl.TransferResult += ModsControl.ShowTransferResult;
        WorkshopControl.TransferChanged += activity => WorkshopTransferChanged?.Invoke(activity);
        ModsControl.CheckSelectedAsync = selected => WorkshopControl.ShowModUpdatesAsync(ModsControl.XamlRoot, selection: selected);
        ModsControl.CheckUpdateAsync = mod => WorkshopControl.ShowModUpdatesAsync(ModsControl.XamlRoot, mod);
        ModsControl.OpenWorkshopRequested += (_, _) => OpenWorkshopCategoryFiltered("mod");
        ModsControl.OpenCompanionAsync = id => FocusWorkshopItemAsync("plugin", id);
        ModsControl.OpenRepositoryPickerRequested += repo => WorkshopRepositoryPickerRequested?.Invoke(repo);
        ModsControl.ModsChanged += (_, _) => WorkshopControl.RefreshLocalStateIfLoaded();
        AiIntegrationControl.AccountLoginRequested += (_, _) => SelectAccountCategory();
        // Order mirrors the visual order in SettingsPane.xaml, grouped as
        // basics / game / look, and matches LauncherAppearanceSettings.SettingsRailPageOrder
        // so the Up/Down and Tab order never disagrees with what the user sees.
        // 「仓库」分类已移除（仓库选择由主页的仓库按钮负责）；「AI 接入」紧贴「关于」上方。
        _categories = [GeneralButton, NotificationsButton, AccountButton, PersonalizationButton, WidgetsButton, ConnectionButton,
            GameDirectoryButton, LaunchParamsButton, SavesButton, RepositoryButton, PrecompileButton, ModsButton, UpdatesButton,
            WorkshopButton, PluginsButton, AiIntegrationButton, AboutButton];
        _categoryMarkers = [GeneralMarker, NotificationsMarker, AccountMarker, PersonalizationMarker, WidgetsMarker, ConnectionMarker,
            GameDirectoryMarker, LaunchParamsMarker, SavesMarker, RepositoryMarker, PrecompileMarker, ModsMarker, UpdatesMarker,
            WorkshopMarker, PluginsMarker, AiIntegrationMarker, AboutMarker];
        _categoryIcons = [GeneralIcon, NotificationsIcon, AccountIcon, PersonalizationIcon, WidgetsIcon, ConnectionIcon,
            GameDirectoryIcon, LaunchParamsIcon, SavesIcon, RepositoryIcon, PrecompileIcon, ModsIcon, UpdatesIcon,
            WorkshopIcon, PluginsIcon, AiIntegrationIcon, AboutIcon];
        _categoryTexts = [GeneralText, NotificationsText, AccountText, PersonalizationText, WidgetsText, ConnectionText,
            GameDirectoryText, LaunchParamsText, SavesText, RepositoryText, PrecompileText, ModsText, UpdatesText,
            WorkshopText, PluginsText, AiIntegrationText, AboutText];
        _categoryChevrons = [GeneralChevron, NotificationsChevron, AccountChevron, PersonalizationChevron, WidgetsChevron, ConnectionChevron,
            GameDirectoryChevron, LaunchParamsChevron, SavesChevron, RepositoryChevron, PrecompileChevron, ModsChevron, UpdatesChevron,
            WorkshopChevron, PluginsChevron, AiIntegrationChevron, AboutChevron];
        _markerInitialized = new bool[_categories.Length];
        foreach (var button in _categories)
            _focusFrost.Attach(button);
        Loaded += (_, _) => PluginNotifications.Changed += RefreshNotifications;
        Unloaded += (_, _) =>
        {
            PluginNotifications.Changed -= RefreshNotifications;
            StopSliderRepeatSound();
            _activeStoryboard?.Stop();
            _activeStoryboard = null;
            _pageStoryboard?.Stop();
            _pageStoryboard = null;
            ReleaseHomeBlur();
            CancelPendingDismissal();
        };
        PluginsControl.FocusButtonCreated += button => _focusFrost.Attach(button);
        PluginsControl.FocusButtonRemoved += button => _focusFrost.Detach(button);
        WorkshopControl.FocusButtonCreated += button => _focusFrost.Attach(button);
        WorkshopControl.FocusButtonRemoved += button => _focusFrost.Detach(button);
        _focusFrost.Attach(LaunchParamsControl.SharePresetButton);
        foreach (var button in WorkshopControl.PresetButtons) _focusFrost.Attach(button);
        foreach (var control in WorkshopControl.SaveButtons) _focusFrost.Attach(control);
        ModsControl.FocusButtonCreated += button => _focusFrost.Attach(button);
        ModsControl.FocusButtonRemoved += button => _focusFrost.Detach(button);
        _focusFrost.Attach(PluginsControl.InstallButtonControl);
        _focusFrost.Attach(PluginsControl.OpenFolderButtonControl);
        _focusFrost.Attach(BackButton);
        _focusFrost.Attach(AccountActionButton);
        _focusFrost.Attach(OpenAuthorizationButton, isPrimaryAccent: true);
        _focusFrost.Attach(AccountPreferencesSaveButton);
        _focusFrost.Attach(StarScoutAdviceButton);
        _focusFrost.Attach(PortCheckNowButton);
        _focusFrost.Attach(PortUpdateAllButton);
        _focusFrost.Attach(AboutLinkWebsiteButton);
        _focusFrost.Attach(AboutLinkGitHubButton);
        _focusFrost.Attach(AboutLinkGtaHubButton);
        _focusFrost.Attach(AboutLinkChangelogButton);
        _focusFrost.Attach(WidgetsResetLayoutButton);
        _focusFrost.Attach(WidgetDanmakuSettingsButton);
        _focusFrost.Attach(ThemePackPreviewIntroButton);
        _focusFrost.Attach(ThemePackPreviewLoadingButton);
        _focusFrost.Attach(ThemePackInstallButton);
        _focusFrost.Attach(ThemePackRemoveButton);
        _focusFrost.Attach(ThemePackOpenWorkshopButton);
        // 个性化页的控件与卡片顺序必须和 SettingsPane.xaml 一致：
        // 主题色 → 外观模式 → 现代布局 → 窗口风格 → 动态效果 → 材质 → UI 音效 → 主题包。
        // Up/Down 与 Tab 都直接读这两个数组，任何一处顺序变化都要同步另一处。
        _appearanceFields = [ThemeColorComboBox, ThemeComboBox, ModernHomeToggle, WindowStyleComboBox, MotionEffectsComboBox, MaterialComboBox, ThemeKeySoundComboBox,
            ActiveThemePackComboBox, ThemeIntroToggle, ThemeColorOverrideToggle, ThemeLoadingToggle, ThemeStatusBarScaleSlider,
            ThemePackPreviewIntroButton, ThemePackPreviewLoadingButton, ThemePackInstallButton, ThemePackRemoveButton,
            ThemePackOpenWorkshopButton];
        _appearanceCards = [ThemeColorCard, ThemeCard, ModernHomeCard, WindowStyleCard, MotionEffectsCard, MaterialCard, ThemeSoundCard, ThemePacksCard];
        // 通用页的控件与卡片顺序与 GeneralSettingsContent 一致：
        // 语言 → 快捷栏 → 托盘行为 → 窗口比例 → 记住窗口位置 → 内存清理 → 界面缩放。
        _generalAppearanceFields = [LanguageSelector, SettingsRailToggle, TrayCloseComboBox, WindowRatioComboBox,
            RememberWindowBoundsToggle, MemoryCleanupToggle, UiScaleModeComboBox, UiScaleNumberBox,
            RailGeneralCheckBox, RailAccountCheckBox, RailPersonalizationCheckBox, RailWidgetsCheckBox,
            RailConnectionCheckBox, RailGameDirectoryCheckBox, RailLaunchParamsCheckBox, RailSavesCheckBox,
            RailPrecompileCheckBox, RailModsCheckBox, RailUpdatesCheckBox, RailWorkshopCheckBox, RailAboutCheckBox];
        _generalAppearanceCards = [LanguageCard, SettingsRailCard, TrayBehaviorCard, WindowRatioCard, RememberWindowBoundsCard, MemoryCleanupCard, ScaleCard];
        _sliderRepeatTimer = DispatcherQueue.CreateTimer();
        _sliderRepeatTimer.Interval = TimeSpan.FromMilliseconds(50);
        _sliderRepeatTimer.Tick += (_, _) =>
        {
            if (_isOpen && !_isClosing && _selectedIndex == Array.IndexOf(_categories, PersonalizationButton) &&
                XamlRoot is { } root && ReferenceEquals(FindAppearanceField(FocusManager.GetFocusedElement(root)), ThemeStatusBarScaleSlider))
                SliderProgressSoundRequested?.Invoke(this, EventArgs.Empty);
            else
                StopSliderRepeatSound();
        };
        ThemeStatusBarScaleSlider.LostFocus += (_, _) => StopSliderRepeatSound();
        UiScaleNumberBox.Minimum = LauncherAppearanceSettings.MinimumUiScale;
        UiScaleNumberBox.Maximum = LauncherAppearanceSettings.MaximumUiScale;
        AboutPeopleHost.SizeChanged += AboutPeopleHost_SizeChanged;
        AboutVersionValue.Text = LauncherBuildInfo.DisplayVersion;
        UpdateAboutStaticMetadata();
    }

    public event EventHandler? Dismissed;
    internal event EventHandler? Opened;
    internal event EventHandler? BackNavigationRequested;
    /// <summary>
    /// 进入二级页（一级分类列表 → 某一页、仓库列表 → 版本列表）。它对应音效里的
    /// 「按下」（selected），不是同层移动选中项用的 select —— 换层和换选中项是两种手势。
    /// </summary>
    internal event EventHandler? EnterLevelSoundRequested;
    internal event EventHandler? SliderProgressSoundRequested;
    public event EventHandler? AccountActionRequested;
    public event EventHandler? AccountPreferencesLoadRequested;
    public event EventHandler? AccountPreferencesSignOutRequested;
    internal event EventHandler<LauncherAccountPreferenceSelection>? AccountPreferencesSaveRequested;
    internal event EventHandler<bool>? StarScoutConsentChanged;
    internal event EventHandler? StarScoutAdviceRequested;
    public event EventHandler? AuthorizationPageRequested;
    public event EventHandler? UpdateCheckRequested;
    public event EventHandler? UpdateInstallRequested;
    internal event EventHandler<(bool AutoProbe, string PreferredSource)>? UpdateSourcePreferenceChanged;
    internal event EventHandler<string>? UpdateModeChanged;
    internal event EventHandler<LauncherAppearanceSettings>? AppearanceChanged;

    /// <summary>「仓库」页卸载 / 切换版本之后：首页按钮与仓库选择要跟着重算。</summary>
    internal event EventHandler? RepositoryStateChanged;

    internal Task RequestRetiredVersionUninstallAsync(string repo, string version, Action<string> report)
    {
        FlushPendingAppearance();
        return RepositoryManageControl.RequestRetiredVersionUninstallAsync(repo, version, report);
    }

    /// <summary>「仓库」页空状态里的「前往选择仓库」：外壳收起本面板并打开首页仓库面板。</summary>
    internal event EventHandler? RepositoryPickerRequested;
    internal event Action<WorkshopPane.Transfer?>? WorkshopTransferChanged;
    public bool IsOpen => _isOpen;

    /// <summary>
    /// 账号弹幕偏好卡上有没有"玩家选过但还没保存"的改动。外部（插件 / 心跳）刷新拿到新值时要问它：
    /// 玩家手上的选择优先，不能被一次背景刷新悄悄覆盖。
    /// </summary>
    internal bool AccountPreferencesDirty => _accountPreferenceDirty;

    /// <summary>账号弹幕偏好卡此刻是真的显示着（面板开着 + 已登录 + 已读到过一份）。</summary>
    internal bool AccountPreferencesVisible =>
        _isOpen && _nickname is not null && _accountPreferencesReady &&
        AccountPreferencesCard.Visibility == Visibility.Visible;

    private LauncherDanmakuStyle? _accountDanmakuStyle;
    private bool _updatingStarScoutToggle;
    private (LauncherAppearanceSettings Settings, LauncherPalette Palette, LauncherText Text, bool HighContrast, bool SignedIn, LauncherDanmakuStyle? Style)? _pendingAppearance;
    private bool _appearanceFlushQueued;

    internal void SetStarScoutConsent(bool accepted)
    {
        if (StarScoutTelemetryToggle is null)
            return;
        _updatingStarScoutToggle = true;
        try
        {
            StarScoutTelemetryToggle.IsOn = accepted;
        }
        finally
        {
            _updatingStarScoutToggle = false;
        }
    }

    private int _scoutDeviceCount = -1;

    internal void SetStarScoutCount(int count)
    {
        _scoutDeviceCount = count;
        if (StarScoutCountText is null)
            return;
        if (count >= 0)
        {
            StarScoutCountText.Text = string.Format(_text("scoutDevices"), count);
            StarScoutCountText.Visibility = Visibility.Visible;
        }
        else
        {
            StarScoutCountText.Text = string.Empty;
            StarScoutCountText.Visibility = Visibility.Collapsed;
        }
    }

    private void StarScoutAdviceButton_Click(object sender, RoutedEventArgs args)
    {
        EnterLevelSoundRequested?.Invoke(this, EventArgs.Empty);
        StarScoutAdviceRequested?.Invoke(this, EventArgs.Empty);
    }

    private void StarScoutTelemetryToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (_updatingStarScoutToggle)
            return;
        StarScoutConsentChanged?.Invoke(this, StarScoutTelemetryToggle.IsOn);
    }

    internal void SetAccountDanmakuStyle(LauncherDanmakuStyle? style)
    {
        _accountDanmakuStyle = style;
        UpdateAccountDanmakuStyle();
    }

    private readonly SolidColorBrush _backdropSpeedTint = new();
    private readonly SolidColorBrush _detailSpeedTint = new();
    private readonly SolidColorBrush _navigationSpeedTint = new();

    /// <summary>
    /// 完整档在压暗层后虚化主页，极速和高对比度只保留压暗层。
    /// </summary>
    private void ApplyMotionEffects(AppearanceMotionEffects effects, bool highContrast)
    {
        bool useAcrylic = !highContrast && effects == AppearanceMotionEffects.Full;
        if (!useAcrylic)
            ReleaseHomeBlur();
        else if (_isOpen && !_isClosing)
            EnsureHomeBlur();
        // 遮罩层固定实色：它是覆盖整窗的最大一层，还要做透明度动画；挂亚克力时
        // 合成层会随动画/摘挂重建，导致主界面闪一下或留下没刷新的方块。
        // 面板两层（左侧抽屉 / 二级页底板）仅在完整动效且非高对比度下使用亚克力，极速与高对比度退回实色。
        ApplyPaneTint(Backdrop, BackdropAcrylic, _backdropSpeedTint, full: false, opaque: highContrast);
        ApplyPaneTint(DetailPane, DetailPaneAcrylic, _detailSpeedTint, full: useAcrylic, opaque: true);
        ApplyPaneTint(NavigationSurface, PaneAcrylic, _navigationSpeedTint, full: useAcrylic, opaque: true);
    }

    private static void ApplyPaneTint(Grid surface, AcrylicBrush acrylic, SolidColorBrush tint, bool full, bool opaque)
    {
        if (full)
        {
            if (!ReferenceEquals(surface.Background, acrylic))
                surface.Background = acrylic;
            return;
        }

        tint.Color = opaque ? LauncherPalette.OpaqueSpeedTint(acrylic) : LauncherPalette.SpeedTint(acrylic);
        if (!ReferenceEquals(surface.Background, tint))
            surface.Background = tint;
    }

    private static void ApplyPaneTint(Border surface, AcrylicBrush acrylic, SolidColorBrush tint, bool full, bool opaque)
    {
        if (full)
        {
            if (!ReferenceEquals(surface.Background, acrylic))
                surface.Background = acrylic;
            return;
        }

        tint.Color = opaque ? LauncherPalette.OpaqueSpeedTint(acrylic) : LauncherPalette.SpeedTint(acrylic);
        if (!ReferenceEquals(surface.Background, tint))
            surface.Background = tint;
    }

    internal void ApplyAppearance(LauncherAppearanceSettings settings, LauncherPalette palette, LauncherText text,
        bool highContrast, bool signedIn, LauncherDanmakuStyle? style)
    {
        _appearance = settings;
        ApplyMotionEffects(settings.MotionEffects, highContrast);
        _highContrast = highContrast;
        _text = text.Get;
        _launcherText = text;
        _accountDanmakuStyle = style;

        // 面板未打开时把子页的本地化与调色板重建延后到首帧之后或首次 Open，避免阻塞主窗口首屏渲染。
        if (!_isOpen && Visibility == Visibility.Collapsed)
        {
            _pendingAppearance = (settings, palette, text, highContrast, signedIn, style);
            if (!_appearanceFlushQueued)
            {
                _appearanceFlushQueued = true;
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, FlushPendingAppearance);
            }
            return;
        }

        _pendingAppearance = null;
        ApplyAppearanceCore(settings, palette, text, highContrast, signedIn, style);
    }

    private void FlushPendingAppearance()
    {
        _appearanceFlushQueued = false;
        if (_pendingAppearance is not { } pending)
            return;
        _pendingAppearance = null;
        ApplyAppearanceCore(pending.Settings, pending.Palette, pending.Text,
            pending.HighContrast, pending.SignedIn, pending.Style);
    }

    private void ApplyAppearanceCore(LauncherAppearanceSettings settings, LauncherPalette palette, LauncherText text,
        bool highContrast, bool signedIn, LauncherDanmakuStyle? style)
    {
        _appearance = settings;
        _highContrast = highContrast;
        _text = text.Get;
        _launcherText = text;
        StarScoutAdviceText.Text = text.Get("scoutAdvice");
        AutomationProperties.SetName(StarScoutAdviceButton, StarScoutAdviceText.Text);
        StarScoutTelemetryTitle.Text = text.Get("scoutTitle");
        StarScoutTelemetrySubtitle.Text = text.Get("scoutSettings");
        AutomationProperties.SetName(StarScoutTelemetryToggle, StarScoutTelemetryTitle.Text);
        SetStarScoutCount(_scoutDeviceCount);
        ConnectionSettingsControl.ApplyLocalization(text);
        GameDirectoryControl.ApplyLocalization(text);
        LaunchParamsControl.ApplyLocalization(text);
        PrecompileControl.ApplyLocalization(text);
        ModsControl.ApplyLocalization(text);
        UpdateControl.ApplyLocalization(text);
        WorkshopControl.ApplyLocalization(text);
        PluginsControl.ApplyLocalization(text);
        AiIntegrationControl.ApplyLocalization(text);
        ThemePackOpenWorkshopButton.Content = text.Get("themePackOpenWorkshop");
        AutomationProperties.SetName(ThemePackOpenWorkshopButton, ThemePackOpenWorkshopButton.Content?.ToString() ?? string.Empty);
        // 主题包状态栏的占位文案可能在本地化之前就写进 UI，这里补翻一次（否则会露出 key）。
        if (ThemePackStatus.Tag is string themeStatusKey && themeStatusKey.Length > 0)
            ThemePackStatus.Text = text.Get(themeStatusKey);
        ApplyPortUpdateLocalization();
        SetPaletteResources(palette, highContrast);
        ApplyConnectionPalette();
        ApplyPortUpdatePalette((Brush)Resources["SurfaceBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentSoftBrush"], (Brush)Resources["OnAccentSoftBrush"]);
        var dialogTheme = LauncherDialogTheme.FromPalette(palette, settings.WindowStyle == AppearanceWindowStyle.Windows11);
        GameDirectoryControl.StorageTheme = () => dialogTheme;
        ModsControl.DialogTheme = dialogTheme;
        WorkshopControl.DialogTheme = dialogTheme;
        PluginsControl.DialogTheme = dialogTheme;
        RenderUpdateCenter();
        LaunchParamsControl.DialogTheme = dialogTheme;
        GameDirectoryControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        GameDirectoryControl.ApplyExtendedPalette((Brush)Resources["SurfaceBrush"],
            (Brush)Resources["OnAccentSoftBrush"], highContrast);
        LaunchParamsControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        LaunchParamsControl.ApplyExtendedPalette((Brush)Resources["SurfaceBrush"], (Brush)Resources["AccentBrush"],
            (Brush)ContentArea.Resources["DetailOnAccent"], (Brush)Resources["OnAccentSoftBrush"]);
        PrecompileControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        UpdateControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        UpdateControl.ApplyExtendedPalette((Brush)Resources["SurfaceBrush"], (Brush)Resources["AccentBrush"],
            (Brush)ContentArea.Resources["DetailOnAccent"], (Brush)Resources["OnAccentSoftBrush"]);
        PluginsControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        AiIntegrationControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"],
            (Brush)Resources["OnAccentSoftBrush"], (Brush)Resources["SurfaceBrush"]);
        WorkshopControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        WorkshopControl.ApplyExtendedPalette((Brush)Resources["SurfaceBrush"], (Brush)Resources["OnAccentSoftBrush"], highContrast);
        RepositorySettingsControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TitleBrush"], (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"], (Brush)Resources["OnAccentSoftBrush"]);
        // 仓库管理页：卡片 / 描边 / 正文 / 次要文字 / 强调 / 强调淡底，与「目录」「预编译」同一套入参。
        RepositoryManageControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        ModsControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        ModsControl.ApplyExtendedPalette((Brush)Resources["SurfaceBrush"], (Brush)Resources["OnAccentSoftBrush"], highContrast);
        ApplyRoundedSettings();
        RepositoryManageControl.ApplyCornerStyle(LauncherDialogTheme.RoundedFromResources());
        // 设置面板三层：完整档保留毛玻璃（按深浅主题调校 TintOpacity / Luminosity / FallbackColor，
        // 避免浅色主题下对透明窗口模糊出浑浊深灰），极速档按同一批参数折算等效压暗实色。
        Color backdropTint = highContrast
            ? palette.Background
            : palette.IsDark
                ? palette.Background
                : LauncherPalette.Mix(palette.Surface, palette.Background, 0.30);
        Color paneTint = highContrast
            ? palette.Surface
            : LauncherPalette.Mix(palette.Surface, palette.Background, palette.IsDark ? 0.14 : 0.10);
        Color detailTint = highContrast
            ? palette.Background
            : LauncherPalette.Mix(palette.Background, palette.Surface, palette.IsDark ? 0.30 : 0.72);
        BackdropAcrylic.TintColor = backdropTint;
        _homeBlur?.SetBaseColor(backdropTint);
        BackdropAcrylic.TintOpacity = highContrast ? 1 : palette.IsDark ? 0.48 : 0.50;
        BackdropAcrylic.TintLuminosityOpacity = highContrast ? 1 : palette.IsDark ? 0.62 : 0.82;
        BackdropAcrylic.FallbackColor = highContrast
            ? palette.Background
            : WithAlpha(LauncherPalette.Mix(backdropTint, palette.Surface, 0.18), palette.IsDark ? (byte)214 : (byte)222);
        PaneAcrylic.TintColor = paneTint;
        PaneAcrylic.TintOpacity = highContrast ? 1 : palette.IsDark ? 0.84 : 0.82;
        PaneAcrylic.TintLuminosityOpacity = highContrast ? 1 : palette.IsDark ? 0.88 : 0.94;
        PaneAcrylic.FallbackColor = paneTint;
        DetailPaneAcrylic.TintColor = detailTint;
        DetailPaneAcrylic.TintOpacity = highContrast ? 1 : palette.IsDark ? 0.88 : 0.88;
        DetailPaneAcrylic.TintLuminosityOpacity = highContrast ? 1 : palette.IsDark ? 0.92 : 0.96;
        DetailPaneAcrylic.FallbackColor = detailTint;
        ApplyMotionEffects(settings.MotionEffects, highContrast);
        PaneSurface.BorderBrush = (Brush)Resources["LineBrush"];
        DetailPane.BorderBrush = (Brush)Resources["LineBrush"];
        _focusFrost.UpdateTheme(palette, highContrast, _reduceMotion);
        _focusFrost.SetMotionEffects(settings.MotionEffects);
        // 语言 / 调色板变化时文案必须重设，这里显式标记为已应用。
        SetCategoryText();
        UpdateAppearanceLabels();
        UpdateAppearanceControls();
        ThemeColorSwatch.Fill = Brush(palette.Accent);
        _accountDanmakuStyle = style;
        UpdateAccountDanmakuStyle();
    }

    internal void SetAppearanceSaveFailed(bool failed)
    {
        AppearanceSaveStatus.Text = _text("appearanceSaveUnavailable");
        AccountLauncherAccentSaveStatus.Text = AppearanceSaveStatus.Text;
        AccountLauncherAccentSaveStatus.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
        _saveStatusStoryboard?.Stop();
        _saveStatusStoryboard = null;
        if (_reduceMotion)
        {
            AppearanceSaveStatus.Opacity = failed ? 1 : 0;
            AppearanceSaveStatus.Visibility = failed ? Visibility.Visible : Visibility.Collapsed;
            return;
        }
        if (failed)
            AppearanceSaveStatus.Visibility = Visibility.Visible;
        var animation = new DoubleAnimation { To = failed ? 1 : 0, Duration = TimeSpan.FromMilliseconds(failed ? 220 : 140), EasingFunction = new CubicEase { EasingMode = failed ? EasingMode.EaseOut : EasingMode.EaseIn } };
        Storyboard.SetTarget(animation, AppearanceSaveStatus);
        Storyboard.SetTargetProperty(animation, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_saveStatusStoryboard, storyboard))
                return;
            _saveStatusStoryboard = null;
            if (!failed)
                AppearanceSaveStatus.Visibility = Visibility.Collapsed;
            storyboard.Stop();
        };
        _saveStatusStoryboard = storyboard;
        storyboard.Begin();
    }

    private Storyboard? _saveStatusStoryboard;

    internal void SetAccountDetails(string? nickname, string? username, string? uid, ImageSource? avatar, bool pending, bool canEditPreferences, string? statusKey, string? expiresText = null, string? statusTextOverride = null)
    {
        var previousNickname = _nickname;
        _nickname = Clean(nickname); _username = Clean(username); _uid = Clean(uid); _avatar = avatar;
        // Only the active account supplies a UID. The browser handles its own session.
        WorkshopControl.SetPresetAccount(_uid);
        WorkshopControl.SetSaveAccount(_uid);
        if (previousNickname is not null && _nickname is null) AccountPreferencesSignOutRequested?.Invoke(this, EventArgs.Empty);
        _pending = pending; _statusKey = Clean(statusKey); _statusTextOverride = Clean(statusTextOverride); _expiresText = Clean(expiresText);
        _canEditAccountPreferences = canEditPreferences && _nickname is not null;
        if (_nickname is null)
        {
            _accountPreferences = null;
            _accountPreferencesReady = _accountPreferenceLoadPending = _accountPreferenceBusy = _accountPreferenceDirty = false;
            AccountPreferencesCard.Visibility = AccountBundlesSection.Visibility = Visibility.Collapsed;
            AccountBundleItems.ItemsSource = null;
            AccountTitleListView.ItemsSource = null;
            UpdateAccountDanmakuStyle();
        }
        _accountLoadDeferred = _canEditAccountPreferences && !_accountPreferencesReady && !_accountPreferenceLoadPending;
        RefreshAccountAvailability();
    }

    internal void RefreshAccountAvailability()
    {
        RefreshAccountContent();
        // Only resume a deferred first load. A route change must not overwrite local edits.
        if (!_accountLoadDeferred || !_canEditAccountPreferences || _accountPreferencesReady ||
            _accountPreferenceLoadPending || LauncherOnlineStatus.AccountsDisabled ||
            AccountPreferencesLoadRequested is not { } load)
            return;
        _accountLoadDeferred = false;
        _accountPreferenceLoadPending = true;
        load(this, EventArgs.Empty);
    }

    internal void SetWornRankBadges(LauncherRankBadgeData[] badges)
    {
        AccountRankBadges.ItemsSource = badges;
        AccountRankBadges.Visibility = badges.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RankValue.Visibility = badges.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void RefreshRankStyles()
    {
        if (_accountPreferencesReady && !_accountPreferenceDirty && !_accountPreferenceBusy && _accountPreferences is { } prefs)
            SetAccountPreferences(prefs, AccountPreferencesStatus.Text);
    }

    internal void SetAccountPreferences(LauncherAccountPreferencesResponse? result, string? status = null)
    {
        // An earlier request can complete after local sign-out or a route change.
        if (_nickname is null) return;
        if (result is null && LauncherOnlineStatus.AccountsDisabled)
        {
            _accountPreferenceLoadPending = false;
            _accountLoadDeferred = _canEditAccountPreferences && !_accountPreferencesReady;
            SetAccountPreferencesSaving(false);
            return;
        }
        if (result is not null)
        {
            _accountPreferences = result;
            var bundles = (result.Bundles ?? Array.Empty<string>()).Select(id => new LauncherPreferenceOption(id, _text(LauncherPreferenceLabels.Bundle(id)!))).ToArray();
            AccountBundleItems.ItemsSource = bundles;
            AccountBundlesLabel.Text = _text("accountBundlesHeading");
            AccountBundlesEmptyText.Text = _text("accountBundlesEmpty");
            AccountBundleItems.Visibility = bundles.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            AccountBundlesEmptyText.Visibility = bundles.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            AccountBundlesSection.Visibility = result.Bundles is null ? Visibility.Collapsed : Visibility.Visible;
            AutomationProperties.SetName(AccountBundleItems, AccountBundlesLabel.Text);
            _accountPreferencesReady = false;
            AccountColorComboBox.ItemsSource = result.Colors.Select(id => new LauncherPreferenceOption(id, _text(LauncherPreferenceLabels.Color(id)))).ToArray();
            AccountTitleModeComboBox.ItemsSource = new[]
            {
                new LauncherPreferenceOption("auto", _text("accountPreferenceAuto")),
                new LauncherPreferenceOption("none", _text("accountPreferenceNone")),
                new LauncherPreferenceOption("custom", _text("accountPreferenceCustom")),
            };
            bool follow = long.TryParse(_uid, out long uid) && Plugins.SponsorBadgePreference.Read(
                _pluginHost?.SettingsFor(PluginStartupPolicy.DanmakuId), uid);
            var titleOptions = LauncherRankBadgeData.Create(result.RankTags, _text,
                Plugins.SponsorBadgePreference.Color(follow, result.Preferences.Color),
                _highContrast, _reduceMotion, _launcherText?.Language);
            AccountTitleListView.ItemsSource = titleOptions;
            AccountColorComboBox.SelectedValue = result.Preferences.Color;
            string mode = result.Preferences.RankTags is null ? "auto" : result.Preferences.RankTags.Length == 0 ? "none" : "custom";
            AccountTitleModeComboBox.SelectedValue = mode;
            AccountTitleListView.SelectedItems.Clear();
            if (result.Preferences.RankTags is { Length: > 0 } selectedRanks)
                foreach (var option in titleOptions.Where(option => selectedRanks.Contains(option.Id, StringComparer.Ordinal)))
                    AccountTitleListView.SelectedItems.Add(option);
            AccountTitleListView.Visibility = mode == "custom" ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(AccountColorComboBox, AccountColorLabel.Text);
            AutomationProperties.SetName(AccountTitleModeComboBox, AccountTitleLabel.Text);
            _accountPreferencesReady = true;
            // 控件刚被服务器上的值整份重写：此刻没有"未保存的改动"。
            _accountPreferenceDirty = false;
            UpdateAccountDanmakuStyle();
            AccountPreferencesCard.Visibility = Visibility.Visible;
        }
        else
        {
            _accountPreferences = null;
            AccountBundleItems.ItemsSource = Array.Empty<LauncherPreferenceOption>();
            AccountBundlesSection.Visibility = Visibility.Collapsed;
        }
        AccountPreferencesStatus.Text = status ?? string.Empty;
        _accountPreferenceLoadPending = false;
        if (result is null && status is not null) AccountPreferencesCard.Visibility = Visibility.Visible;
        _accountPreferenceBusy = false;
        _accountLoadDeferred = false;
        UpdateAccountPreferenceControls();
    }

    internal void SetAccountPreferencesSaving(bool saving, string? status = null)
    {
        _accountPreferenceBusy = saving;
        UpdateAccountPreferenceControls();
        AccountPreferencesStatus.Text = status ?? string.Empty;
    }

    private bool CanEditOnlinePreferences => _canEditAccountPreferences && _accountPreferencesReady &&
        !_accountPreferenceBusy && !LauncherOnlineStatus.AccountsDisabled;

    private void UpdateAccountPreferenceControls()
    {
        bool enabled = CanEditOnlinePreferences;
        AccountColorComboBox.IsEnabled = AccountTitleModeComboBox.IsEnabled = AccountPreferencesSaveButton.IsEnabled = enabled;
        AccountTitleListView.IsEnabled = enabled && AccountTitleModeComboBox.SelectedValue as string == "custom";
    }

    private void AccountPreference_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (CanEditOnlinePreferences)
            _accountPreferenceDirty = true;
    }

    private void AccountTitleMode_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        string? mode = AccountTitleModeComboBox.SelectedValue as string;
        bool custom = mode == "custom";
        AccountTitleListView.IsEnabled = custom && CanEditOnlinePreferences;
        AccountTitleListView.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        if (CanEditOnlinePreferences)
            _accountPreferenceDirty = true;
    }

    private void AccountTitleListView_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (CanEditOnlinePreferences && AccountTitleModeComboBox.SelectedValue as string == "custom")
            _accountPreferenceDirty = true;
    }

    private void AccountPreferencesSaveButton_Click(object sender, RoutedEventArgs args)
    {
        if (!CanEditOnlinePreferences || AccountColorComboBox.SelectedValue is not string color ||
            AccountTitleModeComboBox.SelectedValue is not string mode) return;
        string[]? tags = mode switch
        {
            "auto" => null,
            "none" => Array.Empty<string>(),
            "custom" => AccountTitleListView.SelectedItems.OfType<LauncherRankBadgeData>()
                .Select(option => option.Id).Distinct(StringComparer.Ordinal).ToArray(),
            _ => null,
        };
        AccountPreferencesSaveRequested?.Invoke(this, new LauncherAccountPreferenceSelection(color, tags));
    }

    internal void SetAuthorizationPageReady(bool ready)
    {
        _authorizationPageReady = ready;
        RefreshAccountContent();
    }

    internal void SetDismissFocus(Control focus) => _returnFocus = focus;

    public void Open(Control returnFocus, bool reduceMotion, Func<string, string> text, string? initialCategory = null)
    {
        ArgumentNullException.ThrowIfNull(returnFocus); ArgumentNullException.ThrowIfNull(text);
        CancelPendingDismissal();
        FlushPendingAppearance();
        _pageStoryboard?.Stop();
        _pageStoryboard = null;
        _pageTransitionGeneration++;
        if (_pageCompositionPrepared || _selectedIndex >= 0)
            ResetDetailComposition();
        DetailPane.Opacity = 1;
        PageTranslation.X = 0;
        var wasVisible = _isOpen;
        _animationGeneration++; _returnFocus = returnFocus; _reduceMotion = reduceMotion; _text = text;
        _isClosing = false;
        _isOpen = true;
// 不指定分类时停在二级列表，不要直接钻进某一页：点「设置」应该先看到分类，
        // 而不是一开门就站在「通用」的详情里。只有从具体入口（主题包、游戏目录等）
        // 调进来时才带 initialCategory 直接跳页。
        if (string.IsNullOrWhiteSpace(initialCategory))
        {
            _selectedIndex = -1;
        }
        else
        {
            _selectedIndex = Array.FindIndex(_categories,
                button => string.Equals(button.Tag as string, initialCategory, StringComparison.Ordinal));
            if (_selectedIndex < 0)
                _selectedIndex = -1;
            else
                _lastCategoryIndex = _selectedIndex;
        }
        // ── 第一段：只做零 IO、零重建的轻量赋值，让面板立刻可见并开始滑入。
        // 内容填充（分类页 Refresh、列表重建、响应式布局）放到第二段，否则用户
        // 点开设置后要等整棵内容填完才看到面板，表现为「点了没反应，1~2 秒后突然出现」。
        PaneHeading.Text = _text("settings");
        AutomationProperties.SetName(BackButton, _text(_selectedIndex < 0 ? "close" : "back"));
        // 词表没变就不重设这几十处静态文案（纯内存但量大，是打开延迟的一部分）。
        if (!Equals(_categoryTextSource, text))
            SetCategoryText();
        CategoryHeading.Text = _selectedIndex >= 0 ? _text((string)_categories[_selectedIndex].Tag) : string.Empty;
        var detailVisibility = _selectedIndex >= 0 ? Visibility.Visible : Visibility.Collapsed;
        DetailHost.Visibility = detailVisibility;
        DetailPane.Visibility = detailVisibility;
        // 先只切可见性，让正确的分类页立刻出现（内容在第二段填充）。
        UpdateCategoryVisibility();
        // 响应式布局只做尺寸计算与属性赋值（无 IO、无集合重建），留在第一段
        // 保证滑入距离用的是真实面板宽度。
        UpdateResponsiveLayout();
        if (!wasVisible)
        {
            Visibility = Visibility.Visible;
            RestoreBackdropBrush();
            OverlayRoot.Opacity = 1;
            Backdrop.Opacity = 0;
            PaneTranslation.X = 0;
            DrawerTranslation.X = -(PaneWidth + (DetailPane.Visibility == Visibility.Visible ? DetailWidth : 0));
        }
        int generation = _animationGeneration;
        // 直达某个分类时先把内容建好再滑入：否则面板滑到一半还是空白，
        // 等动画结束才填内容，看起来就像掉帧。无分类的导航页内容很轻，仍走延后填充。
        if (_selectedIndex >= 0)
            ApplyOpenContent(generation);
        Animate(true, generation);
        Opened?.Invoke(this, EventArgs.Empty);
        // 用 _animationGeneration 做代次校验，快速开关时旧回调不会写坏新状态。
        if (_selectedIndex < 0)
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal,
                () => ApplyOpenContent(generation));
        }
    }

    /// <summary>
    /// 打开设置面板的第二段：填充分类内容、选中态与响应式布局。
    /// 同一代次只执行一次，重复调用（延后队列 + 动画完成回调）是安全的。
    /// </summary>
    private void ApplyOpenContent(int generation)
    {
        if (generation != _animationGeneration || !_isOpen || _isClosing)
            return;
        if (_openContentGeneration == generation)
            return;
        _openContentGeneration = generation;
        UpdateCategoryContent();
        UpdateSelectionVisuals();
        UpdateResponsiveLayout();
    }

    /// <summary>
    /// 收起面板并等收尾动画结束。仓库页的「前往选择仓库」要用它：首页仓库面板在设置页下面，
    /// 不先关掉这一层，面板就会被挡住。
    /// </summary>
    internal async Task<bool> DismissAsync()
    {
        if (!_isOpen)
            return true;

        // A newer navigation owns the close even if it reuses the same animation.
        CancelPendingDismissal();
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingDismissal = completion;
        int generation = _isClosing ? _animationGeneration : _animationGeneration + 1;
        RequestDismiss();
        return await completion.Task && generation == _animationGeneration && !_isOpen && IsLoaded;
    }

    internal void CancelPendingDismissal()
    {
        var completion = _pendingDismissal;
        _pendingDismissal = null;
        completion?.TrySetResult(false);
    }

    private void SetCategoryText()
    {
        if (_launcherText is not null)
            ConnectionSettingsControl.ApplyLocalization(_launcherText);
        if (_launcherText is not null)
            RepositorySettingsControl.ApplyLanguage(_launcherText.Language);
        RepositorySettingsControl.ApplyLocalization(_text);
        if (_launcherText is not null)
            RepositoryManageControl.ApplyLocalization(_launcherText);
        CategoryGroupBasics.Text = _text("settingsGroupBasics");
        CategoryGroupGame.Text = _text("settingsGroupGame");
        CategoryGroupDeploy.Text = _text("settingsGroupLauncher");
        for (var i = 0; i < _categories.Length; i++)
        {
            var label = _text((string)_categories[i].Tag);
            _categoryTexts[i].Text = label;
            AutomationProperties.SetName(_categories[i], label);
        }
        AutomationProperties.SetName(BackButton, _text(_selectedIndex < 0 ? "close" : "back"));
        if (_selectedIndex >= 0)
            CategoryHeading.Text = _text((string)_categories[_selectedIndex].Tag);
        UsernameLabel.Text = _text("accountUsername"); UidLabel.Text = _text("accountUid"); RankLabel.Text = _text("accountRank");
        AccountDanmakuStyleLabel.Text = _text("accountDanmakuStyle");
        AccountLauncherAccentLabel.Text = _text("accountLauncherAccent");
        AccountLauncherAccentSaveStatus.Text = _text("appearanceSaveUnavailable");
        AutomationProperties.SetLabeledBy(AccountLauncherAccentComboBox, AccountLauncherAccentLabel);
        OpenAuthorizationText.Text = _text("accountOpenPage");
        AuthorizationPageHint.Text = _text("accountOpenHint");
        AutomationProperties.SetName(OpenAuthorizationButton, OpenAuthorizationText.Text);
        ApplyAboutLocalization();
        // 通用页的语言下拉框：标签、说明、候选与选中项都跟着词表重设（换语言时也走这里）。
        UpdateLanguageControls();
        // 小组件页文案与动态插件小组件列表跟着词表重设。
        ApplyWidgetsLocalization();
        SettingsRailLabel.Text = _text("settingsRailLabel");
        SettingsRailDescription.Text = _text(_appearance.ModernHome ? "settingsRailModernDescription" : "settingsRailDescription");
        AutomationProperties.SetHelpText(SettingsRailToggle, SettingsRailDescription.Text);
        TrayCloseLabel.Text = _text("settingsTrayCloseLabel");
        TrayCloseOptionAsk.Content = _text("settingsTrayCloseAsk");
        TrayCloseOptionTray.Content = _text("settingsTrayCloseTray");
        TrayCloseOptionExit.Content = _text("settingsTrayCloseExit");
        AutomationProperties.SetName(TrayCloseComboBox, _text("settingsTrayCloseLabel"));
        SettingsRailPagesHeading.Text = _text("settingsRailPages");
        RailGeneralCheckBox.Content = _text("general");
        RailAccountCheckBox.Content = _text("account");
        RailPersonalizationCheckBox.Content = _text("personalization");
        RailWidgetsCheckBox.Content = WidgetText("widgets", "小组件");
        RailConnectionCheckBox.Content = _text("connection");
        RailGameDirectoryCheckBox.Content = _text("gameDirectory");
        RailLaunchParamsCheckBox.Content = _text("launchParams");
        RailSavesCheckBox.Content = _text("savesSection");
        RailPrecompileCheckBox.Content = _text("precompile");
        RailModsCheckBox.Content = _text("modsSection");
        RailUpdatesCheckBox.Content = _text("updates");
        RailWorkshopCheckBox.Content = _text("workshopSection");
        RailAboutCheckBox.Content = _text("about");
        AutomationProperties.SetName(SettingsRailToggle, _text("settingsRailToggle"));
        foreach (var pageCheckBox in SettingsRailPageCheckBoxes())
            AutomationProperties.SetName(pageCheckBox, pageCheckBox.Content?.ToString() ?? string.Empty);
        RefreshAccountContent();
        _categoryTextSource = _text;
    }

    /// <summary>
    /// 账号主题色只在账号页展示：个性化页已把「启动器强调色」与「账号主题色」合并成一个主题色入口，
    /// 账号偏好本身仍由账号页的弹幕颜色控件读写，这里的样式面板只负责如实显示官网给的样式与颜色。
    /// </summary>
    private void UpdateAccountDanmakuStyle()
    {
        if (AccountDanmakuStyleSwatch is null)
            return;

        AccountDanmakuStyleLimited.Text = _text("styleLimited");
        AccountDanmakuStyleLimited.Visibility = _accountDanmakuStyle?.Limited == true ? Visibility.Visible : Visibility.Collapsed;
        AccountDanmakuStyleSwatch.Fill = _accountDanmakuStyle is { } style && LauncherPalette.TryParseColor(style.DisplayAccent, out var color)
            ? Brush(color) : (Brush)Resources["CardBrush"];
        AccountDanmakuStyleSwatch.Visibility = _accountDanmakuStyle is null ? Visibility.Collapsed : Visibility.Visible;
        AccountDanmakuStyleValue.Text = _accountDanmakuStyle switch
        {
            null => _text(_nickname is null ? "styleSignIn" : "styleUnavailable"),
            { LabelKey: { } labelKey } => _text(labelKey),
            _ => _text("styleUnavailable"),
        };
    }

    private void UpdateAppearanceLabels()
    {
        ThemeColorLabel.Text = _text("appearanceAccountThemeColor");
        ThemeLabel.Text = _text("appearanceTheme");
        ModernHomeLabel.Text = _text("appearanceModernHome");
        ModernHomeDescription.Text = _text("appearanceModernHomeDescription");
        WindowStyleLabel.Text = _text("appearanceWindowStyle");
        MotionEffectsLabel.Text = _text("appearanceMotionEffects");
        MotionEffectsDescription.Text = _text("appearanceMotionEffectsDescription");
        MaterialLabel.Text = _text("appearanceMaterial");
        ScaleLabel.Text = _text("appearanceScale");
        WindowRatioLabel.Text = _text("appearanceWindowRatio");
        WindowRatioFreeItem.Content = WidgetText("appearanceWindowRatioFree", "自由");
        RememberWindowBoundsLabel.Text = WidgetText("settingsRememberWindowBounds", "记住上次窗口大小与位置");
        RememberWindowBoundsDescription.Text = WidgetText("settingsRememberWindowBoundsDescription", "下次启动时恢复上次关闭前的窗口尺寸与屏幕位置");
        AutomationProperties.SetLabeledBy(ThemeColorComboBox, ThemeColorLabel);
        AutomationProperties.SetLabeledBy(ThemeComboBox, ThemeLabel);
        AutomationProperties.SetName(ModernHomeToggle, ModernHomeLabel.Text);
        AutomationProperties.SetHelpText(ModernHomeToggle, ModernHomeDescription.Text);
        AutomationProperties.SetLabeledBy(WindowStyleComboBox, WindowStyleLabel);
        AutomationProperties.SetLabeledBy(MotionEffectsComboBox, MotionEffectsLabel);
        AutomationProperties.SetLabeledBy(MaterialComboBox, MaterialLabel);
        AutomationProperties.SetLabeledBy(UiScaleModeComboBox, ScaleLabel);
        AutomationProperties.SetName(UiScaleNumberBox, _text("appearanceScalePercent"));
        AutomationProperties.SetLabeledBy(WindowRatioComboBox, WindowRatioLabel);
        AutomationProperties.SetName(RememberWindowBoundsToggle, RememberWindowBoundsLabel.Text);
        MemoryCleanupLabel.Text = _text("memoryCleanupLabel");
        MemoryCleanupDescription.Text = _text("memoryCleanupDescription");
        AutomationProperties.SetName(MemoryCleanupToggle, MemoryCleanupLabel.Text);
        AutomationProperties.SetHelpText(MemoryCleanupToggle, MemoryCleanupDescription.Text);
        SetItemText(ThemeComboBox, ["appearanceLight", "appearanceDark", "appearanceSystem"]);
        ApplyThemeColorOptions();
        ApplyPersonalizationDescription();
        SetItemText(WindowStyleComboBox, ["appearanceWindowStyle", "appearanceWindowStyle"], ["Windows 10", "Windows 11"]);
        SetItemText(MaterialComboBox, ["appearanceMica", "appearanceMicaAlt", "appearanceAcrylicThin", "appearanceAcrylicBase", "appearanceSolid"]);
        SetItemText(MotionEffectsComboBox, ["appearanceMotionFull", "appearanceMotionSpeed"]);
        SetItemText(UiScaleModeComboBox, ["appearanceSystem", "appearanceAdaptive", "appearanceCustom"]);
        ApplyThemePackLabels();
    }

    /// <summary>
    /// 页面说明只呈现官网文案（personalizationDescription）。词条还没落地时整行隐藏，
    /// 免得把键名或本地自撰的描述当成偏好设置项显示出来。
    /// </summary>
    private void ApplyPersonalizationDescription()
    {
        if (PersonalizationDescription is null)
            return;

        string text = _text("personalizationDescription");
        bool available = !string.IsNullOrEmpty(text) && !string.Equals(text, "personalizationDescription", StringComparison.Ordinal);
        PersonalizationDescription.Text = available ? text : string.Empty;
        PersonalizationDescription.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 主题色的候选项：第一项表示跟随账号主题色（清空本地覆盖），其余是启动器预设色。
    /// 名称取自官网账号颜色的词条，两处入口合并后不再维护第二套本地叫法。
    /// </summary>
    private LauncherPreferenceOption[] ThemeColorOptions() =>
        [new LauncherPreferenceOption(string.Empty, _text("launcherAccentFollowCurrent")),
            .. LauncherPalette.AccentPresetIds.Select(id => new LauncherPreferenceOption(id, _text(LauncherPreferenceLabels.Color(id))))];

    /// <summary>重建主题色列表并回显当前选择；选项内容未变时不重置 ItemsSource，避免 SelectionChanged 期间触发 WinUI ComboBox COMException。</summary>
    private void ApplyThemeColorOptions()
    {
        bool ready = _appearanceReady;
        _appearanceReady = false;
        try
        {
            var options = ThemeColorOptions();
            string selected = _appearance.LauncherAccentId ?? string.Empty;
            SyncComboBoxOptions(ThemeColorComboBox, options, selected);
            SyncComboBoxOptions(AccountLauncherAccentComboBox, options, selected);
        }
        finally
        {
            _appearanceReady = ready;
        }
    }

    private static void SyncComboBoxOptions<T>(ComboBox comboBox, IReadOnlyList<T> options, string selectedValue)
    {
        if (comboBox.ItemsSource is not IReadOnlyList<T> existing || !existing.SequenceEqual(options))
            comboBox.ItemsSource = options;
        if (!Equals(comboBox.SelectedValue, selectedValue))
            comboBox.SelectedValue = selectedValue;
    }

    private CheckBox[] SettingsRailPageCheckBoxes() => [RailGeneralCheckBox, RailAccountCheckBox, RailPersonalizationCheckBox,
        RailWidgetsCheckBox, RailConnectionCheckBox, RailGameDirectoryCheckBox, RailLaunchParamsCheckBox, RailSavesCheckBox,
        RailPrecompileCheckBox, RailModsCheckBox, RailUpdatesCheckBox, RailWorkshopCheckBox, RailAboutCheckBox];

    private void ModernHomeToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (_appearanceReady)
            Commit(_appearance with { ModernHome = ModernHomeToggle.IsOn });
    }

    private void SettingsRailToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (_appearanceReady && !_appearance.ModernHome)
            Commit(_appearance with { EnableSettingsRail = SettingsRailToggle.IsOn });
    }

    private void MemoryCleanupToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (!_appearanceReady || MemoryCleanupToggle.IsOn == LauncherRuntime.Settings.Launch.CleanMemoryBeforeGame)
            return;
        LauncherRuntime.Settings.Launch.CleanMemoryBeforeGame = MemoryCleanupToggle.IsOn;
        LauncherRuntime.Save();
        NotificationSoundRequested?.Invoke(this, "toggle");
    }

    private void RememberWindowBoundsToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (_appearanceReady)
            Commit(_appearance with { RememberWindowBounds = RememberWindowBoundsToggle.IsOn });
    }

    /// <summary>托盘关闭行为：和关闭确认框里的「记住我的选择」共用 tray-preferences.json 的 closeAction。</summary>
    private void TrayCloseSelection_Changed(object sender, SelectionChangedEventArgs args)
    {
        if (_trayCloseSyncing || !_appearanceReady)
            return;

        LauncherTrayPreferences.SaveCloseAction(TrayCloseComboBox.SelectedIndex switch
        {
            1 => LauncherCloseAction.Tray,
            2 => LauncherCloseAction.Exit,
            _ => LauncherCloseAction.Ask,
        });
    }

    /// <summary>打开设置页时把落盘的偏好灌回下拉，灌的过程不触发写回。</summary>
    private void SyncTrayCloseToggle()
    {
        _trayCloseSyncing = true;
        try
        {
            TrayCloseComboBox.SelectedIndex = LauncherTrayPreferences.CloseAction() switch
            {
                LauncherCloseAction.Tray => 1,
                LauncherCloseAction.Exit => 2,
                _ => 0,
            };
        }
        finally
        {
            _trayCloseSyncing = false;
        }
    }
    private void SettingsRailPage_Changed(object sender, RoutedEventArgs args)
    {
        if (!_appearanceReady)
            return;

        string[] pages = SettingsRailPageCheckBoxes()
            .Where(checkBox => checkBox.IsChecked == true && checkBox.Tag is string)
            .Select(checkBox => (string)checkBox.Tag!)
            .ToArray();
        // The rail is the only settings entry point while it is enabled, so the last
        // pinned page stays pinned instead of leaving an empty rail behind.
        if (pages.Length == 0 && sender is CheckBox lastUnpinned)
        {
            _appearanceReady = false;
            lastUnpinned.IsChecked = true;
            _appearanceReady = true;
            return;
        }
        if (_appearance.PinnedSettingsPages.SequenceEqual(pages, StringComparer.Ordinal))
            return;
        Commit(_appearance with { PinnedSettingsPages = pages });
    }

    private void SetItemText(ComboBox comboBox, string[] keys, string[]? fallback = null)
    {
        for (var i = 0; i < comboBox.Items.Count && i < keys.Length; i++)
            if (comboBox.Items[i] is ComboBoxItem item) item.Content = fallback is not null && i < fallback.Length ? fallback[i] : _text(keys[i]);
    }

    private void UpdateAppearanceControls()
    {
        _appearanceReady = false;
        ThemeComboBox.SelectedIndex = _appearance.Theme switch { AppearanceTheme.Light => 0, AppearanceTheme.Dark => 1, _ => 2 };
        WindowStyleComboBox.SelectedIndex = _appearance.WindowStyle == AppearanceWindowStyle.Windows10 ? 0 : 1;
        ApplyThemeColorOptions();
        MaterialComboBox.SelectedIndex = _appearance.Material switch { AppearanceMaterial.Mica => 0, AppearanceMaterial.MicaAlt => 1, AppearanceMaterial.AcrylicThin => 2, AppearanceMaterial.AcrylicBase => 3, _ => 4 };
        MotionEffectsComboBox.SelectedIndex = _appearance.MotionEffects == AppearanceMotionEffects.Speed ? 1 : 0;
        // 极速档只是临时把「生效材质」压成纯色，用户选的那一项仍然记着；下拉因此只置灰、不改选值。
        MaterialComboBox.IsEnabled = _appearance.MotionEffects == AppearanceMotionEffects.Full;
        WindowRatioComboBox.SelectedIndex = _appearance.WindowRatio switch
        {
            AppearanceAspectRatio.Ratio16x10 => 1,
            AppearanceAspectRatio.Free => 2,
            _ => 0,
        };
        RememberWindowBoundsToggle.IsOn = _appearance.RememberWindowBounds;
        MemoryCleanupToggle.IsOn = LauncherRuntime.Settings.Launch.CleanMemoryBeforeGame;
        ModernHomeToggle.IsOn = _appearance.ModernHome;
        SettingsRailToggle.IsEnabled = !_appearance.ModernHome;
        SettingsRailToggle.IsOn = _appearance.ShowSettingsRail;
        SyncTrayCloseToggle();
        var pinned = _appearance.PinnedSettingsPages.ToHashSet(StringComparer.Ordinal);
        foreach (var pageCheckBox in SettingsRailPageCheckBoxes())
            pageCheckBox.IsChecked = pageCheckBox.Tag is string page && pinned.Contains(page);
        UiScaleModeComboBox.SelectedIndex = _appearance.ScaleMode switch
        {
            AppearanceScaleMode.Adaptive => 1,
            AppearanceScaleMode.Custom => 2,
            _ => 0
        };
        if (_appearance.UiScale is int scale && UiScaleNumberBox.Value != scale)
            UiScaleNumberBox.Value = scale;
        SetScaleFieldVisibility(_appearance.ScaleMode == AppearanceScaleMode.Custom);
        _appearanceReady = true;
        UpdateThemePackControls();
    }

    private void SetPaletteResources(LauncherPalette palette, bool highContrast)
    {
        Color panel = palette.Surface;
        Color elevated = highContrast ? palette.Surface : LauncherPalette.Mix(palette.Surface, palette.Background, palette.IsDark ? 0.16 : 0.045);
        Color secondary = palette.Background;
        Color text = palette.Text;
        Color muted = palette.Muted;
        Color line = palette.Line;
        Color accentSoft = palette.AccentSoft;
        SetBrush("SurfaceBrush", panel);
        SetBrush("SecondaryNavigationBrush", secondary);
        SetBrush("CardBrush", elevated);
        SetBrush("TitleBrush", text);
        SetBrush("TextBrush", text);
        SetBrush("MutedBrush", muted);
        SetBrush("LineBrush", line);
        SetBrush("AccentBrush", palette.Accent);
        // Templates retain these brush instances, including when the page is already open.
        // In high contrast the palette provides the system highlight and highlight text.
        var detail = ContentArea.Resources;
        SetDetailBrush("DetailAccent", palette.Accent);
        SetDetailBrush("DetailAccentHover", highContrast ? palette.Accent : LauncherPalette.Mix(palette.Accent, elevated, 0.10));
        SetDetailBrush("DetailAccentPressed", highContrast ? palette.Accent : LauncherPalette.Mix(palette.Accent, elevated, 0.20));
        SetDetailBrush("DetailOnAccent", palette.AccentText);
        void SetDetailBrush(string key, Color color)
        {
            if (detail[key] is SolidColorBrush brush && brush.Color != color)
                brush.Color = color;
        }
        SetBrush("AccentStrongBrush", palette.AccentStrong);
        SetBrush("AccentSoftBrush", accentSoft);
        SetBrush("OnAccentSoftBrush", palette.OnAccentSoft);
        SetBrush("CategoryButtonBrush", default);
        SetBrush("CategoryHoverBrush", highContrast ? accentSoft
            : WithAlpha(LauncherPalette.Mix(palette.Surface, palette.Accent, palette.IsDark ? 0.26 : 0.18), palette.IsDark ? (byte)136 : (byte)152));
        SetBrush("CategoryPressedBrush", highContrast ? accentSoft
            : WithAlpha(LauncherPalette.Mix(palette.Surface, palette.Accent, palette.IsDark ? 0.38 : 0.28), palette.IsDark ? (byte)168 : (byte)184));
        SetBrush("SelectedCategoryBrush", accentSoft);
        SetBrush("CategoryTextBrush", muted);
        SetBrush("SelectedCategoryTextBrush", highContrast ? palette.OnAccentSoft : text);
        SetBrush("CategoryMarkerBrush", palette.AccentStrong);
    }
    private void SetBrush(string key, Color color) { if (Resources[key] is SolidColorBrush brush) brush.Color = color; }
    private static SolidColorBrush Brush(Color color) => new(color);
    private static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);
    private void ApplyRoundedSettings()
    {
        // 窗口风格选 Win10 时整窗直角：外壳已经把 ControlCornerRadius 写成 0，
        // 这里沿用同一个判据，设置页的卡片 / 字段才不会和主界面两套观感。
        bool rounded = LauncherDialogTheme.RoundedFromResources();
        var surfaceDesign = new CornerRadius(10);
        var controlDesign = new CornerRadius(6);
        var badgeDesign = new CornerRadius(4);
        var control = new CornerRadius(rounded ? 6 : 0);
        foreach (var button in _categories)
            LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, controlDesign, rounded);
        foreach (var field in _appearanceFields)
            LauncherCornerStyle.Apply(field, Control.CornerRadiusProperty, controlDesign, rounded);
        foreach (var field in _generalAppearanceFields)
            LauncherCornerStyle.Apply(field, Control.CornerRadiusProperty, controlDesign, rounded);
        LauncherCornerStyle.Apply(AccountColorComboBox, Control.CornerRadiusProperty, controlDesign, rounded);
        LauncherCornerStyle.Apply(AccountTitleModeComboBox, Control.CornerRadiusProperty, controlDesign, rounded);
        foreach (var card in _appearanceCards)
            LauncherCornerStyle.Apply(card, Border.CornerRadiusProperty, surfaceDesign, rounded);
        foreach (var card in _generalAppearanceCards)
            LauncherCornerStyle.Apply(card, Border.CornerRadiusProperty, surfaceDesign, rounded);
        foreach (var card in new[] { PortUpdateOptionsCard, PortUpdateListCard, WidgetsLayoutCard, BuiltInWidgetsCard, PluginWidgetsCard })
            LauncherCornerStyle.Apply(card, Border.CornerRadiusProperty, surfaceDesign, rounded);
        foreach (var field in new Control[] { PortAutoCheckToggle, PortAutoApplyToggle, PortIntervalComboBox, WidgetsResetLayoutButton, WidgetDanmakuSettingsButton, WidgetGpuOverrideBox })
            LauncherCornerStyle.Apply(field, Control.CornerRadiusProperty, controlDesign, rounded);
        LauncherCornerStyle.Apply(AccountDetails, Border.CornerRadiusProperty, surfaceDesign, rounded);
        LauncherCornerStyle.Apply(AccountPreferencesCard, Border.CornerRadiusProperty, surfaceDesign, rounded);
        LauncherCornerStyle.Apply(StarScoutTelemetryCard, Border.CornerRadiusProperty, surfaceDesign, rounded);
        LauncherCornerStyle.Apply(StarScoutTelemetryToggle, Control.CornerRadiusProperty, controlDesign, rounded);
        LauncherCornerStyle.Apply(AboutVersionCard, Border.CornerRadiusProperty, surfaceDesign, rounded);
        LauncherCornerStyle.Apply(AboutMetaCard, Border.CornerRadiusProperty, surfaceDesign, rounded);
        LauncherCornerStyle.Apply(AboutEmblemBadge, Border.CornerRadiusProperty, new CornerRadius(12), rounded);
        LauncherCornerStyle.Apply(AboutEmblemBar, Border.CornerRadiusProperty, new CornerRadius(2, 2, 0, 0), rounded);
        LauncherCornerStyle.Apply(AboutVersionBadge, Border.CornerRadiusProperty, new CornerRadius(6), rounded);
        LauncherCornerStyle.Apply(AboutChannelBadge, Border.CornerRadiusProperty, badgeDesign, rounded);
        foreach (var button in new[] { BackButton, AccountActionButton, OpenAuthorizationButton,
                     AccountPreferencesSaveButton, StarScoutAdviceButton, PortCheckNowButton, PortUpdateAllButton,
                     AboutLinkWebsiteButton, AboutLinkGitHubButton, AboutLinkGtaHubButton, AboutLinkChangelogButton })
            LauncherCornerStyle.Apply(button, Control.CornerRadiusProperty, controlDesign, rounded);
        UpdateControl.ApplyCornerRadius(control);
        LaunchParamsControl.ApplyCornerRadius(control);
        ModsControl.ApplyCornerRadius(control);
        WorkshopControl.ApplyCornerRadius(control);
        AiIntegrationControl.ApplyCornerRadius(control);
        LauncherCornerStyle.Sweep(PluginsControl, rounded);
        LauncherCornerStyle.Sweep(AboutPeopleHost, rounded);
        _focusFrost.SyncAllCornerRadii();

        // 只在档位真的变了时记一行：没有截图能力时，这是设置页也跟着变直角的唯一凭据。
        if (_roundedSettingsApplied != rounded)
        {
            _roundedSettingsApplied = rounded;
            LauncherLog.Write("appearance", $"设置页{(rounded ? "圆角" : "直角")}：卡片 " +
                $"{ThemePacksCard.CornerRadius.TopLeft:0} · 返回按钮 {BackButton.CornerRadius.TopLeft:0}");
        }
    }

    private void SetScaleFieldVisibility(bool show)
    {
        if (_scaleFieldShown == show)
            return;

        _scaleFieldShown = show;
        UiScaleNumberBox.IsEnabled = show;
        double from = ScaleValuePanel.Visibility == Visibility.Visible ? ScaleValuePanel.Opacity : 0;
        _scaleFieldStoryboard?.Stop();
        _scaleFieldStoryboard = null;
        if (_reduceMotion || !_isOpen)
        {
            ScaleValuePanel.Opacity = show ? 1 : 0;
            ScaleValuePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        if (show)
            ScaleValuePanel.Visibility = Visibility.Visible;
        var animation = new DoubleAnimation
        {
            From = from, To = show ? 1 : 0, Duration = TimeSpan.FromMilliseconds(160),
            EasingFunction = new CubicEase { EasingMode = show ? EasingMode.EaseOut : EasingMode.EaseIn }
        };
        Storyboard.SetTarget(animation, ScaleValuePanel);
        Storyboard.SetTargetProperty(animation, "Opacity");
        var storyboard = new Storyboard();
        storyboard.Children.Add(animation);
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_scaleFieldStoryboard, storyboard))
                return;
            _scaleFieldStoryboard = null;
            ScaleValuePanel.Opacity = show ? 1 : 0;
            ScaleValuePanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            storyboard.Stop();
        };
        _scaleFieldStoryboard = storyboard;
        storyboard.Begin();
    }

    private void UpdateDetailPaneClip(double width, double height)
    {
        if (DetailHost.Visibility != Visibility.Visible || !double.IsFinite(width) || !double.IsFinite(height))
            return;
        double safeW = Math.Max(0, width);
        double safeH = Math.Max(0, height);
        var current = DetailPaneClip.Rect;
        if (current.X == 0 && current.Y == 0 && Math.Abs(current.Width - safeW) < 0.5 && Math.Abs(current.Height - safeH) < 0.5)
            return;
        DetailPaneClip.Rect = new Windows.Foundation.Rect(0, 0, safeW, safeH);
    }

    private void UpdateResponsiveLayout()
    {
        if (_updatingResponsiveLayout || ActualWidth <= 0)
            return;

        bool navigationOnly = _selectedIndex < 0 && DetailPane.Visibility != Visibility.Visible;
        if (_lastResponsiveLayout is { } cached &&
            Math.Abs(cached.Width - ActualWidth) < 0.5 &&
            Math.Abs(cached.Height - ActualHeight) < 0.5 &&
            cached.NavigationOnly == navigationOnly)
            return;

        _updatingResponsiveLayout = true;
        try
        {
            _lastResponsiveLayout = (ActualWidth, ActualHeight, navigationOnly);
            double availableWidth = Math.Max(0, ActualWidth);
            // Keep the Stage 1 left drawer at a steady width; Stage 2 glides out from behind it
            // and fills the full remaining right area seamlessly without a blank trailing margin.
            double navigationWidth = Math.Min(availableWidth, Math.Clamp(availableWidth - 320, 210, NavigationPaneWidth));
            double remaining = Math.Max(0, availableWidth - navigationWidth);
            if (Math.Abs(PaneSurface.MaxWidth - availableWidth) >= 0.5)
                PaneSurface.MaxWidth = availableWidth;
            if (Math.Abs(PaneSurface.Width - navigationWidth) >= 0.5)
                PaneSurface.Width = navigationWidth;
            PaneTranslation.X = 0;

            bool shortPane = ActualHeight is > 0 and < 445;
            var headerMargin = new Thickness(16, shortPane ? 8 : 11, 14, shortPane ? 4 : 6);
            if (PaneHeader.Margin != headerMargin)
                PaneHeader.Margin = headerMargin;

            double detailHostWidth = Math.Min(remaining, MaxDetailPaneWidth);
            if (!_isOpen)
                DrawerTranslation.X = -(navigationWidth + (DetailPane.Visibility == Visibility.Visible ? detailHostWidth : 0));

            // 一级导航展开且二级详情页折叠时跳过详情树尺寸与卡片改写，避免 gen=1 首次布局在折叠子树上触发 LayoutCycle。
            if (navigationOnly)
                return;

            if (_lastDetailResponsiveLayout is { } detailCached &&
                Math.Abs(detailCached.Width - ActualWidth) < 0.5 &&
                Math.Abs(detailCached.Height - ActualHeight) < 0.5)
                return;
            _lastDetailResponsiveLayout = (ActualWidth, ActualHeight);

            var detailMargin = new Thickness(navigationWidth, 0, 0, 0);
            if (DetailHost.Margin != detailMargin)
                DetailHost.Margin = detailMargin;
            // 注意：宽屏时详情页紧挨一级栏右侧显示，靠左对齐。
            if (DetailHost.HorizontalAlignment != HorizontalAlignment.Left)
                DetailHost.HorizontalAlignment = HorizontalAlignment.Left;
            if (DetailPane.HorizontalAlignment != HorizontalAlignment.Left)
                DetailPane.HorizontalAlignment = HorizontalAlignment.Left;
            // 两层容器初始宽度为 Auto (NaN)，首次布局时必须显式赋值。
            if (double.IsNaN(DetailHost.Width) || Math.Abs(DetailHost.Width - detailHostWidth) >= 0.5)
                DetailHost.Width = detailHostWidth;
            if (double.IsNaN(DetailPane.Width) || Math.Abs(DetailPane.Width - detailHostWidth) >= 0.5)
                DetailPane.Width = detailHostWidth;
            UpdateDetailPaneClip(detailHostWidth, Math.Max(0, ActualHeight));

            // 左边小、右边大：详情页要贴着一级栏的右缘开始，而不是整体居中。
            double leftMargin = detailHostWidth < 900 ? 24 : 32;
            double rightMargin = detailHostWidth < 900 ? 32 : detailHostWidth < 1300 ? 56 : 72;
            var contentMargin = new Thickness(leftMargin, 30, rightMargin, 30);
            if (ContentArea.Margin != contentMargin)
                ContentArea.Margin = contentMargin;
            double detailWidth = Math.Max(0, detailHostWidth - leftMargin - rightMargin);
            bool stackCards = detailWidth < 450;
            UpdateAboutAndPortResponsiveLayout(detailWidth);
            PersonalizationContent.Spacing = shortPane ? 10 : 14;
            // 通用页的两张外观卡片（左侧快捷栏、窗口比例）沿用同样的内边距与窄屏堆叠规则。
            foreach (var card in _appearanceCards.Concat(_generalAppearanceCards))
            {
                card.Padding = shortPane ? new Thickness(16, 9, 16, 9) : new Thickness(16, 13, 16, 13);
                card.MinHeight = shortPane ? 56 : 64;
                if (card.Child is not Grid row)
                    continue;
                row.ColumnDefinitions[1].Width = new GridLength(stackCards ? 0 : detailWidth < 540 ? 132 : 168);
                row.ColumnSpacing = stackCards ? 0 : 12;
                row.RowSpacing = stackCards ? 5 : 0;
                if (row.Children[0] is FrameworkElement label && row.Children[1] is FrameworkElement field)
                {
                    Grid.SetColumnSpan(label, stackCards ? 2 : 1);
                    Grid.SetColumn(field, stackCards ? 0 : 1);
                    Grid.SetColumnSpan(field, stackCards ? 2 : 1);
                    Grid.SetRow(field, stackCards ? 1 : 0);
                }
            }
            Grid.SetColumn(ScaleValuePanel, stackCards ? 0 : 1);
            Grid.SetColumnSpan(ScaleValuePanel, stackCards ? 2 : 1);
            Grid.SetRow(ScaleValuePanel, stackCards ? 2 : 1);
        }
        finally
        {
            _updatingResponsiveLayout = false;
        }
    }
    private void Pane_SizeChanged(object sender, SizeChangedEventArgs args) => UpdateResponsiveLayout();
    private void DetailHost_SizeChanged(object sender, SizeChangedEventArgs args) =>
        UpdateDetailPaneClip(args.NewSize.Width, args.NewSize.Height);

    private void CategoryButton_Click(object sender, RoutedEventArgs args)
    {
        if (sender is Button button)
            OpenCategoryPage(Array.IndexOf(_categories, button));
    }
    private void SelectCategory(int index)
    {
        if (index < 0 || index >= _categories.Length)
            return;

        if (_selectedIndex < 0)
        {
            _lastCategoryIndex = index;
            UpdateSelectionVisuals();
        }
    }

    private void OpenCategoryPage(int index, bool focusDetail = false)
    {
        if (!_isOpen || _isClosing || index < 0 || index >= _categories.Length)
            return;

        if (_selectedIndex == index)
        {
            if (focusDetail && FirstCategoryFocusStop(index) is { } currentFirst)
                FocusControl(currentFirst);
            return;
        }

        int previousIndex = _selectedIndex;
        bool switchingTab = previousIndex >= 0 && DetailPane.Visibility == Visibility.Visible;
        _selectedIndex = _lastCategoryIndex = index;
        if (_categories[index] == PersonalizationButton && LauncherThemeSupport.IsSupported &&
            LauncherRuntime.Settings.WelcomeSeen.Add("theme"))
            LauncherRuntime.Save();
        if (focusDetail)
            EnterLevelSoundRequested?.Invoke(this, EventArgs.Empty);
        _focusDetailAfterTransition = focusDetail;
        CategoryHeading.Text = _text((string)_categories[index].Tag);
        UpdateCategoryContent(suppressChildEntrance: !_reduceMotion);
        UpdateSelectionVisuals();
        DetailHost.Visibility = Visibility.Visible;
        DetailPane.Visibility = Visibility.Visible;
        UpdateResponsiveLayout();
        AutomationProperties.SetName(BackButton, _text("back"));
        AnimatePageTransition(show: true, switchingTab: switchingTab, direction: previousIndex >= 0 && index < previousIndex ? -1 : 1);
    }

    private Control? FirstCategoryFocusStop(int index) =>
        index == Array.IndexOf(_categories, PersonalizationButton) ? _appearanceFields.FirstOrDefault(control => control.IsEnabled)
            : index == Array.IndexOf(_categories, WidgetsButton) ? WidgetsFocusStops().FirstOrDefault() ?? BackButton
            : index == Array.IndexOf(_categories, NotificationsButton) ? NotificationStops().FirstOrDefault() ?? BackButton
            : index == Array.IndexOf(_categories, AccountButton) ? AccountPreferenceStops().FirstOrDefault() ?? AccountActionButton
            : index == Array.IndexOf(_categories, ConnectionButton) ? ConnectionFocusStops().FirstOrDefault() ?? BackButton
            : index == Array.IndexOf(_categories, SavesButton)
                ? RepositorySettingsControl.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, RepositoryButton)
                    ? RepositoryManageControl.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, PrecompileButton)
                    ? PrecompileControl.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, ModsButton)
                    ? ModsControl.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, UpdatesButton) ? UpdateFocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, GeneralButton) ? GeneralSettingsFocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, GameDirectoryButton) ? GameDirectoryControl.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, LaunchParamsButton) ? LaunchParamsControl.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, WorkshopButton) ? WorkshopControl.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, PluginsButton) ? PluginsControl.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, AiIntegrationButton) ? AiIntegrationControl.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, AboutButton) ? AboutFocusStops().FirstOrDefault() ?? BackButton
                : BackButton;

    private void ReturnToNavigation()
    {
        if (!_isOpen || _isClosing)
            return;
        if (_selectedIndex < 0)
        {
            RequestDismiss();
            return;
        }

        BackNavigationRequested?.Invoke(this, EventArgs.Empty);
        ReturnToNavigationWithoutSound();
    }

    internal void HandleEscapeFromOutside()
    {
        if (!_isOpen || _isClosing)
            return;
        NavigateBackOrDismiss();
    }

    private void NavigateBackOrDismiss()
    {
        BackNavigationRequested?.Invoke(this, EventArgs.Empty);
        if (_selectedIndex >= 0)
            ReturnToNavigationWithoutSound();
        else
            RequestDismiss();
    }

    internal bool HasOpenTransientPopup => _themeRemovalMenu is not null ||
        _appearanceFields.Concat(_generalAppearanceFields).OfType<ComboBox>()
        .Append(PortIntervalComboBox)
        .Append(AccountLauncherAccentComboBox).Append(AccountColorComboBox).Append(AccountTitleModeComboBox).Append(ConnectionSettingsControl.OpenComboBox)
        .Any(combo => combo?.IsDropDownOpen == true) || RepositorySettingsControl.IsMenuOpen;

    internal bool IsFocusWithinPane(object? focused)
    {
        for (var element = focused as DependencyObject; element is not null; element = VisualTreeHelper.GetParent(element))
            if (ReferenceEquals(element, this))
                return true;
        return false;
    }

    private void ReturnToNavigationWithoutSound()
    {
        if (!_isOpen || _isClosing || _selectedIndex < 0)
            return;
        AnimatePageTransition(show: false);
    }

    private void BackButton_Click(object sender, RoutedEventArgs args)
    {
        if (!_isOpen || _isClosing)
            return;
        // 二级页按返回先回一级分类列表，再按一次才退出设置；
        // 以前是一步退到底，在二级页里想换分类必须整块重开。
        if (_selectedIndex >= 0)
        {
            BackNavigationRequested?.Invoke(this, EventArgs.Empty);
            ShowCategoryList();
            return;
        }

        BackNavigationRequested?.Invoke(this, EventArgs.Empty);
        RequestDismiss();
    }

    private void StartSliderRepeatSound(VirtualKey key)
    {
        if (_sliderRepeatTimer.IsRunning)
            return;
        SliderProgressSoundRequested?.Invoke(this, EventArgs.Empty);
        _sliderRepeatTimer.Start();
    }

    private void StopSliderRepeatSound() => _sliderRepeatTimer.Stop();

    private void Pane_PreviewKeyUp(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is VirtualKey.Left or VirtualKey.Right)
            StopSliderRepeatSound();
    }

    private void EnsurePageCompositionPrepared()
    {
        if (_pageCompositionPrepared)
            return;
        _pageCompositionPrepared = true;
        ElementCompositionPreview.SetIsTranslationEnabled(DetailPane, true);
        ElementCompositionPreview.SetIsTranslationEnabled(ContentArea, true);
    }

    private void ResetDetailComposition()
    {
        try
        {
            EnsurePageCompositionPrepared();
            var detailVisual = ElementCompositionPreview.GetElementVisual(DetailPane);
            detailVisual.StopAnimation("Translation.X");
            detailVisual.Properties.InsertVector3("Translation", Vector3.Zero);
            var contentVisual = ElementCompositionPreview.GetElementVisual(ContentArea);
            contentVisual.StopAnimation("Translation.Y");
            contentVisual.StopAnimation("Opacity");
            contentVisual.Properties.InsertVector3("Translation", Vector3.Zero);
            contentVisual.Opacity = 1f;
        }
        catch (Exception ex) when (ex is ObjectDisposedException or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
        }
        ContentArea.Opacity = 1;
        PageTranslation.X = 0;
    }

    private void AnimatePageTransition(bool show, bool switchingTab = false, int direction = 1)
    {
        int generation = ++_pageTransitionGeneration;
        _pageStoryboard?.Stop();
        _pageStoryboard = null;
        EnsurePageCompositionPrepared();
        PageTranslation.X = 0;
        // Keep XAML Opacity at 1 so Composition Visual.Opacity drives the fade on the render thread
        // without fighting XAML property animations or causing AcrylicBrush re-sampling.
        ContentArea.Opacity = 1;

        var detailVisual = ElementCompositionPreview.GetElementVisual(DetailPane);
        var contentVisual = ElementCompositionPreview.GetElementVisual(ContentArea);
        if (_reduceMotion)
        {
            ResetDetailComposition();
            CompletePageTransition(show, generation);
            return;
        }

        try
        {
            var compositor = detailVisual.Compositor;
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            if (show && switchingTab)
            {
                // DetailPane is already visible: keep the Acrylic surface stationary and only glide
                // ContentArea on the compositor thread so DWM never re-blurs a 1280px Acrylic slide.
                detailVisual.StopAnimation("Translation.X");
                detailVisual.Properties.InsertVector3("Translation", Vector3.Zero);

                float startY = direction >= 0 ? 12f : -12f;
                var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.30f, 1.0f));
                contentVisual.StopAnimation("Translation.Y");
                contentVisual.StopAnimation("Opacity");
                contentVisual.Properties.InsertVector3("Translation", new Vector3(0f, startY, 0f));
                contentVisual.Opacity = 0f;

                var slide = compositor.CreateScalarKeyFrameAnimation();
                slide.InsertKeyFrame(0f, startY);
                slide.InsertKeyFrame(1f, 0f, ease);
                slide.Duration = TimeSpan.FromMilliseconds(175);
                contentVisual.StartAnimation("Translation.Y", slide);

                var fade = compositor.CreateScalarKeyFrameAnimation();
                fade.InsertKeyFrame(0f, 0f);
                fade.InsertKeyFrame(1f, 1f, ease);
                fade.Duration = TimeSpan.FromMilliseconds(140);
                contentVisual.StartAnimation("Opacity", fade);
            }
            else
            {
                float offset = (float)DetailWidth;
                float fromX = show ? -offset : 0f;
                float toX = show ? 0f : -offset;
                int slideMs = show ? 220 : 200;
                int fadeMs = show ? 160 : 130;
                var ease = show
                    ? compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.30f, 1.0f))
                    : compositor.CreateCubicBezierEasingFunction(new Vector2(0.40f, 0.0f), new Vector2(0.20f, 1.0f));

                detailVisual.StopAnimation("Translation.X");
                detailVisual.Properties.InsertVector3("Translation", new Vector3(fromX, 0f, 0f));
                var slide = compositor.CreateScalarKeyFrameAnimation();
                slide.InsertKeyFrame(0f, fromX);
                slide.InsertKeyFrame(1f, toX, ease);
                slide.Duration = TimeSpan.FromMilliseconds(slideMs);
                detailVisual.StartAnimation("Translation.X", slide);

                contentVisual.StopAnimation("Translation.Y");
                contentVisual.Properties.InsertVector3("Translation", Vector3.Zero);
                contentVisual.StopAnimation("Opacity");
                contentVisual.Opacity = show ? 0f : 1f;
                var fade = compositor.CreateScalarKeyFrameAnimation();
                fade.InsertKeyFrame(0f, show ? 0f : 1f);
                fade.InsertKeyFrame(1f, show ? 1f : 0f, ease);
                fade.Duration = TimeSpan.FromMilliseconds(fadeMs);
                contentVisual.StartAnimation("Opacity", fade);
            }
            batch.End();
            batch.Completed += (_, _) =>
            {
                if (generation == _pageTransitionGeneration)
                    CompletePageTransition(show, generation);
            };
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ObjectDisposedException or System.Runtime.InteropServices.COMException)
        {
            System.Diagnostics.Debug.WriteLine($"Settings page transition could not start: {ex}");
            ResetDetailComposition();
            CompletePageTransition(show, generation);
        }
    }

    /// <summary>
    /// 从二级页退回一级分类列表（不带动画，用于返回键的第一段）。
    /// 与 <see cref="CompletePageTransition"/> 的收起分支保持同样的收尾动作，
    /// 免得两条路径的焦点与选中态不一致。
    /// </summary>
    private void ShowCategoryList()
    {
        StopSliderRepeatSound();
        _pageTransitionGeneration++;
        ResetDetailComposition();
        _selectedIndex = -1;
        DetailHost.Visibility = Visibility.Collapsed;
        DetailPane.Visibility = Visibility.Collapsed;
        CategoryHeading.Text = string.Empty;
        AutomationProperties.SetName(BackButton, _text("close"));
        UpdateCategoryContent();
        UpdateSelectionVisuals();
        UpdateResponsiveLayout();
        if (_lastCategoryIndex >= 0 && _lastCategoryIndex < _categories.Length)
            FocusControl(_categories[_lastCategoryIndex]);
    }

    private void CompletePageTransition(bool show, int generation)
    {
        if (generation != _pageTransitionGeneration)
            return;
        LauncherCrashContext.Record(LauncherCrashContext.Action.Ready);
        var detailVisibility = show ? Visibility.Visible : Visibility.Collapsed;
        DetailHost.Visibility = detailVisibility;
        DetailPane.Visibility = detailVisibility;
        var storyboard = _pageStoryboard;
        _pageStoryboard = null;
        storyboard?.Stop();
        ResetDetailComposition();

        // 底板是毛玻璃，永远保持 opacity 1：这里只做「兜回 1」，不给它播 alpha 动画。
        DetailPane.Opacity = 1;
        if (show)
        {
            if (_focusDetailAfterTransition && FirstCategoryFocusStop(_selectedIndex) is { } first)
                FocusControl(first);
            _focusDetailAfterTransition = false;
            return;
        }

        _focusDetailAfterTransition = false;
        StopSliderRepeatSound();
        int returnCategory = _selectedIndex;
        _selectedIndex = -1;
        _lastCategoryIndex = returnCategory;
        CategoryHeading.Text = string.Empty;
        AutomationProperties.SetName(BackButton, _text("close"));
        UpdateCategoryContent();
        UpdateSelectionVisuals();
        UpdateResponsiveLayout();
        FocusControl(_categories[_lastCategoryIndex]);
    }

    /// <summary>
    /// 只切换分类页的可见性：纯属性赋值，零 IO、零重建。
    /// 打开面板的第一段就调用它，让正确的分类页立刻可见，内容稍后由
    /// <see cref="UpdateCategoryContent"/> 的第二段填充。
    /// </summary>
    private void UpdateCategoryVisibility()
    {
        LauncherCrashContext.Record(LauncherCrashContext.Action.Settings,
            _selectedIndex >= 0 && _selectedIndex < _categories.Length ? _categories[_selectedIndex].Name : "Categories");
        bool Is(Button category) => _selectedIndex == Array.IndexOf(_categories, category);
        bool account = Is(AccountButton);
        bool general = Is(GeneralButton);
        bool personalization = Is(PersonalizationButton);
        bool widgets = Is(WidgetsButton);
        bool about = Is(AboutButton);
        bool connection = Is(ConnectionButton);
        bool repository = Is(RepositoryButton);
        bool saves = Is(SavesButton);
        bool gameDirectory = Is(GameDirectoryButton);
        bool launchParams = Is(LaunchParamsButton);
        bool precompile = Is(PrecompileButton);
        bool mods = Is(ModsButton);
        bool updates = Is(UpdatesButton);
        bool workshop = Is(WorkshopButton);
        bool plugins = Is(PluginsButton);
        bool aiIntegration = Is(AiIntegrationButton);

        AccountScrollViewer.Visibility = account ? Visibility.Visible : Visibility.Collapsed;
        NotificationsScrollViewer.Visibility = Is(NotificationsButton) ? Visibility.Visible : Visibility.Collapsed;
        GeneralSettingsScrollViewer.Visibility = general ? Visibility.Visible : Visibility.Collapsed;
        PersonalizationScrollViewer.Visibility = personalization ? Visibility.Visible : Visibility.Collapsed;
        WidgetsScrollViewer.Visibility = widgets ? Visibility.Visible : Visibility.Collapsed;
        AboutScrollViewer.Visibility = about ? Visibility.Visible : Visibility.Collapsed;
        if (about)
            RefreshAboutPeople();
        EmptyContent.Visibility = Visibility.Collapsed;
        ConnectionSettingsControl.Visibility = connection ? Visibility.Visible : Visibility.Collapsed;
        // 「存档」仍走旧控件；「仓库」改由本地仓库管理页承载。
        RepositorySettingsControl.Visibility = saves ? Visibility.Visible : Visibility.Collapsed;
        RepositoryManageControl.Visibility = repository ? Visibility.Visible : Visibility.Collapsed;
        GameDirectoryControl.Visibility = gameDirectory ? Visibility.Visible : Visibility.Collapsed;
        LaunchParamsControl.Visibility = launchParams ? Visibility.Visible : Visibility.Collapsed;
        PrecompileControl.Visibility = precompile ? Visibility.Visible : Visibility.Collapsed;
        ModsControl.Visibility = mods ? Visibility.Visible : Visibility.Collapsed;
        UpdatesPageScrollViewer.Visibility = updates ? Visibility.Visible : Visibility.Collapsed;
        bool enteringWorkshop = workshop && WorkshopControl.Visibility != Visibility.Visible;
        WorkshopControl.Visibility = workshop ? Visibility.Visible : Visibility.Collapsed;
        if (enteringWorkshop) WorkshopControl.SetKindFilter("mod");
        else if (workshop) WorkshopControl.OnOpened();
        PluginsControl.Visibility = plugins ? Visibility.Visible : Visibility.Collapsed;
        if (plugins)
            PluginsControl.Refresh();
        AiIntegrationControl.Visibility = aiIntegration ? Visibility.Visible : Visibility.Collapsed;
        if (aiIntegration)
            AiIntegrationControl.Refresh();
    }

    private void UpdateCategoryContent(bool suppressChildEntrance = false)
    {
        // 先切换各分类页的可见性（纯属性赋值，零 IO、零重建），再按分类填内容。
        UpdateCategoryVisibility();
        bool childReduceMotion = _reduceMotion || suppressChildEntrance;
        var account = _selectedIndex == Array.IndexOf(_categories, AccountButton);
        var personalization = _selectedIndex == Array.IndexOf(_categories, PersonalizationButton);
        var widgets = _selectedIndex == Array.IndexOf(_categories, WidgetsButton);
        var about = _selectedIndex == Array.IndexOf(_categories, AboutButton);
        var general = _selectedIndex == Array.IndexOf(_categories, GeneralButton);
        var connection = _selectedIndex == Array.IndexOf(_categories, ConnectionButton);
        var saves = _selectedIndex == Array.IndexOf(_categories, SavesButton);
        var repository = _selectedIndex == Array.IndexOf(_categories, RepositoryButton);
        var gameDirectory = _selectedIndex == Array.IndexOf(_categories, GameDirectoryButton);
        var launchParams = _selectedIndex == Array.IndexOf(_categories, LaunchParamsButton);
        var precompile = _selectedIndex == Array.IndexOf(_categories, PrecompileButton);
        var mods = _selectedIndex == Array.IndexOf(_categories, ModsButton);
        var updates = _selectedIndex == Array.IndexOf(_categories, UpdatesButton);

        // 「存档」显示存档段；「仓库」显示本地仓库管理（重扫占用 + 播进场动画）。
        if (saves)
            RepositorySettingsControl.ShowSection(true, childReduceMotion);
        else if (repository)
            RepositoryManageControl.Activate(childReduceMotion);
        else if (mods)
            RefreshModsCategory();
        EmptySectionMessage.Text = string.Empty;
        EmptySectionIcon.Glyph = "\uE839";
        if (!connection)
            ConnectionSettingsControl.CancelPendingProbe();
        if (!precompile)
            PrecompileControl.CancelPendingRun();

        // Keep Stage 2 content settled horizontally so it glides cleanly with the single
        // Composition transition without conflicting vertical card bounce.
        if (account)
        {
            RefreshAccountContent();
            AccountContent.Opacity = 1;
            AccountTranslation.Y = 0;
        }
        if (_selectedIndex == Array.IndexOf(_categories, NotificationsButton))
        {
            BuildNotifications();
            NotificationsScrollViewer.ChangeView(null, 0, null, true);
        }
        if (general)
        {
            GeneralSettingsScrollViewer.ChangeView(null, 0, null, true);
        }
        if (widgets)
        {
            WidgetsScrollViewer.ChangeView(null, 0, null, true);
            RefreshWidgetsPage();
        }
        if (connection)
        {
            ConnectionSettingsControl.RefreshFromRuntime();
            ConnectionSettingsControl.AnimateEntrance(reduceMotion: true);
        }
        if (personalization)
        {
            PersonalizationScrollViewer.ChangeView(null, 0, null, true);
            if (childReduceMotion)
            {
                _appearanceStoryboard?.Stop();
                _appearanceStoryboard = null;
                PersonalizationContent.Opacity = 1;
                PersonalizationTranslation.Y = 0;
                foreach (var card in _appearanceCards)
                    card.Opacity = 1;
            }
            else
            {
                AnimateAppearanceCards();
            }
        }
        if (updates)
        {
            // 面板自己滚到顶：启动器更新与仓库更新每次都从同一处开始读。
            UpdatesPageScrollViewer.ChangeView(null, 0, null, true);
            UpdateControl.Refresh();
            OpenUpdateCenter(childReduceMotion);
            UpdateControl.AnimateEntrance(childReduceMotion);
        }
        if (about)
        {
            AboutScrollViewer.ChangeView(null, 0, null, true);
            if (childReduceMotion)
            {
                _aboutStoryboard?.Stop();
                AboutContent.Opacity = 1;
                AboutTranslation.Y = 0;
            }
            else
            {
                AnimateAboutContent();
            }
        }
        if (gameDirectory)
        {
            GameDirectoryControl.Refresh();
            GameDirectoryControl.AnimateEntrance(childReduceMotion);
        }
        if (launchParams)
        {
            LaunchParamsControl.Refresh();
            LaunchParamsControl.AnimateEntrance(childReduceMotion);
        }
        if (precompile)
        {
            PrecompileControl.Refresh();
            PrecompileControl.AnimateEntrance(childReduceMotion);
        }
        if (!account && XamlRoot is { } root && ReferenceEquals(FocusManager.GetFocusedElement(root), AccountActionButton))
            AccountButton.Focus(FocusState.Programmatic);
    }

    private void AnimateAccountContent()
    {
        _accountStoryboard?.Stop();
        if (_reduceMotion)
        {
            AccountContent.Opacity = 1;
            AccountTranslation.Y = 0;
            return;
        }

        AccountContent.Opacity = 0;
        AccountTranslation.Y = 10;
        var storyboard = CreateContentEntrance(AccountContent, AccountTranslation, 230, 290);
        _accountStoryboard = storyboard;
        storyboard.Begin();
    }

    private void AnimateEmptyContent()
    {
        _emptyStoryboard?.Stop();
        if (_reduceMotion)
        {
            EmptyContent.Opacity = 1;
            EmptyTranslation.Y = 0;
            return;
        }

        EmptyContent.Opacity = 0;
        EmptyTranslation.Y = 8;
        var storyboard = CreateContentEntrance(EmptyContent, EmptyTranslation, 220, 280);
        _emptyStoryboard = storyboard;
        storyboard.Begin();
    }

    private static Storyboard CreateContentEntrance(FrameworkElement content, TranslateTransform translation,
        int fadeMilliseconds, int moveMilliseconds)
    {
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            To = 1,
            Duration = TimeSpan.FromMilliseconds(fadeMilliseconds),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fade, content);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);

        var move = new DoubleAnimation
        {
            To = 0,
            Duration = TimeSpan.FromMilliseconds(moveMilliseconds),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(move, translation);
        Storyboard.SetTargetProperty(move, "Y");
        storyboard.Children.Add(move);
        return storyboard;
    }
    private void AnimateAboutContent()
    {
        _aboutStoryboard?.Stop();
        if (_reduceMotion) { AboutContent.Opacity = 1; AboutTranslation.Y = 0; return; }
        AboutContent.Opacity = 0; AboutTranslation.Y = 12;
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation { To = 1, Duration = TimeSpan.FromMilliseconds(240), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        Storyboard.SetTarget(fade, AboutContent); Storyboard.SetTargetProperty(fade, "Opacity"); storyboard.Children.Add(fade);
        var move = new DoubleAnimation { To = 0, Duration = TimeSpan.FromMilliseconds(300), EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        Storyboard.SetTarget(move, AboutTranslation); Storyboard.SetTargetProperty(move, "Y"); storyboard.Children.Add(move);
        _aboutStoryboard = storyboard; storyboard.Begin();
    }
    private void AnimateAppearanceCards()
    {
        _appearanceStoryboard?.Stop();
        _appearanceStoryboard = null;
        if (_reduceMotion) { PersonalizationContent.Opacity = 1; PersonalizationTranslation.Y = 0; foreach (var card in _appearanceCards) card.Opacity = 1; return; }
        PersonalizationContent.Opacity = 0;
        PersonalizationTranslation.Y = 6;
        var storyboard = CreateContentEntrance(PersonalizationContent, PersonalizationTranslation, 180, 240);
        for (var i = 0; i < _appearanceCards.Length; i++)
        {
            var card = _appearanceCards[i];
            card.Opacity = 0;
            var cardFade = new DoubleAnimation
            {
                To = 1,
                BeginTime = TimeSpan.FromMilliseconds(Math.Min(i * 18, 90)),
                Duration = TimeSpan.FromMilliseconds(150),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(cardFade, card);
            Storyboard.SetTargetProperty(cardFade, "Opacity");
            storyboard.Children.Add(cardFade);
        }
        storyboard.Completed += (_, _) =>
        {
            if (!ReferenceEquals(_appearanceStoryboard, storyboard))
                return;
            _appearanceStoryboard = null;
            PersonalizationContent.Opacity = 1;
            PersonalizationTranslation.Y = 0;
            foreach (var card in _appearanceCards)
                card.Opacity = 1;
        };
        storyboard.Begin();
    }

    private void RefreshAccountContent()
    {
        if (AccountContent is null)
            return;

        AccountNicknameText.Text = _nickname ?? string.Empty;
        AccountNicknameText.Visibility = _nickname is null ? Visibility.Collapsed : Visibility.Visible;
        bool disabled = LauncherOnlineStatus.AccountsDisabled;
        bool waiting = !disabled && _pending && _nickname is not null;
        bool canAuthorize = !disabled && _pending && _authorizationPageReady;
        AccountWaitingText.Text = waiting ? _text("accountWaiting") : string.Empty;
        AccountWaitingText.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        string? statusText = disabled ? _text("accountIpDisabled") : _statusTextOverride ?? (_statusKey is null ? null : _text(_statusKey));
        AccountStatusText.Text = statusText ?? string.Empty;
        AccountStatusText.Visibility = statusText is null ? Visibility.Collapsed : Visibility.Visible;
        AccountExpiresText.Text = _expiresText ?? string.Empty;
        AccountExpiresText.Visibility = _expiresText is null || _nickname is null ? Visibility.Collapsed : Visibility.Visible;
        AuthorizationPageHint.Visibility = canAuthorize ? Visibility.Visible : Visibility.Collapsed;
        AccountDetails.Visibility = AccountLauncherAccentCard.Visibility = _nickname is null ? Visibility.Collapsed : Visibility.Visible;
        AccountPreferencesCard.Visibility = _nickname is null || !_accountPreferencesReady ? Visibility.Collapsed : Visibility.Visible;
        UsernameValue.Text = _username ?? string.Empty;
        UidValue.Text = _uid ?? string.Empty;
        RankValue.Text = _text("accountNoRank");
        AccountActionText.Text = _text(_nickname is not null ? "accountSignOut" : _pending ? "accountCancel" : "accountSignIn");
        AccountActionIcon.Glyph = _pending ? "\uE711" : _nickname is null ? "\uE774" : "\uE8AC";
        UpdateAccountPreferenceControls();
        AccountActionButton.IsEnabled = !disabled || _nickname is not null || _pending;
        OpenAuthorizationButton.IsEnabled = canAuthorize;
        OpenAuthorizationButton.Visibility = canAuthorize &&
            _selectedIndex == Array.IndexOf(_categories, AccountButton) ? Visibility.Visible : Visibility.Collapsed;
        AccountActionButton.Visibility = _selectedIndex == Array.IndexOf(_categories, AccountButton) ? Visibility.Visible : Visibility.Collapsed;
        AccountPreferencesHeading.Text = _text("accountPreferencesHeading");
        AccountColorLabel.Text = _text("accountPreferenceColor");
        AccountTitleLabel.Text = _text("accountPreferenceTitle");
        AutomationProperties.SetName(AccountTitleListView, AccountTitleLabel.Text);
        AccountPreferencesSaveButton.Content = _text("accountPreferenceSave");
        AccountTitleHint.Text = _text("accountPreferenceTitleHint");
        AccountBundlesLabel.Text = _text("accountBundlesHeading");
        AccountBundlesEmptyText.Text = _text("accountBundlesEmpty");
        AccountAvatar.ProfilePicture = _avatar;
        AccountAvatar.DisplayName = _nickname ?? string.Empty;
        AccountAvatar.Initials = AccountInitials;
        AutomationProperties.SetName(AccountActionButton, AccountActionText.Text);
    }
    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private void AccountActionButton_Click(object sender, RoutedEventArgs args)
    {
        if (_nickname is not null || _pending || !LauncherOnlineStatus.AccountsDisabled)
            AccountActionRequested?.Invoke(this, EventArgs.Empty);
    }
    private void OpenAuthorizationButton_Click(object sender, RoutedEventArgs args)
    {
        if (_pending && _authorizationPageReady && !LauncherOnlineStatus.AccountsDisabled)
            AuthorizationPageRequested?.Invoke(this, EventArgs.Empty);
    }
    private void UpdateSelectionVisuals()
    {
        _selectionStoryboard?.Stop();
        _selectionStoryboard = null;
        var accentBrush = (Brush)Resources["AccentStrongBrush"];
        for (var i = 0; i < _categories.Length; i++)
        {
            bool selected = i == (_selectedIndex >= 0 ? _selectedIndex : _lastCategoryIndex);
            _categories[i].Background = _highContrast && selected
                ? (Brush)Resources["SelectedCategoryBrush"]
                : (Brush)Resources["TransparentBrush"];
            _focusFrost.SetPinnedHighlight(_categories[i], selected);
            var foreground = (Brush)Resources[selected ? "SelectedCategoryTextBrush" : "CategoryTextBrush"];
            _categories[i].Foreground = foreground;
            _categoryIcons[i].Foreground = selected && !_highContrast ? accentBrush : foreground;
            _categoryTexts[i].Foreground = foreground;
            _categoryChevrons[i].Foreground = selected && !_highContrast ? accentBrush : foreground;
            _categoryChevrons[i].Opacity = selected ? 0.92 : 0.42;
            var marker = _categoryMarkers[i];
            float targetOpacity = selected ? 1f : 0f;
            try
            {
                var markerVisual = ElementCompositionPreview.GetElementVisual(marker);
                if (!_markerInitialized[i])
                {
                    _markerInitialized[i] = true;
                    markerVisual.Opacity = 0f;
                    marker.Opacity = 1;
                }
                if (_reduceMotion)
                {
                    markerVisual.StopAnimation("Opacity");
                    markerVisual.Opacity = targetOpacity;
                    continue;
                }

                if (Math.Abs(markerVisual.Opacity - targetOpacity) < 0.01f)
                    continue;

                var compositor = markerVisual.Compositor;
                var anim = compositor.CreateScalarKeyFrameAnimation();
                anim.InsertKeyFrame(0f, markerVisual.Opacity);
                anim.InsertKeyFrame(1f, targetOpacity, compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1.0f), new Vector2(0.30f, 1.0f)));
                anim.Duration = TimeSpan.FromMilliseconds(150);
                markerVisual.StartAnimation("Opacity", anim);
            }
            catch (Exception ex) when (ex is ObjectDisposedException or System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                marker.Opacity = targetOpacity;
            }
        }
    }
    private void FocusSelectedCategory()
    {
        if (!_isOpen || _isClosing)
            return;
        UpdateSelectionVisuals();
        if (_selectedIndex < 0)
            _categories[_lastCategoryIndex].Focus(FocusState.Programmatic);
        else if (FirstCategoryFocusStop(_selectedIndex) is { } first)
            FocusControl(first);
        else
            BackButton.Focus(FocusState.Programmatic);
    }

    private void Pane_PreviewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (!_isOpen || _isClosing || XamlRoot is not { } root)
            return;

        var focused = FocusManager.GetFocusedElement(root);
        var key = args.Key;
        if (_selectedIndex == Array.IndexOf(_categories, LaunchParamsButton) &&
            LaunchParamsControl.IsCapturingKeybind &&
            LaunchParamsControl.TryHandleCaptureKeyDown(args))
            return;
        // 「仓库」页是两级列表：ListView 自己处理 ↑↓ / Enter，「本页」处理 → 进入、← / Esc 返回。
        // 先问它一句，别让分类导航把方向键抢走（否则列表里按一下↓就跳到下一个分类）。
        if (_selectedIndex == Array.IndexOf(_categories, RepositoryButton) &&
            IsWithin(focused as DependencyObject, RepositoryManageControl) &&
            RepositoryManageControl.WantsKey(key))
            return;
        var openCombo = _appearanceFields.Concat(_generalAppearanceFields).OfType<ComboBox>()
            .Append(PortIntervalComboBox)
            .Append(AccountLauncherAccentComboBox).Append(AccountColorComboBox).Append(AccountTitleModeComboBox)
            .Append(ConnectionSettingsControl.OpenComboBox)
            .Append(LaunchParamsControl.OpenComboBox)
            .Append(AiIntegrationControl.OpenComboBox).FirstOrDefault(combo => combo?.IsDropDownOpen == true);
        bool repositoryMenuOpen = _selectedIndex >= 0 &&
            _selectedIndex == Array.IndexOf(_categories, SavesButton) &&
            RepositorySettingsControl.IsMenuOpen;
        if (repositoryMenuOpen || _themeRemovalMenu is not null)
            return;
        if (key == VirtualKey.Enter && focused is ToggleSwitch toggleSwitch)
        {
            args.Handled = true;
            if (toggleSwitch.IsEnabled && !args.KeyStatus.WasKeyDown)
                toggleSwitch.IsOn = !toggleSwitch.IsOn;
            return;
        }
        if (key is VirtualKey.Escape or VirtualKey.Back)
        {
            if (key == VirtualKey.Back && focused is TextBox)
                return;
            args.Handled = true;
            if (openCombo is not null)
            {
                openCombo.IsDropDownOpen = false;
                return;
            }
            NavigateBackOrDismiss();
            return;
        }
        var connectionField = ConnectionSettingsControl.FindField(focused);
        var field = FindAppearanceField(focused);
        var accountPreferenceField = FindAccountPreferenceField(focused);
        var category = Array.IndexOf(_categories, focused as Button);
        if (_selectedIndex < 0)
        {
            if (key == VirtualKey.Tab)
            {
                args.Handled = true;
                bool shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                    .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
                MoveTab(focused, null, shift);
                return;
            }
            if (key is VirtualKey.Up or VirtualKey.Down)
            {
                args.Handled = true;
                int current = category >= 0 ? category : _lastCategoryIndex;
                int next = Math.Clamp(current + (key == VirtualKey.Down ? 1 : -1), 0, _categories.Length - 1);
                _lastCategoryIndex = next;
                UpdateSelectionVisuals();
                FocusControl(_categories[next]);
                return;
            }
            if (key == VirtualKey.Enter && category >= 0)
            {
                args.Handled = true;
                OpenCategoryPage(category, focusDetail: true);
                return;
            }
            if (key == VirtualKey.Right && (category >= 0 || ReferenceEquals(focused, BackButton)))
            {
                args.Handled = true;
                OpenCategoryPage(category >= 0 ? category : _lastCategoryIndex, focusDetail: true);
                return;
            }
            return;
        }
        if (category >= 0 && (key is VirtualKey.Enter or VirtualKey.Space))
        {
            args.Handled = true;
            OpenCategoryPage(category, focusDetail: true);
            return;
        }
        if (field is Slider slider && (key is VirtualKey.Left or VirtualKey.Right) &&
            ReferenceEquals(slider, ThemeStatusBarScaleSlider))
            StartSliderRepeatSound(key);

        bool generalPage = _selectedIndex == Array.IndexOf(_categories, GeneralButton);
        bool widgetsPage = _selectedIndex == Array.IndexOf(_categories, WidgetsButton);
        bool repositoryPage = ReferenceEquals(_categories[_selectedIndex], SavesButton);
        bool updatesPage = _selectedIndex == Array.IndexOf(_categories, UpdatesButton);
        bool gameDirectoryPage = _selectedIndex == Array.IndexOf(_categories, GameDirectoryButton);
        bool launchParamsPage = _selectedIndex == Array.IndexOf(_categories, LaunchParamsButton);
        bool modsPage = _selectedIndex == Array.IndexOf(_categories, ModsButton);
        bool workshopPage = _selectedIndex == Array.IndexOf(_categories, WorkshopButton);
        bool pluginsPage = _selectedIndex == Array.IndexOf(_categories, PluginsButton);
        bool aboutPage = _selectedIndex == Array.IndexOf(_categories, AboutButton);
        if (repositoryPage && RepositorySettingsControl.IsMenuOpen)
            return; // The native popup owns arrows, Tab and Escape while open.
        var previewStops = GetSelectedPageFocusStops();
        var previewField = FindSettingsFocusStop(focused, previewStops);
        if (openCombo is not null)
            return;
        if (_selectedIndex >= 0 && ReferenceEquals(focused, BackButton) && (key is VirtualKey.Up or VirtualKey.Down))
        {
            args.Handled = true;
            return;
        }
        if (key == VirtualKey.Tab)
        {
            args.Handled = true;
            var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            MoveTab(focused, field ?? previewField ?? connectionField ?? accountPreferenceField, shift);
            return;
        }

        bool inConnection = _selectedIndex == Array.IndexOf(_categories, ConnectionButton) && connectionField is not null;
        if (inConnection && key is VirtualKey.Up or VirtualKey.Down && focused is not RadioButton)
        {
            args.Handled = true;
            if (ConnectionSettingsControl.FindAdjacent(connectionField!, key == VirtualKey.Down ? 1 : -1) is { } adjacentConnection)
                FocusControl(adjacentConnection);
            return;
        }
        if (_selectedIndex == Array.IndexOf(_categories, AccountButton) && accountPreferenceField is not null &&
            key is VirtualKey.Up or VirtualKey.Down)
        {
            int direction = key == VirtualKey.Down ? 1 : -1;
            if (ReferenceEquals(accountPreferenceField, AccountTitleListView) && focused is ListViewItem rankItem)
            {
                int index = AccountTitleListView.IndexFromContainer(rankItem);
                if (index >= 0 && index + direction >= 0 && index + direction < AccountTitleListView.Items.Count)
                    return; // Let the native multi-select list move between tag choices.
            }
            args.Handled = true;
            if (FindAdjacentAccountPreference(accountPreferenceField, direction) is { } adjacentAccount)
                FocusControl(adjacentAccount);
            return;
        }

        if (previewField is not null)
        {
            if (key is VirtualKey.Up or VirtualKey.Down)
            {
                args.Handled = true;
                int direction = key == VirtualKey.Down ? 1 : -1;
                int target = Array.IndexOf(previewStops, previewField) + direction;
                var sameRow = repositoryPage ? RepositorySettingsControl.FindHorizontalStop(previewField, direction)
                    : generalPage ? FindGeneralHorizontalStop(previewField, direction)
                    : updatesPage ? FindUpdateHorizontalStop(previewField, direction)
                    : launchParamsPage ? LaunchParamsControl.FindHorizontalStop(previewField, direction)
                    : aboutPage ? FindAboutHorizontalStop(previewField, direction)
                    : null;
                if (target >= 0 && target < previewStops.Length && ReferenceEquals(previewStops[target], sameRow))
                    target += direction;
                FocusControl(target >= 0 && target < previewStops.Length ? previewStops[target] : _categories[_selectedIndex]);
                return;
            }
            if (key is VirtualKey.Left or VirtualKey.Right)
            {
                if (previewField is TextBox or NumberBox or Slider)
                    return;
                args.Handled = true;
                int direction = key == VirtualKey.Right ? 1 : -1;
                var next = repositoryPage ? RepositorySettingsControl.FindHorizontalStop(previewField, direction)
                    : workshopPage ? WorkshopControl.FindHorizontalStop(previewField, direction)
                    : generalPage ? FindGeneralHorizontalStop(previewField, direction)
                    : updatesPage ? FindUpdateHorizontalStop(previewField, direction)
                    : launchParamsPage ? LaunchParamsControl.FindHorizontalStop(previewField, direction)
                    : aboutPage ? FindAboutHorizontalStop(previewField, direction)
                    : null;
                if (next is not null || direction < 0)
                    FocusControl(next ?? _categories[_selectedIndex]);
                return;
            }
            return; // Enter and Space continue to the focused native control.
        }

        if (key is VirtualKey.Up or VirtualKey.Down)
        {
            var direction = key == VirtualKey.Down ? 1 : -1;
            if (ReferenceEquals(accountPreferenceField, AccountTitleListView) && focused is ListViewItem rankItem)
            {
                var index = AccountTitleListView.IndexFromContainer(rankItem);
                if (index >= 0 && index + direction >= 0 && index + direction < AccountTitleListView.Items.Count)
                    return; // Let the native multi-select list move between tag choices.
            }
            args.Handled = true;
            if (field is not null && !IsAccountPreferenceField(field))
            {
                if (FindAdjacentField(field, direction) is { } adjacent)
                    FocusControl(adjacent);
            }
            else
            {
                int current = category >= 0 ? category : _selectedIndex;
                int target = (current + direction + _categories.Length) % _categories.Length;
                SelectCategory(target);
                FocusControl(_categories[target]);
            }
            return;
        }
        if (key == VirtualKey.Enter && field is ComboBox selectedCombo)
        {
            args.Handled = true;
            selectedCombo.IsDropDownOpen = true;
            return;
        }
        if (key == VirtualKey.Enter && connectionField is ComboBox routeCombo)
        {
            args.Handled = true;
            routeCombo.IsDropDownOpen = true;
            return;
        }
        if (key == VirtualKey.Right && category >= 0)
        {
            args.Handled = true;
            OpenCategoryPage(category, focusDetail: true);
            return;
        }
        if (key == VirtualKey.Left && ReferenceEquals(focused, BackButton))
        {
            args.Handled = true;
            ReturnToNavigation();
            return;
        }
        if (key == VirtualKey.Left && field is Slider)
            return;
        if (key == VirtualKey.Left && !ReferenceEquals(field, UiScaleNumberBox))
        {
            bool fromConnection = connectionField is not null && focused is not TextBox && focused is not RadioButton;
            bool fromDetail = field is not null || fromConnection || ReferenceEquals(focused, AccountActionButton)
                || UpdateFocusStops().Contains(focused as Control);
            if (category >= 0)
            {
                args.Handled = true;
                return;
            }
            if (fromDetail)
            {
                args.Handled = true;
                FocusControl(_categories[_selectedIndex]);
            }
            return;
        }
    }

    private Control? FindAppearanceField(object? focused)
    {
        for (var element = focused as DependencyObject; element is not null && !ReferenceEquals(element, this); element = VisualTreeHelper.GetParent(element))
            if (element is Control control && (_appearanceFields.Contains(control) || IsAccountPreferenceField(control)))
                return control;
        return null;
    }

    private Control? FindAccountPreferenceField(object? focused)
    {
        for (var element = focused as DependencyObject; element is not null && !ReferenceEquals(element, this); element = VisualTreeHelper.GetParent(element))
            if (element is Control control && IsAccountPreferenceField(control))
                return control;
        return null;
    }

    private bool IsAccountPreferenceField(Control control) =>
        ReferenceEquals(control, AccountLauncherAccentComboBox) || ReferenceEquals(control, AccountColorComboBox) ||
        ReferenceEquals(control, AccountTitleModeComboBox) || ReferenceEquals(control, AccountTitleListView) ||
        ReferenceEquals(control, AccountPreferencesSaveButton) || ReferenceEquals(control, OpenAuthorizationButton) ||
        ReferenceEquals(control, AccountActionButton) || ReferenceEquals(control, StarScoutAdviceButton) ||
        ReferenceEquals(control, StarScoutTelemetryToggle);

    private Control[] AccountPreferenceStops()
    {
        var stops = new List<Control>();
        if (AccountLauncherAccentCard.Visibility == Visibility.Visible)
            stops.Add(AccountLauncherAccentComboBox);
        if (_accountPreferencesReady && AccountPreferencesCard.Visibility == Visibility.Visible)
            stops.AddRange([AccountColorComboBox, AccountTitleModeComboBox, AccountTitleListView, AccountPreferencesSaveButton]);
        stops.AddRange([OpenAuthorizationButton, AccountActionButton, StarScoutAdviceButton, StarScoutTelemetryToggle]);
        return stops.Where(control => control.Visibility == Visibility.Visible && control.IsEnabled).ToArray();
    }

    private Control? FindAdjacentAccountPreference(Control field, int direction)
    {
        var stops = AccountPreferenceStops();
        int next = Array.IndexOf(stops, field) + direction;
        return next >= 0 && next < stops.Length ? stops[next] : null;
    }

    private Control? FindAdjacentField(Control field, int direction)
    {
        for (int i = Array.IndexOf(_appearanceFields, field) + direction; i >= 0 && i < _appearanceFields.Length; i += direction)
            if (_appearanceFields[i].IsEnabled)
                return _appearanceFields[i];
        return null;
    }

    private static bool IsWithin(DependencyObject? element, DependencyObject ancestor)
    {
        for (; element is not null; element = VisualTreeHelper.GetParent(element))
            if (ReferenceEquals(element, ancestor))
                return true;
        return false;
    }

    private void FocusControl(Control control)
    {
        if (control.Focus(FocusState.Keyboard))
            control.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = !_reduceMotion });
    }

    private Control[] GetSelectedPageFocusStops()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _categories.Length)
            return Array.Empty<Control>();

        Control[] stops = ReferenceEquals(_categories[_selectedIndex], GeneralButton) ? GeneralSettingsFocusStops()
            : ReferenceEquals(_categories[_selectedIndex], SavesButton) ? RepositorySettingsControl.FocusStops()
            : ReferenceEquals(_categories[_selectedIndex], RepositoryButton) ? RepositoryManageControl.FocusStops()
            : ReferenceEquals(_categories[_selectedIndex], PrecompileButton) ? PrecompileControl.FocusStops()
            : ReferenceEquals(_categories[_selectedIndex], PersonalizationButton) ? _appearanceFields.ToArray()
            : ReferenceEquals(_categories[_selectedIndex], WidgetsButton) ? WidgetsFocusStops()
            : ReferenceEquals(_categories[_selectedIndex], ConnectionButton) ? ConnectionFocusStops()
            : ReferenceEquals(_categories[_selectedIndex], NotificationsButton) ? NotificationStops()
            : ReferenceEquals(_categories[_selectedIndex], AccountButton) ? AccountPreferenceStops()
            : ReferenceEquals(_categories[_selectedIndex], UpdatesButton) ? UpdateFocusStops()
            : ReferenceEquals(_categories[_selectedIndex], GameDirectoryButton) ? GameDirectoryControl.FocusStops()
            : ReferenceEquals(_categories[_selectedIndex], LaunchParamsButton) ? LaunchParamsControl.FocusStops()
            : ReferenceEquals(_categories[_selectedIndex], ModsButton) ? ModsControl.FocusStops()
            : ReferenceEquals(_categories[_selectedIndex], WorkshopButton) ? WorkshopControl.FocusStops()
            : ReferenceEquals(_categories[_selectedIndex], PluginsButton) ? PluginsControl.FocusStops()
            : ReferenceEquals(_categories[_selectedIndex], AiIntegrationButton) ? AiIntegrationControl.FocusStops()
            : ReferenceEquals(_categories[_selectedIndex], AboutButton) ? AboutFocusStops()
            : Array.Empty<Control>();
        return stops.Where(control => control.Visibility == Visibility.Visible && control.IsEnabled).ToArray();
    }

    private void MoveTab(object? focused, Control? field, bool shift)
    {
        var stops = new List<Control> { BackButton };
        stops.AddRange(_categories.Where(control => control.Visibility == Visibility.Visible && control.IsEnabled));
        stops.AddRange(GetSelectedPageFocusStops()
            .Where(control => control.Visibility == Visibility.Visible && control.IsEnabled));

        int index = stops.IndexOf(field ?? focused as Control ?? BackButton);
        // 焦点落在仓库列表的某一行上时，行本身不是一个焦点站：按它所在的列表算。
        if (index < 0 && focused is DependencyObject node)
            index = stops.FindIndex(stop => IsWithin(node, stop));
        int next = (index + (shift ? -1 : 1) + stops.Count) % stops.Count;
        int categoryIndex = Array.IndexOf(_categories, stops[next] as Button);
        if (_selectedIndex < 0 && categoryIndex >= 0)
        {
            _lastCategoryIndex = categoryIndex;
            UpdateSelectionVisuals();
        }
        FocusControl(stops[next]);
    }
    private void Backdrop_Tapped(object sender, TappedRoutedEventArgs args)
    {
        if (!ReferenceEquals(args.OriginalSource, Backdrop))
            return;
        BackNavigationRequested?.Invoke(this, EventArgs.Empty);
        if (_selectedIndex >= 0)
            ReturnToNavigationWithoutSound();
        else
            RequestDismiss();
    }

    private void ThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args) { if (_appearanceReady && GetTag(ThemeComboBox) is string tag && Enum.TryParse<AppearanceTheme>(tag, true, out var value)) Commit(_appearance with { Theme = value }); }
    private void ThemeColorComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_appearanceReady || sender is not ComboBox { SelectedValue: string id })
            return;
        Commit(_appearance with { LauncherAccentId = string.IsNullOrEmpty(id) ? null : id });
    }
    private void WindowStyleComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args) { if (_appearanceReady && GetTag(WindowStyleComboBox) is string tag && Enum.TryParse<AppearanceWindowStyle>(tag, true, out var value)) Commit(_appearance with { WindowStyle = value }); }
    private void MaterialComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args) { if (_appearanceReady && GetTag(MaterialComboBox) is string tag && Enum.TryParse<AppearanceMaterial>(tag, true, out var value)) Commit(_appearance with { Material = value }); }
    private void MotionEffectsComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_appearanceReady && GetTag(MotionEffectsComboBox) is string tag &&
            Enum.TryParse<AppearanceMotionEffects>(tag, true, out var value))
            Commit(_appearance with { MotionEffects = value });
    }
    private void WindowRatioComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_appearanceReady && GetTag(WindowRatioComboBox) is string tag && Enum.TryParse<AppearanceAspectRatio>(tag, out var ratio))
            Commit(_appearance with { WindowRatio = ratio });
    }
    private void UiScaleModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_appearanceReady || GetTag(UiScaleModeComboBox) is not { } mode)
            return;

        var scaleMode = mode switch
        {
            "Adaptive" => AppearanceScaleMode.Adaptive,
            "Custom" => AppearanceScaleMode.Custom,
            _ => AppearanceScaleMode.System
        };
        int? scale = scaleMode == AppearanceScaleMode.Custom
            ? double.IsFinite(UiScaleNumberBox.Value) ? ReadScale(UiScaleNumberBox.Value) : 100
            : null;
        Commit(_appearance with { UiScale = scale, ScaleMode = scaleMode });
    }
    private void UiScaleNumberBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!_appearanceReady || _appearance.ScaleMode != AppearanceScaleMode.Custom || _appearance.UiScale is not int current)
            return;

        int scale = double.IsFinite(args.NewValue) ? ReadScale(args.NewValue) : current;
        if (sender.Value != scale)
        {
            _appearanceReady = false;
            sender.Value = scale;
            _appearanceReady = true;
        }
        Commit(_appearance with { UiScale = scale });
    }
    private static int ReadScale(double value) => (int)Math.Round(Math.Clamp(value,
        LauncherAppearanceSettings.MinimumUiScale, LauncherAppearanceSettings.MaximumUiScale), MidpointRounding.AwayFromZero);
    private static string? GetTag(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag as string;
    private void Commit(LauncherAppearanceSettings settings)
    {
        if (settings == _appearance)
            return;
        _appearance = settings;
        AppearanceChanged?.Invoke(this, settings);
    }

    private void RequestDismiss()
    {
        if (!_isOpen || _isClosing)
            return;
        StopSliderRepeatSound();
        _pageStoryboard?.Stop();
        _pageStoryboard = null;
        _pageTransitionGeneration++;
        ResetDetailComposition();
        _isClosing = true;
        // 先取消自检，等抽屉滑出后再折叠子页，避免动画中途露出空白底板。
        AiIntegrationControl.Deactivate();
        Animate(false, ++_animationGeneration);
    }
    private void Animate(bool opening, int generation)
    {
        // Stop 会还原基础值，反向开合前先记录当前进度。
        double progress = Math.Clamp(Backdrop.Opacity, 0, 1);
        _activeStoryboard?.Stop();
        _activeStoryboard = null;
        Backdrop.Opacity = progress;
        LogBackdropState(opening ? "打开动画开始" : "返回主界面动画开始", opening, generation);
        double closedDrawerOffset = -(PaneWidth + (DetailPane.Visibility == Visibility.Visible ? DetailWidth : 0));
        if (opening) EnsureHomeBlur();
        double target = opening ? 1 : 0;
        double durationMs = (opening ? 250 : 240) * Math.Abs(target - progress);
        DrawerTranslation.X = closedDrawerOffset * (1 - progress);
        if (_reduceMotion || durationMs < 1)
        {
            OverlayRoot.Opacity = 1;
            Backdrop.Opacity = opening ? 1 : 0;
            PaneTranslation.X = 0;
            PageTranslation.X = 0;
            DrawerTranslation.X = opening ? 0 : closedDrawerOffset;
            CompleteAnimation(opening, generation);
            return;
        }
        var storyboard = new Storyboard();
        // 位移和压暗共享时长、曲线；合成器从压暗进度派生模糊强度与裁剪边界。
        AddSpline(DrawerTranslation, nameof(TranslateTransform.X), DrawerTranslation.X, opening ? 0 : closedDrawerOffset);
        AddSpline(Backdrop, nameof(UIElement.Opacity), progress, target);
        storyboard.Completed += (_, _) => CompleteAnimation(opening, generation);
        _activeStoryboard = storyboard;
        storyboard.Begin();

        void AddSpline(DependencyObject target, string property, double from, double to)
        {
            var anim = new DoubleAnimationUsingKeyFrames { };
            anim.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = from });
            anim.KeyFrames.Add(new SplineDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(durationMs)),
                Value = to,
                KeySpline = new KeySpline
                {
                    ControlPoint1 = opening ? new(0.16, 1.0) : new(0.40, 0.0),
                    ControlPoint2 = opening ? new(0.30, 1.0) : new(0.20, 1.0)
                }
            });
            Storyboard.SetTarget(anim, target);
            Storyboard.SetTargetProperty(anim, property);
            storyboard.Children.Add(anim);
        }
    }
    private void CompleteAnimation(bool opening, int generation)
    {
        if (generation != _animationGeneration) return;
        _activeStoryboard?.Stop();
        _activeStoryboard = null;
        if (opening)
        {
            DrawerTranslation.X = 0;
            PaneTranslation.X = 0;
            OverlayRoot.Opacity = 1;
            Backdrop.Opacity = 1;
            // 内容可能还没填：动画路径下第二段早已跑完，直接给焦点；
            // 减少动画路径下 Animate 是同步走到这里的，必须把填充和焦点一起
            // 交给队列，否则「先可见再填内容」就退化回在 Open() 里同步填充。
            if (_openContentGeneration == generation)
            {
                FocusSelectedCategory();
                return;
            }
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
            {
                if (generation != _animationGeneration || !_isOpen || _isClosing)
                    return;
                ApplyOpenContent(generation);
                FocusSelectedCategory();
            });
            return;
        }
        // 收尾：实色遮罩归零。不摘画刷：AcrylicBrush 摘掉再挂回来，重开瞬间要重新生成合成层，正是那一下闪的来处。
        // 毛玻璃的两层（左侧抽屉 / 二级页底板）在这里只是被折叠，全程没有参与过 alpha 动画。
        PaneTranslation.X = 0;
        PageTranslation.X = 0;
        DetailHost.Visibility = Visibility.Collapsed;
        DetailPane.Visibility = Visibility.Collapsed;
        AiIntegrationControl.Visibility = Visibility.Collapsed;
        DrawerTranslation.X = -PaneWidth;
        Backdrop.Opacity = 0;
        OverlayRoot.Opacity = 1;
        Visibility = Visibility.Collapsed;
        LogBackdropState("返回主界面收尾（折叠）", opening: false, generation);
        _isOpen = false;
        _isClosing = false;
        var completion = _pendingDismissal;
        _pendingDismissal = null;
        try
        {
            Dismissed?.Invoke(this, EventArgs.Empty);
            if (generation == _animationGeneration && !_isOpen &&
                _returnFocus is { IsLoaded: true, IsTabStop: true, IsEnabled: true, Visibility: Visibility.Visible })
                _returnFocus.Focus(FocusState.Programmatic);
        }
        finally
        {
            completion?.TrySetResult(generation == _animationGeneration && !_isOpen);
        }
    }

    /// <summary>
    /// 返回主界面时背景会不会闪，取决于「谁在做 alpha 动画」。这行日志就是那份证据：
    /// 遮罩是不是实色、它现在的不透明度、两个毛玻璃层的 opacity 有没有被动画碰过。
    /// </summary>
    private void LogBackdropState(string stage, bool opening, int generation) =>
        LauncherLog.Write("backdrop",
            $"settings {stage}: opening={opening} gen={generation} " +
            $"overlayOpacity={OverlayRoot.Opacity:0.###} scrimOpacity={Backdrop.Opacity:0.###} " +
            $"scrimBrush={LauncherPaneDiagnostics.DescribeBrush(Backdrop.Background)} " +
            $"paneBrush={LauncherPaneDiagnostics.DescribeBrush(NavigationSurface.Background)} paneOpacity={PaneSurface.Opacity:0.###} " +
            $"detailBrush={LauncherPaneDiagnostics.DescribeBrush(DetailPane.Background)} detailOpacity={DetailPane.Opacity:0.###} " +
            $"detailVisibility={DetailPane.Visibility}");

    /// <summary>
    /// 收尾时实色遮罩的画刷被摘掉了（不留半透明残值），重新打开要把它装回遮罩层。
    /// 画刷本身的颜色由 <see cref="ApplyMotionEffects"/> 按材质的等效实色算好，这里不重算。
    /// </summary>
    private void RestoreBackdropBrush()
    {
        if (Backdrop.Background is null)
            ApplyMotionEffects(_appearance.MotionEffects, _highContrast);
    }
    private double PaneWidth => PaneSurface.Width > 0 ? PaneSurface.Width : NavigationPaneWidth;
    private double DetailWidth => DetailPane.Width > 0 ? DetailPane.Width : 680;
    private const double NavigationPaneWidth = 264;

    /// <summary>
    /// 详情页宽度上限。超过这个宽度就"紧挨一级栏右侧显示"，右边留窗口底色 ——
    /// 卡片拉得太宽，一行文字会跑到很难扫读的长度。
    /// </summary>
    private const double MaxDetailPaneWidth = 1280;
}
