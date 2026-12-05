using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;

namespace LauncherVI;

/// <summary>
/// 首页的仓库面板。两层结构：仓库页 → 构建日期页。
/// <para>
/// 键盘是主交互，所以列表用平台的 <see cref="ListView"/>：↑↓ / Home / End / PageUp / PageDown
/// 由它自己处理，Enter / Space 触发 ItemClick，这里只补 → 进入、← / Backspace / Esc 返回。
/// 面板根节点用 handledEventsToo 收键，ListView 吃掉方向键之后这里仍然能看到。
/// </para>
/// </summary>
public sealed partial class LauncherRepositoryPickerPanel : UserControl
{
    private enum Level
    {
        Repositories,
        Versions,
    }

    private readonly List<RepositoryRecord> _repositories = [];
    private readonly List<LauncherRepositoryPickerItem> _items = [];
    private readonly HashSet<string> _brands = new(StringComparer.OrdinalIgnoreCase);
    private LauncherText _text = null!;
    private Level _level = Level.Repositories;
    private string _versionRepo = string.Empty;
    private bool _fetching;
    private bool _rebuilding;
    private bool _closing;
    private bool _animateEntrance;
    private bool _committed;
    private bool _searchOpen;
    private bool _suppressBrandChange;
    private int _generation;
    private Storyboard? _sheetStoryboard;
    private Storyboard? _levelStoryboard;
    private Storyboard? _searchStoryboard;
    private Brush _seatBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _mutedBrush = new SolidColorBrush(Microsoft.UI.Colors.Gray);

    /// <summary>遮罩最终不透明度：够暗能压住背景，又不至于让面板像模态对话框。</summary>
    private const double ScrimTargetOpacity = 0.10;

    /// <summary>面板收起时下滑的距离，与 XAML 里的初始 Y 保持一致。</summary>
    private const double SheetClosedOffset = 12;

    /// <summary>切换层级时的横向位移，用来表达"前进 / 后退"。</summary>
    private const double LevelSlideDistance = 14;

    /// <summary>搜索框展开时从按钮一侧滑进来的距离。</summary>
    private const double SearchExpandFrom = 12;

    /// <summary>列表错峰入场：每项间隔与总延迟上限。</summary>
    private const int EntranceStaggerMs = 18;
    private const int EntranceStaggerCapMs = 120;

    /// <summary>搜索图标的两个字形：放大镜 / 收起。</summary>
    private const string SearchGlyphCode = "\uE721";
    private const string CollapseGlyphCode = "\uE711";

    internal event EventHandler<string>? SoundRequested;
    internal event EventHandler<string>? RepositoryChosen;
    internal event EventHandler? Dismissed;
    internal event EventHandler? CustomRepositoryRequested;

    internal void ClearSelection() => (SelectedRepo, SelectedVersion) = (string.Empty, string.Empty);

    /// <summary>目录刷新之后发现记住的版本已经不存在，选择被清掉了 —— 外壳要跟着重算按钮。</summary>
    internal event EventHandler? SelectionAdjusted;

    internal string SelectedRepo { get; private set; } = string.Empty;
    internal string SelectedVersion { get; private set; } = string.Empty;

    /// <summary>
    /// 安装 / 启动完成后把当前选择对齐到真正装上的版本：
    /// 否则旧设置里那个已经不存在的版本名会让按钮一直停在「切换版本」。
    /// </summary>
    internal void AdoptSelection(string repo, string version)
    {
        if (repo.Length > 0)
            SelectedRepo = repo;
        SelectedVersion = version;
    }

    /// <summary>打开这个面板的按钮；关闭时把焦点还给它。</summary>
    internal Control? OwnerFocusTarget { get; set; }

    /// <summary>
    /// 由外壳写入的系统"减少动画"设置。为 true 时所有过渡直接落到终态，
    /// 既不播 Storyboard 也不做错峰入场。
    /// </summary>
    internal bool ReduceMotion { get; set; }

    /// <summary>跟随启动器的窗口风格（Windows 11 = 圆角，其他 = 直角）。</summary>
    internal bool RoundedCorners { get; private set; } = true;

    public LauncherRepositoryPickerPanel()
    {
        InitializeComponent();
        // 面板贴在窗口右下方，MaxHeight 写死 468 时，小窗口会把整张表撑破：
        // 列表下半截既看不见也滚不到（用户实测"只能显示四个半"）。
        // 这里按当前窗口高度算一次上限，剩下的交给列表行 * 内部滚动。
        SizeChanged += (_, _) => FitSheetToWindow();
        SearchBox.TextChanged += SearchBox_TextChanged;
        SearchBox.KeyDown += SearchBox_KeyDown;
        AddHandler(KeyDownEvent, new KeyEventHandler(Panel_KeyDown), true);
        LoadSavedBrands();
        ApplyCornerStyle(true);
    }

    private CornerRadius SheetCorner => RoundedCorners ? new CornerRadius(10) : new CornerRadius(0);
    private CornerRadius FieldCorner => RoundedCorners ? new CornerRadius(7) : new CornerRadius(0);
    /// <summary>行容器的设计圆角；实际落值统一走 <see cref="LauncherCornerStyle"/>。</summary>
    private const double RowDesignCornerRadius = 6;
    private CornerRadius ChipCorner => RoundedCorners ? new CornerRadius(4) : new CornerRadius(0);
    private CornerRadius FrameCorner => RoundedCorners ? new CornerRadius(6) : new CornerRadius(0);

    // ---------------------------------------------------------------- 外壳契约

    internal void ApplyLocalization(LauncherText text)
    {
        _text = text;
        SearchBox.PlaceholderText = _text.Get("repositoryPickerSearch");
        AutomationProperties.SetName(SearchBox, SearchBox.PlaceholderText);
        AutomationProperties.SetName(SearchToggle, SearchBox.PlaceholderText);
        AutomationProperties.SetName(BrandCombo, _text.Get("repositoryPickerFilterGpu"));
        BuildBrandCombo();
        ApplyLevelChrome();
        Rebuild();
    }

    internal void ApplyPalette(Brush surface, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        Tint("PanelSurfaceBrush", surface);
        Tint("PanelLineBrush", line);
        Tint("PanelTextBrush", text);
        Tint("PanelMutedBrush", muted);
        Tint("PanelAccentBrush", accent);
        Tint("PanelAccentSoftBrush", accentSoft);
        _seatBrush = surface;
        _mutedBrush = muted;

        // XAML 里的 {StaticResource} 只在加载时解析一次，所以默认画刷就地改色（Tint），
        // 这里再把手写过画刷的元素直接赋值一遍，暗色主题才不会剩下加载时的默认色。
        Sheet.Background = surface;
        Sheet.BorderBrush = line;
        SearchBox.Background = surface;
        SearchBox.BorderBrush = line;
        SearchBox.Foreground = text;
        SearchToggle.Background = surface;
        SearchToggle.BorderBrush = line;
        BrandCombo.Background = surface;
        BrandCombo.BorderBrush = line;
        BrandCombo.Foreground = text;

        // 状态色走系统语义刷，重建一次让绑定取到新画刷。
        string? previous = (List.SelectedItem as LauncherRepositoryPickerItem)?.Key;
        Rebuild();
        RestoreSelection(previous);
    }

    /// <summary>跟随启动器的圆角 / 直角设置：面板、搜索框、下拉、行与状态标签一起换。</summary>
    internal void ApplyCornerStyle(bool rounded)
    {
        RoundedCorners = rounded;
        Sheet.CornerRadius = SheetCorner;
        SearchBox.CornerRadius = FieldCorner;
        SearchToggle.CornerRadius = FieldCorner;
        BrandCombo.CornerRadius = FieldCorner;

        string? previous = (List.SelectedItem as LauncherRepositoryPickerItem)?.Key;
        Rebuild();
        RestoreSelection(previous);
    }

    /// <summary>
    /// 把面板指向某个仓库（可选某个构建日期）并刷新数据。外壳启动时调用一次，
    /// <see cref="Show"/> 也会走这里。
    /// </summary>
    internal void Load(string? preferredRepo, string? preferredVersion = null)
    {
        if (preferredRepo is { Length: > 0 })
            SelectedRepo = preferredRepo;
        if (preferredVersion is not null)
            SelectedVersion = preferredVersion;

        _level = Level.Repositories;
        _versionRepo = string.Empty;
        _committed = false;
        ApplyLevelChrome();
        string? previous = (List.SelectedItem as LauncherRepositoryPickerItem)?.Key;
        Rebuild(_animateEntrance);
        if (previous is not null)
            RestoreSelection(previous);
        _ = FetchRepositoriesAsync();
    }

    internal void Show(string? preferredRepo)
    {
        // 已经打开时只重载数据，不重放整套打开动画，否则连点按钮会闪。
        bool alreadyOpen = Visibility == Visibility.Visible && !_closing;
        _closing = false;
        _generation++;
        _animateEntrance = !alreadyOpen;
        if (_searchOpen)
            CollapseSearch(focusTarget: null, clearQuery: true);
        Load(preferredRepo, SelectedVersion);
        SearchBox.Text = string.Empty;
        Visibility = Visibility.Visible;
        if (alreadyOpen)
            ApplySheetState(open: true);
        else
            AnimateSheet(opening: true, _generation);

        // 刚撕掉 Collapsed 的元素还没参与布局，立刻 Focus 会被丢掉（焦点会留在外壳按钮上）。
        // 打开后焦点直接落在第一个仓库上：键盘用户按回车就能选，不用先 Tab 过搜索按钮；
        // 列表为空时才退回搜索按钮，保证焦点不落空（否则方向键/回车全打在外壳上）。
        if (_items.Count > 0)
            FocusList();
        else
            DeferFocus(SearchToggle, FocusState.Programmatic);

        // 打开后报一次滚动状态：报告「滚不动」时先看这一行。
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () => LogListScrollState("面板打开"));
    }

    /// <summary>
    /// 用户发起的关闭：仓库页的 Esc / 返回按钮 / 点遮罩，以及外壳在焦点漏出面板时兜的 Esc。
    /// 先出声再收面板。已经在关闭中就整段退出 —— Dismiss() 自己虽然也拒绝重复关闭，
    /// 但音效必须在它前面挡一下，否则连按 Esc 第二下仍会先响一声。
    /// </summary>
    internal void RequestBack()
    {
        if (Visibility != Visibility.Visible || _closing)
            return;
        SoundRequested?.Invoke(this, "back");
        Dismiss();
    }

    internal void Dismiss()
    {
        if (Visibility != Visibility.Visible || _closing)
            return;

        // 关闭前先把焦点交回外壳按钮：等面板折叠时列表项已经被销毁，
        // XAML 会把焦点甩给窗口里第一个能聚焦的控件（实测是"运行日志"），
        // 之后回车就打不开面板了。
        object? focused = XamlRoot is { } root ? FocusManager.GetFocusedElement(root) : null;
        if (IsFocusWithin(focused))
            OwnerFocusTarget?.Focus(FocusState.Programmatic);

        _closing = true;
        AnimateSheet(opening: false, ++_generation);
    }

    internal static ImageSource? LoadIcon(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            if (!File.Exists(path))
                return null;
            var image = new BitmapImage { DecodePixelWidth = 64 };
            image.UriSource = new Uri(Path.GetFullPath(path));
            return image;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException or UriFormatException)
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- 数据

    private async Task FetchRepositoriesAsync()
    {
        if (_fetching)
            return;
        _fetching = true;
        try
        {
            var downloader = new RepositoryDownloader(LauncherHttpAccess.Client);
            var catalog = await downloader.FetchCatalogAsync(CancellationToken.None).ConfigureAwait(true);
            LauncherRuntime.RepositoryCatalog = catalog;
            _repositories.Clear();
            _repositories.AddRange(catalog.Repositories);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or TaskCanceledException or UnauthorizedAccessException)
        {
            _repositories.Clear();
            LauncherLog.Write("repository", $"仓库面板读取失败：{error.Message}");
        }
        finally
        {
            _fetching = false;
        }

        // 图标不在本地就异步补下来，回来后再重画一次（缺图标只是观感，失败不拦）。
        _ = PrefetchIconsAsync();
        if (_level == Level.Versions && _repositories.All(repo => !Same(repo.Repo, _versionRepo)))
        {
            _level = Level.Repositories;
            _versionRepo = string.Empty;
            ApplyLevelChrome();
        }

        // 记住的版本可能已经随目录更新消失（例如被重新构建后改名）；留着一个不存在的版本，
        // 启动按钮就会永远显示「切换版本」。
        if (SelectedVersion.Length > 0)
        {
            var owner = _repositories.FirstOrDefault(repo => Same(repo.Repo, SelectedRepo));
            if (owner is null || owner.Versions.All(version => !Same(version.Name, SelectedVersion)))
            {
                SelectedVersion = string.Empty;
                SelectionAdjusted?.Invoke(this, EventArgs.Empty);
            }
        }

        string? previous = (List.SelectedItem as LauncherRepositoryPickerItem)?.Key;
        Rebuild();
        RestoreSelection(previous);
    }

    private void Rebuild(bool animate = false)
    {
        if (_text is null)
            return;

        string query = SearchBox.Text?.Trim() ?? string.Empty;
        string? previous = (List.SelectedItem as LauncherRepositoryPickerItem)?.Key;
        _items.Clear();
        if (_level == Level.Versions)
        {
            var repository = _repositories.FirstOrDefault(repo => Same(repo.Repo, _versionRepo));
            // 最新的排最上面。已部署的只在同一天时优先，免得刚发布的新构建被旧版本压下去。
            foreach (var version in (repository?.Versions ?? [])
                         .OrderByDescending(VersionOrder)
                         .ThenByDescending(version =>
                             LauncherInstalledBuilds.IsVersionInstalled(_versionRepo, version.Name)))
                _items.Add(CreateVersionItem(version));
        }
        else
        {
            // 最近有构建的排最上面；已部署只在同一天有构建时优先。
            foreach (var repository in _repositories
                         .Where(MatchesBrand)
                         .OrderByDescending(LatestBuildDate)
                         .ThenByDescending(HasInstalledVersion)
                         .ThenBy(repo => repo.Repo, StringComparer.OrdinalIgnoreCase))
                _items.Add(CreateRepositoryItem(repository));
        }

        if (query.Length > 0)
            _items.RemoveAll(item => !MatchesSearch(item, query));

        _rebuilding = true;
        List.ItemsSource = _items.ToList();
        _rebuilding = false;

        EmptyText.Text = _text.Get("repositoryPickerEmpty");
        EmptyText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_items.Count == 0)
            List.SelectedIndex = -1;
        else if (!TryRestore(previous))
            SelectDefault();

        UpdateFooter();

        // 错峰入场只在面板刚打开时播；打字过滤和切层都不逐项动画。
        if (animate && !ReduceMotion)
        {
            _animateEntrance = true;
            List.LayoutUpdated += StopEntrance;
        }
        else
        {
            _animateEntrance = false;
        }
    }

    /// <summary>布局跑完（容器都已生成）就把错峰入场关掉，后续滚动不再逐项淡入。</summary>
    private void StopEntrance(object? sender, object args)
    {
        _animateEntrance = false;
        List.LayoutUpdated -= StopEntrance;
    }

    /// <summary>打开时先落到当前选择的仓库；没有就落第一行，保证键盘一进来就有焦点目标。</summary>
    private void SelectDefault()
    {
        int index = _items.FindIndex(item => item.Repo.Length > 0 && Same(item.Repo, SelectedRepo));
        List.SelectedIndex = index >= 0 ? index : 0;
    }

    private void RestoreSelection(string? key) => TryRestore(key);

    private bool TryRestore(string? key)
    {
        if (key is null || _items.Count == 0)
            return false;
        int index = _items.FindIndex(item => Same(item.Key, key));
        if (index < 0)
            return false;
        List.SelectedIndex = index;
        return true;
    }

    private void UpdateFooter()
    {
        if (_text is null)
            return;

        if (_level == Level.Versions)
        {
            SummaryText.Text = string.Format(CultureInfo.CurrentCulture,
                _text.Get("repositoryPickerVersionCount"), _items.Count);
            return;
        }

        // 合计跟着当前的显卡分类走：选了 NVIDIA 就只数 NVIDIA 那几行，
        // 免得列表 3 行、合计写「档案 4 个」对不上。
        if (_repositories.Count == 0)
        {
            SummaryText.Text = _text.Get("repositoryApiEmpty");
            return;
        }

        int total = _items.Count;
        int deployable = _items.Count(item => item.Deployable);
        int installed = _items.Count(item => item.Installed);
        string summary = string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryPickerSummary"),
            total, deployable, installed);
        string category = string.Join(" · ",
            LauncherRepositoryBrands.Order.Where(_brands.Contains).Select(LauncherRepositoryBrands.LabelOf));
        SummaryText.Text = category.Length == 0 ? summary : $"{category} · {summary}";
    }

    private LauncherRepositoryPickerItem CreateRepositoryItem(RepositoryRecord repository)
    {
        string? installedVersion = repository.Versions
            .FirstOrDefault(version => LauncherInstalledBuilds.IsVersionInstalled(repository.Repo, version.Name))
            ?.Name;
        bool installed = installedVersion is not null;
        string status = installed
            ? string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryRowInstalled"), installedVersion)
            : HasDeployableBuild(repository)
                ? _text.Get("repositoryRowAvailableNoStars")
                : _text.Get("repositoryRowUnavailable");

        string iconPath = LauncherIcons.Resolve(repository.Repo, repository.Icon);
        return new LauncherRepositoryPickerItem
        {
            Key = repository.Repo,
            Repo = repository.Repo,
            Title = repository.Title(_text.Language),
            Summary = repository.Description(_text.Language),
            Status = status,
            StatusBrush = StatusBrush(installed, HasDeployableBuild(repository)),
            StatusBackground = StatusBackground(installed, HasDeployableBuild(repository)),
            Brands = string.Join(" · ", LauncherRepositoryBrands.FromTags(BrandTagsOf(repository))
                .Select(LauncherRepositoryBrands.LabelOf)),
            Icon = LoadIcon(iconPath),
            IconPath = iconPath,
            Installed = installed,
            Deployable = HasDeployableBuild(repository),
            ChipCornerRadius = ChipCorner,
            IconCornerRadius = FrameCorner,
        };
    }

    private LauncherRepositoryPickerItem CreateVersionItem(RepositoryVersion version)
    {
        bool installed = LauncherInstalledBuilds.IsVersionInstalled(_versionRepo, version.Name);
        bool deployable = version.Builds.Any(build => build.Asset.IsUsable);
        string builds = string.Join(" · ", version.Builds.Select(build => build.Label(_text.Language)));
        string status = installed
            ? string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryRowInstalled"), version.Name)
            : deployable
                ? _text.Get("repositoryRowAvailableNoStars")
                : _text.Get("repositoryRowUnavailable");

        return new LauncherRepositoryPickerItem
        {
            Key = $"{_versionRepo}|{version.Name}",
            Repo = _versionRepo,
            Version = version.Name,
            Title = DescribeVersion(_text, version.Name, version.BuiltAt),
            Summary = builds.Length > 0 ? builds : version.BuiltAt,
            Status = status,
            StatusBrush = StatusBrush(installed, deployable),
            StatusBackground = StatusBackground(installed, deployable),
            Installed = installed,
            Deployable = deployable,
            ChipCornerRadius = ChipCorner,
            IconCornerRadius = FrameCorner,
        };
    }

    private bool _iconPrefetching;

    /// <summary>把当前仓库列表的图标补到本地缓存；拿不到就保持字形兜底，不抛给界面。</summary>
    private async Task PrefetchIconsAsync()
    {
        if (_iconPrefetching || _repositories.Count == 0)
            return;
        _iconPrefetching = true;
        bool loaded = false;
        try
        {
            foreach (var repository in _repositories.ToList())
            {
                if (LauncherIcons.Resolve(repository.Repo, repository.Icon).Length > 0)
                    continue;
                try
                {
                    if ((await LauncherIcons.EnsureAsync(repository.Repo, repository.Icon, CancellationToken.None)
                            .ConfigureAwait(true)).Length > 0)
                        loaded = true;
                }
                catch (Exception error) when (error is IOException or HttpRequestException or InvalidDataException
                                                  or TaskCanceledException or UnauthorizedAccessException)
                {
                    LauncherLog.Write("repository", $"仓库图标下载失败（{repository.Repo}）：{error.Message}");
                }
            }
        }
        finally
        {
            _iconPrefetching = false;
        }
        if (loaded && _text is not null)
            Rebuild();
    }
    // 双标签：一个仓库可能同时适配 N 卡和 A 卡，按 Categories 全列出来。
    private static IEnumerable<string> BrandTagsOf(RepositoryRecord repository) =>
        repository.Categories.Select(category => category switch
        {
            "Nvidia" => LauncherRepositoryBrands.Nvidia,
            "AMD" => LauncherRepositoryBrands.Amd,
            "Intel" => LauncherRepositoryBrands.Intel,
            _ => null,
        }).OfType<string>();

    private static bool HasInstalledVersion(RepositoryRecord repository) =>
        repository.Versions.Any(version => LauncherInstalledBuilds.IsVersionInstalled(repository.Repo, version.Name));

    private static bool HasDeployableBuild(RepositoryRecord repository) =>
        repository.Versions.Any(version => version.Builds.Any(build => build.Asset.IsUsable));

    /// <summary>排序键：版本名 <c>20261203_1</c> 拆成 (日期, 序号)，拆不出来就退回构建时间。</summary>
    private static (DateTime Date, int Ordinal) VersionOrder(RepositoryVersion version) =>
        LauncherVersionNames.TryParse(version.Name, out var stamp)
            ? (stamp.Date, stamp.Ordinal)
            : (LauncherVersionNames.ParseTime(version.BuiltAt), 0);

    /// <summary>仓库最近一次构建的时间，用于"按更新时间排序"。</summary>
    private static DateTime LatestBuildDate(RepositoryRecord repository) =>
        repository.Versions.Count == 0
            ? DateTime.MinValue
            : repository.Versions.Max(version => LauncherVersionNames.DateOf(version.Name, version.BuiltAt));

    /// <summary>
    /// 版本名的展示写法：<c>20261203_1</c> → <c>2026-12-03 第1次构建</c>。
    /// 不符合规律的名字原样显示，至少不会把用户挡在信息之外。
    /// </summary>
    internal static string DescribeVersion(LauncherText? text, string version, string builtAt)
    {
        if (LauncherVersionNames.TryParse(version, out var stamp) && text is not null)
        {
            return string.Format(CultureInfo.CurrentCulture, text.Get("repositoryBuildStamp"),
                stamp.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), stamp.Ordinal);
        }
        if (version.Length > 0)
            return version;
        return builtAt;
    }

    /// <summary>品牌筛选：选中的品牌之外的仓库不显示，没打标的仓库按通用条目处理、始终显示。</summary>
    private bool MatchesBrand(RepositoryRecord repository)
    {
        if (_brands.Count == 0)
            return true;
        var tags = BrandTagsOf(repository).ToList();
        return tags.Count == 0 || tags.Any(_brands.Contains);
    }

    private static bool MatchesSearch(LauncherRepositoryPickerItem item, string query) =>
        item.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        item.Repo.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        item.Version.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        item.Summary.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static bool Same(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- 层级

    private void EnterVersions(string repo)
    {
        var target = _repositories.FirstOrDefault(item => Same(item.Repo, repo));
        if (target is null)
            return;
        SelectedRepo = target.Repo;
        _versionRepo = target.Repo;
        SwitchLevel(Level.Versions, forward: true);
    }

    private void ExitVersions()
    {
        if (_level != Level.Versions)
            return;
        SwitchLevel(Level.Repositories, forward: false);
    }

    /// <summary>
    /// 切层：先换数据再播进场动画。这样动画期间键盘已经作用在新列表上，
    /// 不会出现"动画没播完按键没反应"的空窗。
    /// </summary>
    private void SwitchLevel(Level level, bool forward)
    {
        if (_level == level)
            return;

        _level = level;
        ApplyLevelChrome();
        Rebuild();
        FocusList();
        AnimateLevel(forward);
        // 换层：进版本列表是「按下」（selected），退回来是「返回」（back）。
        // select 留给同层移动选中项（品牌筛选那种），别在换层时混着发两声。
        SoundRequested?.Invoke(this, forward ? "selected" : "back");
    }

    /// <summary>面包屑只在构建日期页出现。</summary>
    private void ApplyLevelChrome()
    {
        bool versions = _level == Level.Versions;
        BackButton.Visibility = versions ? Visibility.Visible : Visibility.Collapsed;
        CustomRepositoryButton.Visibility = versions ? Visibility.Collapsed : Visibility.Visible;
        CustomRepositoryButton.Content = _text?.Get("customRepository") ?? string.Empty;

        string back = _text?.Get("repositoryPickerBack") ?? string.Empty;
        if (versions)
        {
            var repository = _repositories.FirstOrDefault(repo => Same(repo.Repo, _versionRepo));
            string title = repository?.Title(_text?.Language ?? "zh-CN") ?? _versionRepo;
            BackLabel.Text = $"{back} · {title}";
            AutomationProperties.SetName(BackButton, $"{back} · {title}");
            return;
        }

        BackLabel.Text = string.Empty;
        AutomationProperties.SetName(BackButton, back);
    }

    private void AnimateLevel(bool forward)
    {
        _levelStoryboard?.Stop();
        _levelStoryboard = null;

        if (ReduceMotion)
        {
            LevelHost.Opacity = 1;
            LevelMotion.X = 0;
            return;
        }

        LevelHost.Opacity = 0;
        LevelMotion.X = forward ? LevelSlideDistance : -LevelSlideDistance;

        var duration = TimeSpan.FromMilliseconds(220);
        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        var storyboard = new Storyboard();

        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = duration,
            EasingFunction = easing,
        };
        Storyboard.SetTarget(fade, LevelHost);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);

        var slide = new DoubleAnimation
        {
            From = LevelMotion.X,
            To = 0,
            Duration = duration,
            EasingFunction = easing,
        };
        Storyboard.SetTarget(slide, LevelMotion);
        Storyboard.SetTargetProperty(slide, "X");
        storyboard.Children.Add(slide);

        storyboard.Completed += (_, _) =>
        {
            LevelHost.Opacity = 1;
            LevelMotion.X = 0;
        };
        _levelStoryboard = storyboard;
        storyboard.Begin();
    }

    // ---------------------------------------------------------------- 搜索

    private void SearchToggle_Click(object sender, RoutedEventArgs args)
    {
        if (_searchOpen)
            CollapseSearch(SearchToggle, clearQuery: true);
        else
            OpenSearch();
    }

    /// <summary>点搜索图标：搜索框在原位向左展开，盖住分类下拉，并立刻接管焦点。</summary>
    private void OpenSearch()
    {
        if (_searchOpen)
            return;
        _searchOpen = true;
        SearchGlyph.Glyph = CollapseGlyphCode;
        BrandCombo.Visibility = Visibility.Collapsed;
        SearchBox.Visibility = Visibility.Visible;
        SearchBox.Text = string.Empty;
        AnimateSearch(opening: true);
        DeferFocus(SearchBox, FocusState.Programmatic);
        SoundRequested?.Invoke(this, "select");
    }

    /// <summary>Esc / Enter / 再点图标：收回搜索框，清掉查询恢复完整列表。</summary>
    private void CollapseSearch(Control? focusTarget, bool clearQuery)
    {
        if (!_searchOpen)
            return;
        _searchOpen = false;
        SearchGlyph.Glyph = SearchGlyphCode;
        SearchBox.Visibility = Visibility.Collapsed;
        BrandCombo.Visibility = Visibility.Visible;
        AnimateSearch(opening: false);

        if (clearQuery)
        {
            string? previous = (List.SelectedItem as LauncherRepositoryPickerItem)?.Key;
            _rebuilding = true;
            SearchBox.Text = string.Empty;
            _rebuilding = false;
            Rebuild();
            RestoreSelection(previous);
        }

        if (focusTarget is not null)
            DeferFocus(focusTarget, FocusState.Keyboard);
        SoundRequested?.Invoke(this, "back");
    }

    private void AnimateSearch(bool opening)
    {
        _searchStoryboard?.Stop();
        _searchStoryboard = null;

        if (ReduceMotion)
        {
            SearchBox.Opacity = 1;
            SearchMotion.X = 0;
            return;
        }

        var duration = TimeSpan.FromMilliseconds(opening ? 180 : 140);
        var easing = new CubicEase { EasingMode = opening ? EasingMode.EaseOut : EasingMode.EaseIn };
        var storyboard = new Storyboard();

        var fade = new DoubleAnimation
        {
            From = opening ? 0 : 1,
            To = opening ? 1 : 0,
            Duration = duration,
            EasingFunction = easing,
        };
        Storyboard.SetTarget(fade, SearchBox);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);

        var slide = new DoubleAnimation
        {
            From = opening ? SearchExpandFrom : 0,
            To = opening ? 0 : SearchExpandFrom,
            Duration = duration,
            EasingFunction = easing,
        };
        Storyboard.SetTarget(slide, SearchMotion);
        Storyboard.SetTargetProperty(slide, "X");
        storyboard.Children.Add(slide);

        storyboard.Completed += (_, _) =>
        {
            SearchBox.Opacity = opening ? 1 : 1;
            SearchMotion.X = 0;
        };
        _searchStoryboard = storyboard;
        storyboard.Begin();
    }

    private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        switch (args.Key)
        {
            case Windows.System.VirtualKey.Down:
                args.Handled = true;
                FocusList();
                return;
            case Windows.System.VirtualKey.Enter:
                args.Handled = true;
                if (_items.Count > 0 && CurrentItem() is { } item)
                {
                    CollapseSearch(focusTarget: null, clearQuery: false);
                    Activate(item);
                }
                else
                {
                    CollapseSearch(SearchToggle, clearQuery: true);
                }
                return;
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs args)
    {
        if (_rebuilding || _text is null)
            return;
        string? previous = (List.SelectedItem as LauncherRepositoryPickerItem)?.Key;
        Rebuild();
        RestoreSelection(previous);
    }

    // ---------------------------------------------------------------- 键盘

    private void Panel_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (_closing)
            return;

        object? focused = FocusManager.GetFocusedElement(XamlRoot);
        bool inSearchBox = ReferenceEquals(focused, SearchBox);
        bool inList = focused is ListViewItem;

        switch (args.Key)
        {
            // 列表第一次处理 ↑↓ 的是 ListView 自己；这里把事件吃掉，是为了到边界之后
            // 焦点不要顺着空间导航跑出面板（跑到外壳按钮上，键盘链路就断了）。
            case Windows.System.VirtualKey.Up:
            case Windows.System.VirtualKey.Down:
                if (inList)
                    args.Handled = true;
                return;
            // 列表一屏放不下十来个仓库，却没有翻页键：PageUp/PageDown/Home/End 以前完全没接，
            // 一百多个仓库只能一格一格按方向键挪。这里按"一屏"移动选中项并滚到可见。
            case Windows.System.VirtualKey.PageUp:
            case Windows.System.VirtualKey.PageDown:
            case Windows.System.VirtualKey.Home:
            case Windows.System.VirtualKey.End:
                if (inList)
                {
                    args.Handled = true;
                    MoveSelectionByKey(args.Key);
                }
                return;
            case Windows.System.VirtualKey.Escape:
                args.Handled = true;
                // 搜索开着时 Esc 先收回搜索，再按一次才关面板。
                if (_searchOpen)
                    CollapseSearch(SearchToggle, clearQuery: true);
                else
                    GoBack();
                return;
            case Windows.System.VirtualKey.Back:
                // 退格在文本框里是删字，不拦。
                if (inSearchBox)
                    return;
                args.Handled = true;
                GoBack();
                return;
            case Windows.System.VirtualKey.Left:
                if (inSearchBox)
                    return;
                if (_level == Level.Versions)
                {
                    args.Handled = true;
                    GoBack();
                    return;
                }
                // 仓库页的 ← 没有上一层，只吃掉，别让它把焦点带走。
                if (inList)
                    args.Handled = true;
                return;
            case Windows.System.VirtualKey.Right:
                if (!inList || _level != Level.Repositories)
                    return;
                args.Handled = true;
                if (CurrentItem() is { } item)
                    Activate(item);
                return;
        }
    }

    /// <summary>焦点是否在面板里（外壳用它判断 Esc 该不该关面板）。</summary>
    internal bool IsFocusWithin(object? focused)
    {
        if (focused is not DependencyObject node)
            return false;
        while (node is not null)
        {
            if (ReferenceEquals(node, this))
                return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    /// <summary>← / Esc / 面包屑：构建日期页回到仓库页，仓库页直接关面板。</summary>
    private void GoBack()
    {
        if (_level == Level.Versions)
        {
            // 退出日期页：SwitchLevel 已经发过 "back"，这里不再补一声。
            ExitVersions();
            return;
        }
        RequestBack();
    }

    /// <summary>Enter / Space / 单击都走这里：仓库页往下钻，构建日期页提交选择。</summary>
    private void List_ItemClick(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is LauncherRepositoryPickerItem item)
            Activate(item);
    }

    private void Activate(LauncherRepositoryPickerItem item)
    {
        if (_level == Level.Repositories)
        {
            EnterVersions(item.Repo);
            return;
        }

        if (_committed)
            return;
        _committed = true;
        SelectedRepo = item.Repo;
        SelectedVersion = item.Version;
        Dismiss();
        RepositoryChosen?.Invoke(this, item.Repo);
    }

    private void BackButton_Click(object sender, RoutedEventArgs args) => GoBack();

    private void CustomRepositoryButton_Click(object sender, RoutedEventArgs args)
    {
        if (_closing)
            return;
        Dismiss();
        CustomRepositoryRequested?.Invoke(this, EventArgs.Empty);
    }

    private LauncherRepositoryPickerItem? CurrentItem()
    {
        if (List.SelectedItem is LauncherRepositoryPickerItem selected)
            return selected;
        return _items.Count > 0 ? _items[0] : null;
    }

    private void FocusList()
    {
        if (_items.Count == 0)
            return;
        if (List.SelectedIndex < 0)
            List.SelectedIndex = 0;
        DeferFocus(List, FocusState.Keyboard);
    }

    /// <summary>
    /// PageUp / PageDown / Home / End：按「一屏能放几行」移动选中项，并把它滚进可见区。
    /// 之前这几个键完全没人接，一百多个仓库只能一格一格按方向键。
    /// </summary>
    private void MoveSelectionByKey(Windows.System.VirtualKey key)
    {
        if (_items.Count == 0)
            return;

        int current = Math.Max(0, List.SelectedIndex);
        int page = Math.Clamp(VisibleRowCount(), 3, 30);
        int target = key switch
        {
            Windows.System.VirtualKey.Home => 0,
            Windows.System.VirtualKey.End => _items.Count - 1,
            Windows.System.VirtualKey.PageUp => current - page,
            _ => current + page,
        };
        target = Math.Clamp(target, 0, _items.Count - 1);
        if (target == current && key is Windows.System.VirtualKey.PageUp or Windows.System.VirtualKey.PageDown)
            return;

        List.SelectedIndex = target;
        if (List.ContainerFromIndex(target) is not null)
            List.ScrollIntoView(_items[target], ScrollIntoViewAlignment.Leading);
        DeferFocus(List, FocusState.Keyboard);
    }

    /// <summary>
    /// 面板高度跟着窗口走：窗口矮的时候底边距收紧、面板上限压到可用高度，
    /// 让列表自己变成"内部可滚动"而不是被窗口裁掉。
    /// </summary>
    private void FitSheetToWindow()
    {
        double height = ActualHeight;
        if (height <= 0)
            return;

        // 底部原来固定留 88（给启动按钮让位）；窗口不够高时按比例缩，最少留 12。
        double bottomGap = Math.Clamp(height * 0.18, 12, 88);
        double maxHeight = Math.Max(180, height - bottomGap - 12);
        Sheet.MaxHeight = maxHeight;
        Sheet.Margin = new Thickness(0, 12, 22, bottomGap);
    }

    /// <summary>
    /// 把列表的滚动状态写一行日志：条目数、可视高度、可滚动高度、滚动模式。
    /// 「滚不动」这种报告，光看界面判断不了是没内容可滚、还是模式被禁用、还是事件没进来。
    /// </summary>
    private void LogListScrollState(string reason)
    {
        try
        {
            var scroller = FindScroller(List);
            Engine.LauncherLog.Write("repository",
                $"列表滚动（{reason}）：条目={_items.Count} 列表高={List.ActualHeight:0} " +
                $"视口={scroller?.ViewportHeight:0} 可滚={scroller?.ScrollableHeight:0} " +
                $"模式={scroller?.VerticalScrollMode} 偏移={scroller?.VerticalOffset:0}");
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
        }
    }

    private static ScrollViewer? FindScroller(DependencyObject root)
    {
        if (root is ScrollViewer direct)
            return direct;
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            if (FindScroller(VisualTreeHelper.GetChild(root, i)) is { } found)
                return found;
        }
        return null;
    }

    /// <summary>一屏能放几行：拿实际可视高度除以一行的高度，算不出来就按 8 行。</summary>
    private int VisibleRowCount()
    {
        try
        {
            double viewport = List.ActualHeight > 0 ? List.ActualHeight : 322;
            if (List.ContainerFromIndex(0) is FrameworkElement first && first.ActualHeight > 1)
                return (int)Math.Floor(viewport / first.ActualHeight);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            // 容器还没生成，用默认值。
        }
        return 8;
    }

    /// <summary>
    /// 面板刚显示或刚换层时，目标控件往往还没进入这一轮布局，立刻 Focus 会被丢掉
    /// （焦点于是掉回外壳，键盘链路就断了）。排到布局之后再接管，失败重试一次。
    /// </summary>
    private void DeferFocus(Control? target, FocusState state, int attempts = 2)
    {
        if (target is null)
            return;
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (Visibility != Visibility.Visible || _closing)
                    return;
                if (target.Focus(state))
                    return;
                if (attempts > 1)
                    DeferFocus(target, state, attempts - 1);
            }))
        {
            target.Focus(state);
        }
    }

    // ---------------------------------------------------------------- 行渲染

    private void List_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue)
            return;

        // 列表容器是 ListView 动态生成的，主树遍历抓不到它，所以在这里按「设计原值 + 当前档位」落值：
        // 选中/聚焦时的高亮走 ContentPresenter 的 TemplateBinding，写在容器上就够。
        // 直接赋 RowCorner 会把 Win10 的 0 当成设计值记下来，切回 Win11 就再也回不去圆角。
        LauncherCornerStyle.Apply(args.ItemContainer, Control.CornerRadiusProperty,
            new CornerRadius(RowDesignCornerRadius));
        if (args.Item is LauncherRepositoryPickerItem item)
        {
            AutomationProperties.SetAutomationId(args.ItemContainer, item.AutomationId);
            AutomationProperties.SetName(args.ItemContainer, item.AutomationName);
        }

        if (!_animateEntrance || ReduceMotion || args.Phase > 0)
            return;

        // 错峰入场：按行淡入，每项 18ms、延迟封顶 120ms；只动 Opacity，不参与布局。
        var container = args.ItemContainer;
        int delay = Math.Min(args.ItemIndex * EntranceStaggerMs, EntranceStaggerCapMs);
        container.Opacity = 0;
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            BeginTime = TimeSpan.FromMilliseconds(delay),
            Duration = TimeSpan.FromMilliseconds(160),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fade, container);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);
        storyboard.Completed += (_, _) => container.Opacity = 1;
        storyboard.Begin();
    }

    // ---------------------------------------------------------------- 显卡分类

    private void BuildBrandCombo()
    {
        if (_text is null)
            return;

        _suppressBrandChange = true;
        BrandCombo.Items.Clear();
        BrandCombo.Items.Add(new ComboBoxItem { Content = _text.Get("repositoryBrandAll"), Tag = string.Empty });
        foreach (string brand in LauncherRepositoryBrands.Order)
            BrandCombo.Items.Add(new ComboBoxItem { Content = LauncherRepositoryBrands.LabelOf(brand), Tag = brand });
        BrandCombo.SelectedIndex = IndexOfBrand(_brands.Count == 1 ? _brands.First() : string.Empty);
        AutomationProperties.SetName(BrandCombo, _text.Get("repositoryPickerFilterGpu"));
        _suppressBrandChange = false;
    }

    private int IndexOfBrand(string brand)
    {
        for (int index = 0; index < BrandCombo.Items.Count; index++)
        {
            string tag = (BrandCombo.Items[index] as ComboBoxItem)?.Tag as string ?? string.Empty;
            if (Same(tag, brand))
                return index;
        }
        return 0;
    }

    /// <summary>首次启动按本机显卡品牌勾选；之后一律用用户保存过的选择。</summary>
    private void LoadSavedBrands()
    {
        _brands.Clear();
        foreach (string brand in LauncherRepositoryFilterStore.SelectedBrands)
            _brands.Add(brand);
    }

    private void BrandCombo_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_suppressBrandChange || _text is null)
            return;

        string brand = (BrandCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;
        _brands.Clear();
        if (brand.Length > 0)
            _brands.Add(brand);

        LauncherRepositoryFilterStore.SaveUserBrands(_brands);
        string? previous = (List.SelectedItem as LauncherRepositoryPickerItem)?.Key;
        Rebuild();
        RestoreSelection(previous);
        SoundRequested?.Invoke(this, "select");
    }

    // ---------------------------------------------------------------- 主题

    /// <summary>把资源字典里的默认画刷就地改色，让模板里的 StaticResource 引用继续有效。</summary>
    private void Tint(string key, Brush source)
    {
        if (Resources.TryGetValue(key, out object? existing) && existing is SolidColorBrush target
            && source is SolidColorBrush solid)
        {
            target.Color = solid.Color;
            return;
        }
        Resources[key] = source;
    }

    /// <summary>
    /// 状态色：已部署走系统成功色，可部署走系统警示色。
    /// 标签带 1px 外框和淡同色底——浅色主题下纯文字的黄很容易糊在背景里。
    /// </summary>
    private Brush StatusBrush(bool installed, bool deployable)
    {
        string key = installed
            ? "SystemFillColorSuccessBrush"
            : deployable ? "SystemFillColorCautionBrush" : string.Empty;
        return key.Length > 0 ? LookupBrush(key) ?? _mutedBrush : _mutedBrush;
    }

    private Brush StatusBackground(bool installed, bool deployable)
    {
        Brush color = StatusBrush(installed, deployable);
        if (color is not SolidColorBrush solid)
            return _seatBrush;
        return new SolidColorBrush(Windows.UI.Color.FromArgb(0x22, solid.Color.R, solid.Color.G, solid.Color.B));
    }

    private static Brush? LookupBrush(string key) =>
        Application.Current.Resources.TryGetValue(key, out object? value)
            ? value switch
            {
                Brush brush => brush,
                Windows.UI.Color color => new SolidColorBrush(color),
                _ => null,
            }
            : null;

    private void Scrim_Tapped(object sender, TappedRoutedEventArgs args)
    {
        args.Handled = true;
        // 点遮罩 = 退出面板，和 Esc 同一个手势，同样出声。
        RequestBack();
    }

    // ---------------------------------------------------------------- 打开 / 关闭动画

    private void AnimateSheet(bool opening, int generation)
    {
        _sheetStoryboard?.Stop();
        _sheetStoryboard = null;

        if (ReduceMotion)
        {
            ApplySheetState(opening);
            CompleteSheetAnimation(opening, generation);
            return;
        }

        var duration = TimeSpan.FromMilliseconds(opening ? 220 : 170);
        var easing = new CubicEase { EasingMode = opening ? EasingMode.EaseOut : EasingMode.EaseIn };
        var storyboard = new Storyboard();

        var scrimFade = new DoubleAnimation
        {
            From = Scrim.Opacity,
            To = opening ? ScrimTargetOpacity : 0,
            Duration = duration,
            EasingFunction = easing,
        };
        Storyboard.SetTarget(scrimFade, Scrim);
        Storyboard.SetTargetProperty(scrimFade, "Opacity");
        storyboard.Children.Add(scrimFade);

        var slide = new DoubleAnimation
        {
            From = SheetMotion.Y,
            To = opening ? 0 : SheetClosedOffset,
            Duration = duration,
            EasingFunction = easing,
        };
        Storyboard.SetTarget(slide, SheetMotion);
        Storyboard.SetTargetProperty(slide, "Y");
        storyboard.Children.Add(slide);

        var scaleY = new DoubleAnimation
        {
            From = opening ? 0.97 : 1,
            To = opening ? 1 : 0.97,
            Duration = duration,
            EasingFunction = easing,
        };
        Storyboard.SetTarget(scaleY, SheetScale);
        Storyboard.SetTargetProperty(scaleY, "ScaleY");
        storyboard.Children.Add(scaleY);

        var scaleX = new DoubleAnimation
        {
            From = opening ? 0.97 : 1,
            To = opening ? 1 : 0.97,
            Duration = duration,
            EasingFunction = easing,
        };
        Storyboard.SetTarget(scaleX, SheetScale);
        Storyboard.SetTargetProperty(scaleX, "ScaleX");
        storyboard.Children.Add(scaleX);

        storyboard.Completed += (_, _) => CompleteSheetAnimation(opening, generation);
        _sheetStoryboard = storyboard;
        storyboard.Begin();
    }

    private void ApplySheetState(bool open)
    {
        Scrim.Opacity = open ? ScrimTargetOpacity : 0;
        SheetMotion.Y = open ? 0 : SheetClosedOffset;
        SheetScale.ScaleX = SheetScale.ScaleY = open ? 1 : 0.97;
    }

    private void CompleteSheetAnimation(bool opening, int generation)
    {
        if (generation != _generation)
            return;

        if (opening)
        {
            ApplySheetState(open: true);
            return;
        }

        ApplySheetState(open: false);
        _sheetStoryboard = null;
        Visibility = Visibility.Collapsed;
        _closing = false;
        Dismissed?.Invoke(this, EventArgs.Empty);
    }
}
