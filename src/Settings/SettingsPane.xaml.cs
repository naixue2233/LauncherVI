using System.Linq;
using LauncherVI.Engine;
using LauncherVI.Updates;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.System;
using Windows.UI;

namespace LauncherVI;

public sealed partial class SettingsPane : UserControl
{
    /// <summary>转交插件宿主给「插件」页。</summary>
    internal void AttachPluginHost(LauncherPluginHost host) => PluginsControl.AttachHost(host);

    /// <summary>把「插件」页的状态变化冒泡给主窗口。</summary>
    internal event EventHandler? PluginsChanged
    {
        add => PluginsControl.PluginsChanged += value;
        remove => PluginsControl.PluginsChanged -= value;
    }

    /// <summary>「插件」页的音效请求，由主窗口统一播。</summary>
    internal event EventHandler<string>? PluginsSoundRequested
    {
        add => PluginsControl.SoundRequested += value;
        remove => PluginsControl.SoundRequested -= value;
    }

    private bool _highContrast;
    private bool _accountPreferencesReady;
    private bool _accountPreferenceBusy;
    private bool _accountPreferenceLoadPending;
    private readonly LauncherFocusFrost _focusFrost = new();
    private readonly Button[] _categories;
    private readonly Border[] _categoryMarkers;
    private readonly FontIcon[] _categoryIcons;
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
    private bool _pageTransitioning;
    private bool _focusDetailAfterTransition;
    private bool _appearanceReady;
    private int _animationGeneration;
    // 最近一次应用静态文案时使用的词表。文案只在首次打开或词表变化（语言切换）时重设，
    // 后续 Open() 跳过这几百次属性赋值。用委托相等比较而不是引用比较：MainWindow 传进来的
    // 是 `_text.Get` 方法组，每次转换都会新建委托实例，但 Equals 比较的是目标对象 + 方法。
    private Func<string, string>? _categoryTextSource;
    // 已经执行过内容填充的打开代次，避免延后队列与动画完成回调重复填充。
    private int _openContentGeneration = -1;
    private int _selectedIndex = -1;
    private int _lastCategoryIndex;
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

    public SettingsPane()
    {
        InitializeComponent();
        DashboardCardsSettingsControl.OptionsChanged += (_, args) => DashboardCardsChanged?.Invoke(this, args);
        ThemeStoreControl.PackInstalled += () => ThemePackStoreInstalled?.Invoke(this, EventArgs.Empty);
        ThemeStoreControl.SetActiveRequested += ThemeStoreSetActiveRequested;
        // 「仓库」页的卸载 / 切换版本与「前往选择仓库」都从这里转给外壳：
        // 首页按钮的状态由外壳按真实登记重算，设置页不自己去改按钮。
        RepositoryManageControl.RepositoryStateChanged += (_, _) => RepositoryStateChanged?.Invoke(this, EventArgs.Empty);
        RepositoryManageControl.RepositoryPickerRequested += (_, _) => RepositoryPickerRequested?.Invoke(this, EventArgs.Empty);
        // 「仓库」页自己那层两级列表（仓库 ⇄ 版本）也要出声：退回报表 = 返回（back），
        // 进版本列表 = 按下（selected）。复用本页已有的两个事件，不另开一套播放路径。
        RepositoryManageControl.BackRequested += (_, _) => BackNavigationRequested?.Invoke(this, EventArgs.Empty);
        RepositoryManageControl.ForwardRequested += (_, _) => EnterLevelSoundRequested?.Invoke(this, EventArgs.Empty);
        // 「更新」面板只发出意图，真正的检查 / 安装仍由外壳执行；事件名与外壳订阅保持不变。
        UpdateControl.CheckRequested += (_, _) => UpdateCheckRequested?.Invoke(this, EventArgs.Empty);
        UpdateControl.InstallRequested += (_, _) => UpdateInstallRequested?.Invoke(this, EventArgs.Empty);
        // Order mirrors the visual order in SettingsPane.xaml, grouped as
        // basics / game / look, and matches LauncherAppearanceSettings.SettingsRailPageOrder
        // so the Up/Down and Tab order never disagrees with what the user sees.
        // 「仓库」分类已移除（仓库选择由主页的仓库按钮负责）；「更新」保留，排在「关于」上方。
        _categories = [GeneralButton, AccountButton, PersonalizationButton, ConnectionButton,
            GameDirectoryButton, LaunchParamsButton, SavesButton, RepositoryButton, PrecompileButton, UpdatesButton,
            PluginsButton, AboutButton];
        _categoryMarkers = [GeneralMarker, AccountMarker, PersonalizationMarker, ConnectionMarker,
            GameDirectoryMarker, LaunchParamsMarker, SavesMarker, RepositoryMarker, PrecompileMarker, UpdatesMarker,
            PluginsMarker, AboutMarker];
        _categoryIcons = [GeneralIcon, AccountIcon, PersonalizationIcon, ConnectionIcon,
            GameDirectoryIcon, LaunchParamsIcon, SavesIcon, RepositoryIcon, PrecompileIcon, UpdatesIcon,
            PluginsIcon, AboutIcon];
        _categoryTexts = [GeneralText, AccountText, PersonalizationText, ConnectionText,
            GameDirectoryText, LaunchParamsText, SavesText, RepositoryText, PrecompileText, UpdatesText,
            PluginsText, AboutText];
        _categoryChevrons = [GeneralChevron, AccountChevron, PersonalizationChevron, ConnectionChevron,
            GameDirectoryChevron, LaunchParamsChevron, SavesChevron, RepositoryChevron, PrecompileChevron, UpdatesChevron,
            PluginsChevron, AboutChevron];
        foreach (var button in _categories)
            _focusFrost.Attach(button);
        _focusFrost.Attach(BackButton);
        _focusFrost.Attach(AccountActionButton);
        _focusFrost.Attach(OpenAuthorizationButton, isPrimaryAccent: true);
        _focusFrost.Attach(AccountPreferencesSaveButton);
        _focusFrost.Attach(PortCheckNowButton);
        _focusFrost.Attach(PortUpdateAllButton, isPrimaryAccent: true);
        _focusFrost.Attach(ThemePackPreviewIntroButton);
        _focusFrost.Attach(ThemePackPreviewLoadingButton);
        _focusFrost.Attach(ThemePackInstallButton);
        _focusFrost.Attach(ThemePackRemoveButton);
        // 个性化页的控件与卡片顺序必须和 SettingsPane.xaml 一致：
        // 主题色 → 外观模式 → 窗口风格 → 动态效果 → 材质 → UI 音效 → 主题包 → 界面缩放。
        // Up/Down 与 Tab 都直接读这两个数组，任何一处顺序变化都要同步另一处。
        _appearanceFields = [ThemeColorComboBox, ThemeComboBox, WindowStyleComboBox, MotionEffectsComboBox, MaterialComboBox, ThemeKeySoundComboBox,
            ActiveThemePackComboBox, ThemeIntroToggle, ThemeColorOverrideToggle, ThemeLoadingToggle,
            ThemePackPreviewIntroButton, ThemePackPreviewLoadingButton, ThemePackInstallButton, ThemePackRemoveButton,
            ThemeStatusBarScaleSlider, UiScaleModeComboBox, UiScaleNumberBox];
        _appearanceCards = [ThemeColorCard, ThemeCard, WindowStyleCard, MotionEffectsCard, MaterialCard, ThemeSoundCard, ThemePacksCard, ScaleCard];
        // 左侧快捷栏与窗口比例已移到通用页，这里只保留圆角与弹出层检测需要的引用。
        // 端口更新的控件也在通用页，一并纳入 Tab 顺序与圆角处理。
        // 顺序与 GeneralSettingsContent 的视觉顺序一致：语言 → 快捷栏 → 窗口比例 → 端口更新。
        _generalAppearanceFields = [LanguageSelector, WindowRatioComboBox, SettingsRailToggle,
            RailGeneralCheckBox, RailAccountCheckBox, RailConnectionCheckBox, RailGameDirectoryCheckBox,
            RailLaunchParamsCheckBox, RailSavesCheckBox, RailPrecompileCheckBox,
            RailPersonalizationCheckBox, RailAboutCheckBox,
            PortAutoCheckToggle, PortAutoApplyToggle, PortIntervalComboBox, PortCheckNowButton, PortUpdateAllButton];
        _generalAppearanceCards = [LanguageCard, SettingsRailCard, WindowRatioCard, PortUpdateOptionsCard, PortUpdateListCard];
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
        AboutVersionValue.Text = LauncherBuildInfo.DisplayVersion;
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
    public event EventHandler? AuthorizationPageRequested;
    public event EventHandler? UpdateCheckRequested;
    public event EventHandler? UpdateInstallRequested;
    public event EventHandler<LauncherDashboardCardsChangedEventArgs>? DashboardCardsChanged;
    internal event EventHandler<LauncherAppearanceSettings>? AppearanceChanged;

    /// <summary>「仓库」页卸载 / 切换版本之后：首页按钮与仓库选择要跟着重算。</summary>
    internal event EventHandler? RepositoryStateChanged;

    /// <summary>「仓库」页空状态里的「前往选择仓库」：外壳收起本面板并打开首页仓库面板。</summary>
    internal event EventHandler? RepositoryPickerRequested;
    public bool IsOpen => _isOpen;

    private LauncherDanmakuStyle? _accountDanmakuStyle;
    private (LauncherAppearanceSettings Settings, LauncherPalette Palette, LauncherText Text, bool HighContrast, bool SignedIn, LauncherDanmakuStyle? Style)? _pendingAppearance;
    private bool _appearanceFlushQueued;

    internal void SetAccountDanmakuStyle(LauncherDanmakuStyle? style)
    {
        _accountDanmakuStyle = style;
        UpdateAccountDanmakuStyle();
    }

    private readonly SolidColorBrush _backdropSpeedTint = new();
    private readonly SolidColorBrush _detailSpeedTint = new();
    private readonly SolidColorBrush _navigationSpeedTint = new();

    /// <summary>
    /// 「完整」把设置面板三层面板还原成毛玻璃；「极速」换成等效的半透明实色压暗。
    /// 高对比度下毛玻璃本来就该退化成纯色，按完整档处理即可。
    /// </summary>
    private void ApplyMotionEffects(AppearanceMotionEffects effects, bool highContrast)
    {
        bool full = effects == AppearanceMotionEffects.Full || highContrast;
        // 遮罩层保持半透明压暗（``背景继续保持半透明压暗``），只有抽屉本身要不透明。
        ApplyPaneTint(Backdrop, BackdropAcrylic, _backdropSpeedTint, full, opaque: false);
        ApplyPaneTint(DetailPane, DetailPaneAcrylic, _detailSpeedTint, full, opaque: true);
        ApplyPaneTint(NavigationSurface, PaneAcrylic, _navigationSpeedTint, full, opaque: true);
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
        ConnectionSettingsControl.ApplyLocalization(text);
        GameDirectoryControl.ApplyLocalization(text);
        LaunchParamsControl.ApplyLocalization(text);
        PrecompileControl.ApplyLocalization(text);
        ThemeStoreControl.ApplyLocalization(text);
        UpdateControl.ApplyLocalization(text);
        PluginsControl.ApplyLocalization(text);
        // 主题包状态栏的占位文案可能在本地化之前就写进 UI，这里补翻一次（否则会露出 key）。
        if (ThemePackStatus.Tag is string themeStatusKey && themeStatusKey.Length > 0)
            ThemePackStatus.Text = text.Get(themeStatusKey);
        ApplyPortUpdateLocalization();
        SetPaletteResources(palette, highContrast);
        ApplyConnectionPalette();
        ApplyPortUpdatePalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentSoftBrush"], (Brush)Resources["OnAccentSoftBrush"]);
        GameDirectoryControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        LaunchParamsControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        PrecompileControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        UpdateControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        PluginsControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        RepositorySettingsControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TitleBrush"], (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"], (Brush)Resources["OnAccentSoftBrush"]);
        // 仓库管理页：卡片 / 描边 / 正文 / 次要文字 / 强调 / 强调淡底，与「目录」「预编译」同一套入参。
        RepositoryManageControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        DashboardCardsSettingsControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TitleBrush"], (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        ThemeStoreControl.ApplyPalette((Brush)Resources["CardBrush"], (Brush)Resources["LineBrush"],
            (Brush)Resources["TextBrush"], (Brush)Resources["MutedBrush"],
            (Brush)Resources["AccentStrongBrush"], (Brush)Resources["AccentSoftBrush"]);
        ApplyRoundedSettings();
        RepositoryManageControl.ApplyCornerStyle(LauncherDialogTheme.RoundedFromResources());
        // 设置面板三层：完整档保留毛玻璃（TintColor 跟随调色板），极速档换成等效半透明实色。
        // 两种档位的着色值都从调色板算，切换档位只需要换画笔，不必重算颜色。
        Color backdropTint = highContrast
            ? palette.Background
            : WithAlpha(LauncherPalette.Mix(palette.Background, palette.Surface, 0.34), 210);
        Color paneTint = highContrast
            ? palette.Surface
            : WithAlpha(LauncherPalette.Mix(palette.Surface, palette.Background, 0.08), 247);
        Color detailTint = highContrast
            ? palette.Background
            : WithAlpha(LauncherPalette.Mix(palette.Background, palette.Surface, palette.IsDark ? 0.25 : 0.65), 247);
        BackdropAcrylic.TintColor = backdropTint;
        PaneAcrylic.TintColor = paneTint;
        DetailPaneAcrylic.TintColor = detailTint;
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

    internal void SetAccountDetails(string? nickname, string? username, string? uid, ImageSource? avatar, bool pending, bool canEditPreferences, string? statusKey)
    {
        var previousNickname = _nickname;
        _nickname = Clean(nickname); _username = Clean(username); _uid = Clean(uid); _avatar = avatar;
        if (previousNickname is not null && _nickname is null) AccountPreferencesSignOutRequested?.Invoke(this, EventArgs.Empty);
        _pending = pending; _statusKey = Clean(statusKey); RefreshAccountContent();
        if (canEditPreferences && _nickname is not null && !_accountPreferencesReady && !_accountPreferenceLoadPending)
        {
            _accountPreferenceLoadPending = true;
            AccountPreferencesLoadRequested?.Invoke(this, EventArgs.Empty);
        }
        if (_nickname is null)
        {
            _accountPreferences = null;
            _accountPreferencesReady = _accountPreferenceLoadPending = _accountPreferenceBusy = false;
            AccountPreferencesCard.Visibility = AccountBundlesSection.Visibility = Visibility.Collapsed;
            AccountBundleItems.ItemsSource = null;
            AccountTitleListView.ItemsSource = null;
            UpdateAccountDanmakuStyle();
        }
    }

    internal void SetWornRankBadges(LauncherRankBadgeData[] badges)
    {
        AccountRankBadges.ItemsSource = badges;
        AccountRankBadges.Visibility = badges.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RankValue.Visibility = badges.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    internal void SetAccountPreferences(LauncherAccountPreferencesResponse? result, string? status = null)
    {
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
            var titleOptions = LauncherRankBadgeData.Create(result.RankTags, _text, result.Preferences.Color, _highContrast, _reduceMotion);
            AccountTitleListView.ItemsSource = titleOptions;
            AccountColorComboBox.SelectedValue = result.Preferences.Color;
            string mode = result.Preferences.RankTags is null ? "auto" : result.Preferences.RankTags.Length == 0 ? "none" : "custom";
            AccountTitleModeComboBox.SelectedValue = mode;
            AccountTitleListView.SelectedItems.Clear();
            if (result.Preferences.RankTags is { Length: > 0 } selectedRanks)
                foreach (var option in titleOptions.Where(option => selectedRanks.Contains(option.Id, StringComparer.Ordinal)))
                    AccountTitleListView.SelectedItems.Add(option);
            AccountTitleListView.IsEnabled = mode == "custom";
            AccountTitleListView.Visibility = mode == "custom" ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(AccountColorComboBox, AccountColorLabel.Text);
            AutomationProperties.SetName(AccountTitleModeComboBox, AccountTitleLabel.Text);
            _accountPreferencesReady = true;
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
        AccountPreferencesSaveButton.IsEnabled = result is not null;
    }

    internal void SetAccountPreferencesSaving(bool saving, string? status = null)
    {
        _accountPreferenceBusy = saving;
        AccountPreferencesSaveButton.IsEnabled = !saving && _accountPreferencesReady;
        AccountPreferencesStatus.Text = status ?? string.Empty;
    }

    private void AccountPreference_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_accountPreferencesReady && !_accountPreferenceBusy) AccountPreferencesSaveButton.IsEnabled = true;
    }

    private void AccountTitleMode_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        string? mode = AccountTitleModeComboBox.SelectedValue as string;
        bool custom = mode == "custom";
        AccountTitleListView.IsEnabled = custom;
        AccountTitleListView.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        if (_accountPreferencesReady && !_accountPreferenceBusy) AccountPreferencesSaveButton.IsEnabled = true;
    }

    private void AccountTitleListView_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_accountPreferencesReady && !_accountPreferenceBusy && AccountTitleModeComboBox.SelectedValue as string == "custom")
            AccountPreferencesSaveButton.IsEnabled = true;
    }

    private void AccountPreferencesSaveButton_Click(object sender, RoutedEventArgs args)
    {
        if (!_accountPreferencesReady || _accountPreferenceBusy || AccountColorComboBox.SelectedValue is not string color ||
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
        FlushPendingAppearance();
        _pageStoryboard?.Stop();
        _pageStoryboard = null;
        DetailPane.Opacity = 1;
        PageTranslation.X = 0;
        var wasVisible = _isOpen;
        _animationGeneration++; _returnFocus = returnFocus; _reduceMotion = reduceMotion; _text = text;
        _isClosing = false;
        _isOpen = true;
        _pageTransitioning = false;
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
        DetailPane.Visibility = _selectedIndex >= 0 ? Visibility.Visible : Visibility.Collapsed;
        // 先只切可见性，让正确的分类页立刻出现（内容在第二段填充）。
        UpdateCategoryVisibility();
        // 响应式布局只做尺寸计算与属性赋值（无 IO、无集合重建），留在第一段
        // 保证滑入距离用的是真实面板宽度。
        UpdateResponsiveLayout();
        if (!wasVisible) { Visibility = Visibility.Visible; OverlayRoot.Opacity = 0; PaneTranslation.X = -PaneWidth; }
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
    internal Task DismissAsync() => DismissForThemePreviewAsync();

    internal Task DismissForThemePreviewAsync()
    {
        if (!_isOpen)
            return Task.CompletedTask;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler? dismissed = null;
        dismissed = (_, _) =>
        {
            if (dismissed is not null)
                Dismissed -= dismissed;
            completion.TrySetResult();
        };
        Dismissed += dismissed;
        RequestDismiss();
        return completion.Task;
    }

    private void SetCategoryText()
    {
        DashboardCardsSettingsControl.ApplyLocalization(_text);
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
        AboutVersionLabel.Text = _text("aboutVersion");
        // 通用页的语言下拉框：标签、说明、候选与选中项都跟着词表重设（换语言时也走这里）。
        UpdateLanguageControls();
        SettingsRailLabel.Text = _text("settingsRailLabel");
        SettingsRailDescription.Text = _text("settingsRailDescription");
        SettingsRailPagesHeading.Text = _text("settingsRailPages");
        RailGeneralCheckBox.Content = _text("general");
        RailAccountCheckBox.Content = _text("account");
        RailConnectionCheckBox.Content = _text("connection");
        RailGameDirectoryCheckBox.Content = _text("gameDirectory");
        RailLaunchParamsCheckBox.Content = _text("launchParams");
        RailSavesCheckBox.Content = _text("savesSection");
        RailPrecompileCheckBox.Content = _text("precompile");
        RailPersonalizationCheckBox.Content = _text("personalization");
        RailAboutCheckBox.Content = _text("about");
        AutomationProperties.SetName(SettingsRailToggle, _text("settingsRailToggle"));
        foreach (var pageCheckBox in SettingsRailPageCheckBoxes())
            AutomationProperties.SetName(pageCheckBox, pageCheckBox.Content?.ToString() ?? string.Empty);
        AboutVersionValue.Text = LauncherBuildInfo.DisplayVersion;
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
        AccountDanmakuStyleSwatch.Fill = _accountDanmakuStyle is { } style && LauncherPalette.TryParseColor(style.Accent, out var color)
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
        WindowStyleLabel.Text = _text("appearanceWindowStyle");
        MotionEffectsLabel.Text = _text("appearanceMotionEffects");
        MotionEffectsDescription.Text = _text("appearanceMotionEffectsDescription");
        MaterialLabel.Text = _text("appearanceMaterial");
        ScaleLabel.Text = _text("appearanceScale");
        WindowRatioLabel.Text = _text("appearanceWindowRatio");
        AutomationProperties.SetLabeledBy(ThemeColorComboBox, ThemeColorLabel);
        AutomationProperties.SetLabeledBy(ThemeComboBox, ThemeLabel);
        AutomationProperties.SetLabeledBy(WindowStyleComboBox, WindowStyleLabel);
        AutomationProperties.SetLabeledBy(MotionEffectsComboBox, MotionEffectsLabel);
        AutomationProperties.SetLabeledBy(MaterialComboBox, MaterialLabel);
        AutomationProperties.SetLabeledBy(UiScaleModeComboBox, ScaleLabel);
        AutomationProperties.SetName(UiScaleNumberBox, _text("appearanceScalePercent"));
        AutomationProperties.SetLabeledBy(WindowRatioComboBox, WindowRatioLabel);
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

    /// <summary>重建主题色列表并回显当前选择；重建期间屏蔽 SelectionChanged，避免把回显当成用户改动。</summary>
    private void ApplyThemeColorOptions()
    {
        bool ready = _appearanceReady;
        _appearanceReady = false;
        try
        {
            var options = ThemeColorOptions();
            string selected = _appearance.LauncherAccentId ?? string.Empty;
            ThemeColorComboBox.ItemsSource = AccountLauncherAccentComboBox.ItemsSource = options;
            ThemeColorComboBox.SelectedValue = AccountLauncherAccentComboBox.SelectedValue = selected;
        }
        finally
        {
            _appearanceReady = ready;
        }
    }

    private CheckBox[] SettingsRailPageCheckBoxes() => [RailGeneralCheckBox, RailAccountCheckBox, RailPersonalizationCheckBox,
        RailConnectionCheckBox, RailGameDirectoryCheckBox, RailLaunchParamsCheckBox, RailSavesCheckBox,
        RailPrecompileCheckBox, RailUpdatesCheckBox, RailAboutCheckBox];

    private void SettingsRailToggle_Toggled(object sender, RoutedEventArgs args)
    {
        if (_appearanceReady)
            Commit(_appearance with { EnableSettingsRail = SettingsRailToggle.IsOn });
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
        WindowRatioComboBox.SelectedIndex = _appearance.WindowRatio == AppearanceAspectRatio.Ratio16x10 ? 1 : 0;
        SettingsRailToggle.IsOn = _appearance.EnableSettingsRail;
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
        var surface = new CornerRadius(rounded ? 10 : 0);
        var control = new CornerRadius(rounded ? 6 : 0);
        foreach (var button in _categories)
            button.CornerRadius = control;
        foreach (var field in _appearanceFields)
            field.CornerRadius = control;
        foreach (var field in _generalAppearanceFields)
            field.CornerRadius = control;
        AccountColorComboBox.CornerRadius = AccountTitleModeComboBox.CornerRadius = control;
        foreach (var card in _appearanceCards)
            card.CornerRadius = surface;
        foreach (var card in _generalAppearanceCards)
            card.CornerRadius = surface;
        AccountDetails.CornerRadius = AccountPreferencesCard.CornerRadius = AboutVersionCard.CornerRadius = surface;
        AboutVersionBadge.CornerRadius = new CornerRadius(rounded ? 4 : 0);
        BackButton.CornerRadius = AccountActionButton.CornerRadius = OpenAuthorizationButton.CornerRadius =
            AccountPreferencesSaveButton.CornerRadius = PortCheckNowButton.CornerRadius = PortUpdateAllButton.CornerRadius = control;
        UpdateControl.ApplyCornerRadius(control);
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

    private void UpdateResponsiveLayout()
    {
        if (ActualWidth <= 0)
            return;

        bool navigationOnly = _selectedIndex < 0;
        double availableWidth = Math.Max(0, ActualWidth);
        // Keep the Stage 1 left drawer at a steady width; Stage 2 glides out from behind it
        // and fills the full remaining right area seamlessly without a blank trailing margin.
        double navigationWidth = Math.Min(availableWidth, Math.Clamp(availableWidth - 320, 210, NavigationPaneWidth));
        double remaining = Math.Max(0, availableWidth - navigationWidth);
        PaneSurface.MaxWidth = availableWidth;
        PaneSurface.Width = navigationWidth;
        PaneTranslation.X = Math.Clamp(PaneTranslation.X, -navigationWidth, 0);
        DetailHost.Margin = new Thickness(navigationWidth, 0, 0, 0);
        // 宽屏时详情页不再一路铺到窗口右缘：给它一个上限，紧挨一级栏右侧显示，
        // 右边留出窗口底色。窄窗口仍然铺满，否则卡片会被挤成一列。
        double detailHostWidth = Math.Min(remaining, MaxDetailPaneWidth);
        // 注意：XAML 里 DetailHost/DetailPane 是 Stretch，一旦给了 Width，
        // Stretch + 固定宽度在 WinUI 里是按"居中"处理的 —— 看起来就是
        // "在一级菜单剩下的空间里居中"，而不是贴着它。所以这里显式改成靠左。
        DetailHost.HorizontalAlignment = HorizontalAlignment.Left;
        DetailPane.HorizontalAlignment = HorizontalAlignment.Left;
        DetailHost.Width = detailHostWidth;
        DetailPane.Width = detailHostWidth;
        DetailPaneClip.Rect = new Windows.Foundation.Rect(0, 0, detailHostWidth, Math.Max(0, ActualHeight));
        bool shortPane = ActualHeight is > 0 and < 445;
        // 左边小、右边大：详情页要贴着一级栏的右缘开始，而不是整体居中 ——
        // 居中会让宽屏下左边凭空多出一块空白，看着像「页面还是窄」。
        double leftMargin = detailHostWidth < 900 ? 24 : 32;
        double rightMargin = detailHostWidth < 900 ? 32 : detailHostWidth < 1300 ? 56 : 72;
        ContentArea.Margin = new Thickness(leftMargin, 30, rightMargin, 30);
        double detailWidth = Math.Max(0, detailHostWidth - leftMargin - rightMargin);
        bool stackCards = !navigationOnly && detailWidth < 450;
        PaneHeader.Margin = new Thickness(16, shortPane ? 8 : 11, 14, shortPane ? 4 : 6);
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
    private void Pane_SizeChanged(object sender, SizeChangedEventArgs args) => UpdateResponsiveLayout();
    private void DetailHost_SizeChanged(object sender, SizeChangedEventArgs args) =>
        DetailPaneClip.Rect = new Windows.Foundation.Rect(0, 0, args.NewSize.Width, args.NewSize.Height);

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
        if (!_isOpen || _isClosing || _pageTransitioning || index < 0 || index >= _categories.Length)
            return;

        if (_selectedIndex == index)
        {
            if (focusDetail && FirstCategoryFocusStop(index) is { } currentFirst)
                FocusControl(currentFirst);
            return;
        }

        _selectedIndex = _lastCategoryIndex = index;
        if (focusDetail)
            EnterLevelSoundRequested?.Invoke(this, EventArgs.Empty);
        _focusDetailAfterTransition = focusDetail;
        CategoryHeading.Text = _text((string)_categories[index].Tag);
        UpdateCategoryContent();
        UpdateSelectionVisuals();
        UpdateResponsiveLayout();
        DetailPane.Visibility = Visibility.Visible;
        AutomationProperties.SetName(BackButton, _text("back"));
        _pageTransitioning = true;
        AnimatePageTransition(show: true);

    }

    private Control? FirstCategoryFocusStop(int index) =>
        index == Array.IndexOf(_categories, PersonalizationButton) ? _appearanceFields.FirstOrDefault(control => control.IsEnabled)
            : index == Array.IndexOf(_categories, AccountButton) ? AccountPreferenceStops().FirstOrDefault() ?? AccountActionButton
            : index == Array.IndexOf(_categories, ConnectionButton) ? ConnectionFocusStops().FirstOrDefault() ?? BackButton
            : index == Array.IndexOf(_categories, SavesButton)
                ? RepositorySettingsControl.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, RepositoryButton)
                    ? RepositoryManageControl.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, PrecompileButton)
                    ? PrecompileControl.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, UpdatesButton) ? UpdateControl.FocusStops().FirstOrDefault() ?? BackButton
                : index == Array.IndexOf(_categories, GeneralButton) ? GeneralSettingsFocusStops().FirstOrDefault() ?? BackButton
                : BackButton;

    private void ReturnToNavigation()
    {
        if (!_isOpen || _isClosing || _pageTransitioning)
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

    internal bool HasOpenTransientPopup => _appearanceFields.Concat(_generalAppearanceFields).OfType<ComboBox>()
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
        if (!_isOpen || _isClosing || _pageTransitioning || _selectedIndex < 0)
            return;
        _pageTransitioning = true;
        AnimatePageTransition(show: false);
    }

    private void BackButton_Click(object sender, RoutedEventArgs args)
    {
        if (!_isOpen || _isClosing || _pageTransitioning)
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

    private void AnimatePageTransition(bool show)
    {
        double offset = DetailWidth;
        PageTranslation.X = show ? -offset : 0;
        DetailPane.Opacity = show ? 0 : 1;
        if (_reduceMotion)
        {
            PageTranslation.X = 0;
            DetailPane.Opacity = 1;
            CompletePageTransition(show);
            return;
        }

        try
        {
            var storyboard = CreatePageTransitionStoryboard(show);
            storyboard.Completed += (_, _) =>
            {
                if (ReferenceEquals(_pageStoryboard, storyboard))
                    CompletePageTransition(show);
            };
            _pageStoryboard = storyboard;
            storyboard.Begin();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            System.Diagnostics.Debug.WriteLine($"Settings page transition could not start: {ex}");
            CompletePageTransition(show);
        }
    }

    private Storyboard CreatePageTransitionStoryboard(bool show)
    {
        var storyboard = new Storyboard();
        double offset = DetailWidth;
        AddAnimation(PageTranslation, nameof(TranslateTransform.X), show ? -offset : 0, show ? 0 : -offset, show ? 250 : 240);
        AddAnimation(DetailPane, nameof(UIElement.Opacity), show ? 0 : 1, show ? 1 : 0, show ? 180 : 150);
        return storyboard;

        void AddAnimation(DependencyObject target, string property, double from, double to, int durationMs)
        {
            var animation = new DoubleAnimationUsingKeyFrames { };
            animation.KeyFrames.Add(new DiscreteDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero),
                Value = from
            });
            animation.KeyFrames.Add(new SplineDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(durationMs)),
                Value = to,
                // Silky GTA 6 Cubic Bezier slide curve: fast launch with long crisp deceleration on enter,
                // brisk tuck back behind the parent drawer on exit.
                KeySpline = new KeySpline
                {
                    ControlPoint1 = show ? new(0.16, 1.0) : new(0.40, 0.0),
                    ControlPoint2 = show ? new(0.30, 1.0) : new(0.20, 1.0)
                }
            });
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, property);
            storyboard.Children.Add(animation);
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
        _selectedIndex = -1;
        CategoryHeading.Text = string.Empty;
        AutomationProperties.SetName(BackButton, _text("close"));
        UpdateCategoryContent();
        UpdateSelectionVisuals();
        UpdateResponsiveLayout();
        if (_lastCategoryIndex >= 0 && _lastCategoryIndex < _categories.Length)
            FocusControl(_categories[_lastCategoryIndex]);
    }

    private void CompletePageTransition(bool show)
    {
        _pageTransitioning = false;
        DetailPane.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        var storyboard = _pageStoryboard;
        _pageStoryboard = null;
        storyboard?.Stop();
        ContentArea.Opacity = 1;
        PageTranslation.X = 0;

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
        bool Is(Button category) => _selectedIndex == Array.IndexOf(_categories, category);
        bool account = Is(AccountButton);
        bool general = Is(GeneralButton);
        bool personalization = Is(PersonalizationButton);
        bool about = Is(AboutButton);
        bool connection = Is(ConnectionButton);
        bool repository = Is(RepositoryButton);
        bool saves = Is(SavesButton);
        bool gameDirectory = Is(GameDirectoryButton);
        bool launchParams = Is(LaunchParamsButton);
        bool precompile = Is(PrecompileButton);
        bool updates = Is(UpdatesButton);
        bool plugins = Is(PluginsButton);

        AccountScrollViewer.Visibility = account ? Visibility.Visible : Visibility.Collapsed;
        GeneralSettingsScrollViewer.Visibility = general ? Visibility.Visible : Visibility.Collapsed;
        PersonalizationScrollViewer.Visibility = personalization ? Visibility.Visible : Visibility.Collapsed;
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
        UpdateControl.Visibility = updates ? Visibility.Visible : Visibility.Collapsed;
        PluginsControl.Visibility = plugins ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateCategoryContent()
    {
        // 先切换各分类页的可见性（纯属性赋值，零 IO、零重建），再按分类填内容。
        UpdateCategoryVisibility();
        var account = _selectedIndex == Array.IndexOf(_categories, AccountButton);
        var personalization = _selectedIndex == Array.IndexOf(_categories, PersonalizationButton);
        var about = _selectedIndex == Array.IndexOf(_categories, AboutButton);
        var general = _selectedIndex == Array.IndexOf(_categories, GeneralButton);
        var connection = _selectedIndex == Array.IndexOf(_categories, ConnectionButton);
        var saves = _selectedIndex == Array.IndexOf(_categories, SavesButton);
        var repository = _selectedIndex == Array.IndexOf(_categories, RepositoryButton);
        var gameDirectory = _selectedIndex == Array.IndexOf(_categories, GameDirectoryButton);
        var launchParams = _selectedIndex == Array.IndexOf(_categories, LaunchParamsButton);
        var precompile = _selectedIndex == Array.IndexOf(_categories, PrecompileButton);
        var updates = _selectedIndex == Array.IndexOf(_categories, UpdatesButton);

        // 「存档」显示存档段；「仓库」显示本地仓库管理（重扫占用 + 播进场动画）。
        if (saves)
            RepositorySettingsControl.ShowSection(true, _reduceMotion);
        else if (repository)
            RepositoryManageControl.Activate(_reduceMotion);
        EmptySectionMessage.Text = string.Empty;
        EmptySectionIcon.Glyph = "\uE839";
        if (!connection)
            ConnectionSettingsControl.CancelPendingProbe();
        if (!precompile)
            PrecompileControl.CancelPendingRun();

        // Keep Stage 2 content settled horizontally so it glides cleanly with the single
        // Cubic Bezier slide without conflicting vertical card bounce.
        if (account)
        {
            RefreshAccountContent();
            AccountContent.Opacity = 1;
            AccountTranslation.Y = 0;
        }
        if (general)
        {
            GeneralSettingsScrollViewer.ChangeView(null, 0, null, true);
            DashboardCardsSettingsControl.AnimateEntrance(reduceMotion: true);
        }
        if (connection)
        {
            ConnectionSettingsControl.RefreshFromRuntime();
            ConnectionSettingsControl.AnimateEntrance(reduceMotion: true);
        }
        if (personalization)
        {
            PersonalizationScrollViewer.ChangeView(null, 0, null, true);
            AnimateAppearanceCards();
        }
        if (updates)
        {
            // 面板自己滚到顶：版本 / 状态 / 日志每次都从同一处开始读。
            UpdateControl.Refresh();
            UpdateControl.AnimateEntrance(_reduceMotion);
        }
        if (about)
        {
            AboutScrollViewer.ChangeView(null, 0, null, true);
            AnimateAboutContent();
        }
        if (gameDirectory)
        {
            GameDirectoryControl.Refresh();
            GameDirectoryControl.AnimateEntrance(_reduceMotion);
        }
        if (launchParams)
        {
            LaunchParamsControl.Refresh();
            LaunchParamsControl.AnimateEntrance(_reduceMotion);
        }
        if (precompile)
        {
            PrecompileControl.Refresh();
            PrecompileControl.AnimateEntrance(_reduceMotion);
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
        AccountWaitingText.Text = _pending && _nickname is not null ? _text("accountWaiting") : string.Empty;
        AccountWaitingText.Visibility = _pending && _nickname is not null ? Visibility.Visible : Visibility.Collapsed;
        AccountStatusText.Text = _statusKey is null ? string.Empty : _text(_statusKey);
        AccountStatusText.Visibility = _statusKey is null ? Visibility.Collapsed : Visibility.Visible;
        AuthorizationPageHint.Visibility = _pending && _authorizationPageReady ? Visibility.Visible : Visibility.Collapsed;
        AccountDetails.Visibility = AccountLauncherAccentCard.Visibility = _nickname is null ? Visibility.Collapsed : Visibility.Visible;
        AccountPreferencesCard.Visibility = _nickname is null || !_accountPreferencesReady ? Visibility.Collapsed : Visibility.Visible;
        UsernameValue.Text = _username ?? string.Empty;
        UidValue.Text = _uid ?? string.Empty;
        RankValue.Text = _text("accountNoRank");
        AccountActionText.Text = _text(_nickname is not null ? "accountSignOut" : _pending ? "accountCancel" : "accountSignIn");
        AccountActionIcon.Glyph = _pending ? "\uE711" : _nickname is null ? "\uE774" : "\uE8AC";
        OpenAuthorizationButton.Visibility = _pending && _authorizationPageReady &&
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
    private void AccountActionButton_Click(object sender, RoutedEventArgs args) => AccountActionRequested?.Invoke(this, EventArgs.Empty);
    private void OpenAuthorizationButton_Click(object sender, RoutedEventArgs args) => AuthorizationPageRequested?.Invoke(this, EventArgs.Empty);
    private void UpdateSelectionVisuals()
    {
        _selectionStoryboard?.Stop();
        _selectionStoryboard = null;
        var storyboard = _reduceMotion ? null : new Storyboard();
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
            if (storyboard is null)
            {
                marker.Opacity = selected ? 1 : 0;
                continue;
            }

            var animation = new DoubleAnimation
            {
                From = marker.Opacity,
                To = selected ? 1 : 0,
                Duration = TimeSpan.FromMilliseconds(170),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            Storyboard.SetTarget(animation, marker);
            Storyboard.SetTargetProperty(animation, "Opacity");
            storyboard.Children.Add(animation);
        }

        if (storyboard is not null)
        {
            _selectionStoryboard = storyboard;
            storyboard.Begin();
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
        // 「仓库」页是两级列表：ListView 自己处理 ↑↓ / Enter，「本页」处理 → 进入、← / Esc 返回。
        // 先问它一句，别让分类导航把方向键抢走（否则列表里按一下↓就跳到下一个分类）。
        if (_selectedIndex == Array.IndexOf(_categories, RepositoryButton) &&
            IsWithin(focused as DependencyObject, RepositoryManageControl) &&
            RepositoryManageControl.WantsKey(key))
            return;
        var openCombo = _appearanceFields.Concat(_generalAppearanceFields).OfType<ComboBox>()
            .Append(AccountLauncherAccentComboBox).Append(AccountColorComboBox).Append(AccountTitleModeComboBox)
            .Append(ConnectionSettingsControl.OpenComboBox).FirstOrDefault(combo => combo?.IsDropDownOpen == true);
        bool repositoryMenuOpen = _selectedIndex >= 0 &&
            _selectedIndex == Array.IndexOf(_categories, SavesButton) &&
            RepositorySettingsControl.IsMenuOpen;
        if (repositoryMenuOpen)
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
        bool repositoryPage = ReferenceEquals(_categories[_selectedIndex], SavesButton);
        bool updatesPage = _selectedIndex == Array.IndexOf(_categories, UpdatesButton);
        if (repositoryPage && RepositorySettingsControl.IsMenuOpen)
            return; // The native popup owns arrows, Tab and Escape while open.
        var previewStops = generalPage ? GeneralSettingsFocusStops()
            : repositoryPage ? RepositorySettingsControl.FocusStops()
            : updatesPage ? UpdateFocusStops() : Array.Empty<Control>();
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

        if (previewField is not null)
        {
            if (key is VirtualKey.Up or VirtualKey.Down)
            {
                args.Handled = true;
                int direction = key == VirtualKey.Down ? 1 : -1;
                int target = Array.IndexOf(previewStops, previewField) + direction;
                var sameRow = repositoryPage ? RepositorySettingsControl.FindHorizontalStop(previewField, direction)
                    : generalPage ? FindGeneralHorizontalStop(previewField, direction)
                    : UpdateControl.FindHorizontalStop(previewField, direction);
                if (target >= 0 && target < previewStops.Length && ReferenceEquals(previewStops[target], sameRow))
                    target += direction;
                FocusControl(target >= 0 && target < previewStops.Length ? previewStops[target] : _categories[_selectedIndex]);
                return;
            }
            if (key is VirtualKey.Left or VirtualKey.Right)
            {
                args.Handled = true;
                int direction = key == VirtualKey.Right ? 1 : -1;
                var next = repositoryPage ? RepositorySettingsControl.FindHorizontalStop(previewField, direction)
                    : generalPage ? FindGeneralHorizontalStop(previewField, direction)
                    : UpdateControl.FindHorizontalStop(previewField, direction);
                if (next is not null || direction < 0)
                    FocusControl(next ?? _categories[_selectedIndex]);
                return;
            }
            return; // Enter and Space continue to the focused native control.
        }

        bool inConnection = _selectedIndex == Array.IndexOf(_categories, ConnectionButton) && connectionField is not null;
        if (inConnection && key is VirtualKey.Up or VirtualKey.Down && focused is not RadioButton)
        {
            args.Handled = true;
            if (ConnectionSettingsControl.FindAdjacent(connectionField!, key == VirtualKey.Down ? 1 : -1) is { } adjacentConnection)
                FocusControl(adjacentConnection);
            return;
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
            if (_selectedIndex == Array.IndexOf(_categories, AccountButton) && accountPreferenceField is not null)
            {
                if (FindAdjacentAccountPreference(accountPreferenceField, direction) is { } adjacent)
                    FocusControl(adjacent);
            }
            else if (field is not null && !IsAccountPreferenceField(field))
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
        ReferenceEquals(control, AccountActionButton);

    private Control[] AccountPreferenceStops()
    {
        var stops = new List<Control>();
        if (AccountLauncherAccentCard.Visibility == Visibility.Visible)
            stops.Add(AccountLauncherAccentComboBox);
        if (_accountPreferencesReady && AccountPreferencesCard.Visibility == Visibility.Visible)
            stops.AddRange([AccountColorComboBox, AccountTitleModeComboBox, AccountTitleListView, AccountPreferencesSaveButton]);
        stops.AddRange([OpenAuthorizationButton, AccountActionButton]);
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

    private void MoveTab(object? focused, Control? field, bool shift)
    {
        var stops = new List<Control> { BackButton };
        stops.AddRange(_categories.Where(control => control.Visibility == Visibility.Visible && control.IsEnabled));
        if (_selectedIndex == Array.IndexOf(_categories, GeneralButton))
            stops.AddRange(GeneralSettingsFocusStops().Where(control => control.Visibility == Visibility.Visible && control.IsEnabled));
        else if (_selectedIndex == Array.IndexOf(_categories, SavesButton))
            stops.AddRange(RepositorySettingsControl.FocusStops().Where(control => control.Visibility == Visibility.Visible && control.IsEnabled));
        else if (_selectedIndex == Array.IndexOf(_categories, RepositoryButton))
            stops.AddRange(RepositoryManageControl.FocusStops().Where(control => control.Visibility == Visibility.Visible && control.IsEnabled));
        else if (_selectedIndex == Array.IndexOf(_categories, PrecompileButton))
            stops.AddRange(PrecompileControl.FocusStops().Where(control => control.Visibility == Visibility.Visible && control.IsEnabled));
        else if (_selectedIndex == Array.IndexOf(_categories, PersonalizationButton))
            stops.AddRange(_appearanceFields.Where(control => control.Visibility == Visibility.Visible && control.IsEnabled));
        else if (_selectedIndex == Array.IndexOf(_categories, ConnectionButton))
            stops.AddRange(ConnectionFocusStops().Where(control => control.Visibility == Visibility.Visible && control.IsEnabled));
        else if (_selectedIndex == Array.IndexOf(_categories, AccountButton))
            stops.AddRange(AccountPreferenceStops());
        else if (_selectedIndex == Array.IndexOf(_categories, UpdatesButton))
            stops.AddRange(UpdateFocusStops());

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
        _pageTransitioning = false;
        _isClosing = true;
        Animate(false, ++_animationGeneration);
    }
    private void Animate(bool opening, int generation)
    {
        _activeStoryboard?.Stop(); _activeStoryboard = null;
        if (_reduceMotion)
        {
            OverlayRoot.Opacity = opening ? 1 : 0;
            PaneTranslation.X = opening ? 0 : -PaneWidth;
            PageTranslation.X = opening ? 0 : -DetailWidth;
            CompleteAnimation(opening, generation);
            return;
        }
        int durationMs = opening ? 250 : 240;
        var storyboard = new Storyboard();
        AddSpline(PaneTranslation, nameof(TranslateTransform.X), PaneTranslation.X, opening ? 0 : -PaneWidth, durationMs);
        AddSpline(OverlayRoot, nameof(UIElement.Opacity), OverlayRoot.Opacity, opening ? 1 : 0, opening ? 190 : 150);
        if (!opening && DetailPane.Visibility == Visibility.Visible)
            AddSpline(PageTranslation, nameof(TranslateTransform.X), PageTranslation.X, -DetailWidth, durationMs);
        storyboard.Completed += (_, _) => CompleteAnimation(opening, generation);
        _activeStoryboard = storyboard;
        storyboard.Begin();

        void AddSpline(DependencyObject target, string property, double from, double to, int ms)
        {
            var anim = new DoubleAnimationUsingKeyFrames { };
            anim.KeyFrames.Add(new DiscreteDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.Zero), Value = from });
            anim.KeyFrames.Add(new SplineDoubleKeyFrame
            {
                KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms)),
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
        if (opening)
        {
            PaneTranslation.X = 0;
            OverlayRoot.Opacity = 1;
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
        PaneTranslation.X = -PaneWidth; PageTranslation.X = 0; DetailPane.Visibility = Visibility.Collapsed; OverlayRoot.Opacity = 0; Visibility = Visibility.Collapsed; _isOpen = false; _isClosing = false; _activeStoryboard = null; Dismissed?.Invoke(this, EventArgs.Empty); _returnFocus?.Focus(FocusState.Programmatic);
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
