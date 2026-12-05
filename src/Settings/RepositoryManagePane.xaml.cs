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
using Windows.System;

namespace LauncherVI;

/// <summary>
/// 设置页 →「仓库」：本机已安装仓库的管理页。
/// <para>
/// 两级结构与首页仓库面板一致（仓库 → 构建日期），行外观也照同一套尺寸做：
/// 26px 图标底、12/SemiBold 标题、10 号副标题、带外框的状态标签、圆角跟随窗口风格。
/// 第一级只列<b>已经装在本地</b>的仓库，第二级列它的已装版本，点一行就把那个版本设为当前版本。
/// </para>
/// <para>
/// 键盘：列表用平台 <see cref="ListView"/>（↑↓ / Home / End / PageUp / PageDown 由它自己处理），
/// Enter / Space 触发 ItemClick，这里补 → 进入、← / Backspace / Esc 返回，并把"这个键我要"告诉
/// 设置页（<see cref="WantsKey"/>），否则分类导航会把方向键先吃掉。
/// </para>
/// </summary>
public sealed partial class RepositoryManagePane : UserControl
{
    private enum Level
    {
        Repositories,
        Versions,
    }

    /// <summary>一个已装版本（同一版本名下的多个构建合在一起）。</summary>
    private sealed class LocalVersion
    {
        internal string Repo { get; init; } = string.Empty;
        internal string Version { get; init; } = string.Empty;
        internal string Title { get; set; } = string.Empty;
        internal string Directory { get; set; } = string.Empty;
        internal string InstalledAt { get; set; } = string.Empty;
        internal long SizeBytes { get; set; }
        internal List<string> Builds { get; } = [];

        /// <summary>这个版本在磁盘上的所有目录（多构建时 NVIDIA / AMD 各一个子目录）。</summary>
        internal List<string> Directories { get; } = [];
        internal List<string> ShaderDirectories { get; } = [];

        internal bool Current { get; set; }
        internal bool FolderExists { get; set; } = true;
        internal bool FolderMissing => Directory.Length == 0 || !FolderExists;
    }

    /// <summary>一个本地仓库：登记过的端口 + 磁盘上还留着的构建。</summary>
    private sealed class LocalRepository
    {
        internal string Repo { get; init; } = string.Empty;
        internal string Title { get; set; } = string.Empty;
        internal string Description { get; set; } = string.Empty;
        internal string IconPath { get; set; } = string.Empty;
        internal string Brands { get; set; } = string.Empty;
        internal string CurrentVersion { get; set; } = string.Empty;
        internal string LatestVersion { get; set; } = string.Empty;
        internal string InstalledAt { get; set; } = string.Empty;
        internal string PrimaryDirectory { get; set; } = string.Empty;
        internal long InstallBytes { get; set; }
        internal long ShaderBytes { get; set; }
        internal List<LocalVersion> Versions { get; } = [];
        internal List<string> ShaderDirectories { get; } = [];

        internal bool PrimaryFolderExists { get; set; } = true;
        internal bool FolderMissing => PrimaryDirectory.Length == 0 || !PrimaryFolderExists;
        internal bool HasUpdate => LatestVersion.Length > 0 && CurrentVersion.Length > 0
                                   && !string.Equals(LatestVersion, CurrentVersion, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class DiskScanInput
    {
        internal string Repo { get; init; } = string.Empty;
        internal string PrimaryDirectory { get; init; } = string.Empty;
        internal List<(string Version, List<string> Directories, List<string> CandidateShaders)> Versions { get; } = [];
    }

    private sealed class DiskScanResult
    {
        internal string Repo { get; init; } = string.Empty;
        internal bool PrimaryFolderExists { get; init; }
        internal long ShaderBytes { get; init; }
        internal List<string> ShaderDirectories { get; } = [];
        internal Dictionary<string, (long SizeBytes, bool FolderExists, List<string> ShaderDirectories)> Versions { get; } =
            new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly List<LauncherRepositoryPickerItem> _items = [];
    private readonly List<LocalRepository> _repositories = [];
    private Func<string, string> _loc = key => key;
    private LauncherText? _launcherText;
    private RepositoryCatalog? _catalog;
    private Storyboard? _entranceStoryboard;
    private Brush _cardBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _lineBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _textBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Brush _mutedBrush = new SolidColorBrush(Microsoft.UI.Colors.Gray);
    private Brush _accentBrush = new SolidColorBrush(Microsoft.UI.Colors.DodgerBlue);
    private Brush _accentSoftBrush = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    private Level _level = Level.Repositories;
    private string _versionRepo = string.Empty;
    private string _focusRepo = string.Empty;
    private string _focusVersion = string.Empty;
    private bool _rounded = true;
    private bool _reduceMotion = true;
    private bool _building;
    private bool _ready;
    private bool _fetching;
    private bool _deleteShaders = true;
    private bool _busy;
    private int _reloadGeneration;

    /// <summary>卸载 / 切换版本之后通知设置页：首页按钮与仓库选择要跟着重算。</summary>
    internal event EventHandler? RepositoryStateChanged;

    /// <summary>空状态里的「前往选择仓库」：请外壳收起设置页并打开首页仓库面板。</summary>
    internal event EventHandler? RepositoryPickerRequested;

    /// <summary>退回报表（Esc / ← / 返回按钮）。播放归设置页，这里只报告手势。</summary>
    internal event EventHandler? BackRequested;

    /// <summary>进入版本列表（前进 / 一级进二级）。播放走设置页的「按下」（selected）。</summary>
    internal event EventHandler? ForwardRequested;

    public RepositoryManagePane()
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, new KeyEventHandler(Pane_KeyDown), true);
        SizeChanged += (_, _) => UpdateSplitLayout();
        DeleteShadersCheckBox.IsChecked = _deleteShaders;
        DeleteShadersCheckBox.Checked += (_, _) => _deleteShaders = true;
        DeleteShadersCheckBox.Unchecked += (_, _) => _deleteShaders = false;
        ApplyCornerStyle(LauncherDialogTheme.RoundedFromResources());
    }

    // ---------------------------------------------------------------- 外壳契约

    internal void ApplyLocalization(LauncherText text)
    {
        bool revisit = _ready;
        _launcherText = text;
        _loc = text.Get;
        _ready = true;

        HeadingText.Text = _loc("repoManageHeading");
        DescriptionText.Text = _loc("repoManageDescription");
        SearchBox.PlaceholderText = _loc("repoManageSearch");
        AutomationProperties.SetName(SearchBox, SearchBox.PlaceholderText);
        AutomationProperties.SetName(RefreshButton, _loc("repoManageRefresh"));
        ToolTipService.SetToolTip(RefreshButton, _loc("repoManageRefresh"));
        ChooseRepositoryButton.Content = _loc("repoManageChooseRepository");
        EmptyTitle.Text = _loc("repoManageEmptyTitle");
        EmptyBody.Text = _loc("repoManageEmptyBody");
        DetailTitle.Text = _loc("repoManageDetailTitle");
        VersionLabel.Text = _loc("repoManageVersion");
        InstalledAtLabel.Text = _loc("repoManageInstalledAt");
        InstallSizeLabel.Text = _loc("repoManageInstallSize");
        ShaderSizeLabel.Text = _loc("repoManageShaderSize");
        OpenFolderButton.Content = _loc("repoManageOpenFolder");
        UninstallButton.Content = _loc("repoManageUninstall");
        DeleteShadersCheckBox.Content = _loc("repoManageDeleteShaders");
        AutomationProperties.SetName(OpenFolderButton, _loc("repoManageOpenFolder"));
        AutomationProperties.SetName(UninstallButton, _loc("repoManageUninstall"));
        ApplyLevelChrome();

        // 第一次只是把文案装上（数据等页面被切到前台时由 Activate 再扫）；
        // 改语言时标题要按新语言重算，这时才重扫一遍磁盘。
        if (revisit)
            Reload();
        else
            RebuildRows();
    }

    /// <summary>与「目录」「预编译」页同一套入参：卡片 / 描边 / 正文 / 次要文字 / 强调 / 强调淡底。</summary>
    internal void ApplyPalette(Brush card, Brush line, Brush text, Brush muted, Brush accent, Brush accentSoft)
    {
        _cardBrush = card;
        _lineBrush = line;
        _textBrush = text;
        _mutedBrush = muted;
        _accentBrush = accent;
        _accentSoftBrush = accentSoft;
        Tint("PaneCardBrush", card);
        Tint("PaneLineBrush", line);
        Tint("PaneTextBrush", text);
        Tint("PaneMutedBrush", muted);
        Tint("PaneAccentBrush", accent);
        Tint("PaneAccentSoftBrush", accentSoft);

        // 状态色走系统语义刷，换主题后要重算一遍（绑定是 OneTime，只能重建行）。
        RebuildRows();
    }

    /// <summary>跟随启动器的圆角 / 直角设置：搜索框、按钮、行与状态标签一起换。</summary>
    internal void ApplyCornerStyle(bool rounded) => ApplyCornerStyle(rounded, rebuild: true);

    private void ApplyCornerStyle(bool rounded, bool rebuild)
    {
        _rounded = rounded;
        SearchBox.CornerRadius = FieldCorner;
        RefreshButton.CornerRadius = FieldCorner;
        OpenFolderButton.CornerRadius = FieldCorner;
        SwitchVersionButton.CornerRadius = FieldCorner;
        UninstallButton.CornerRadius = FieldCorner;
        ChooseRepositoryButton.CornerRadius = FieldCorner;
        BackButton.CornerRadius = FieldCorner;
        if (rebuild)
            RebuildRows();
    }

    /// <summary>页面被切到前台：重新扫一遍本地状态并播进场动画。</summary>
    internal void Activate(bool reduceMotion)
    {
        _reduceMotion = reduceMotion;
        ApplyCornerStyle(LauncherDialogTheme.RoundedFromResources(), rebuild: false);
        Reload();
        AnimateEntrance(reduceMotion);
        // 站点目录只用来补标题 / 图标 / "有更新"，拿不到照常显示仓库 id；失败下次进页再试一次。
        _ = FetchCatalogAsync();
    }

    /// <summary>后台补完图标之后重建行（设置页的图标回调会调它）。</summary>
    internal void ReloadRows() => Reload(scanDisk: false);

    /// <summary>设置页 Tab 导航用的焦点站顺序（与视觉顺序一致）。</summary>
    internal Control[] FocusStops()
    {
        var stops = new List<Control>();
        void Add(Control control)
        {
            if (control.Visibility == Visibility.Visible && control.IsEnabled)
                stops.Add(control);
        }

        Add(SearchBox);
        Add(RefreshButton);
        Add(BackButton);
        if (_items.Count > 0)
            Add(List);
        Add(ChooseRepositoryButton);
        if (DetailCard.Visibility == Visibility.Visible)
        {
            Add(OpenFolderButton);
            Add(SwitchVersionButton);
            Add(DeleteShadersCheckBox);
            Add(UninstallButton);
        }
        return stops.ToArray();
    }

    /// <summary>
    /// 设置页先看这里再决定要不要把按键让给分类导航：本页是两级列表 + 一张详情卡，
    /// 方向键、翻页与 Enter/Space 都归它（Enter/Space 交给平台控件自己触发，这里只是不让设置页截走）。
    /// Esc / Backspace 只在版本列表里由本页吃掉（退回仓库列表），仓库列表时让设置页返回分类导航。
    /// </summary>
    internal bool WantsKey(VirtualKey key) => key switch
    {
        VirtualKey.Up or VirtualKey.Down or VirtualKey.Left or VirtualKey.Right
            or VirtualKey.Home or VirtualKey.End or VirtualKey.PageUp or VirtualKey.PageDown
            or VirtualKey.Enter or VirtualKey.Space => true,
        VirtualKey.Back or VirtualKey.Escape => _level == Level.Versions,
        _ => false,
    };

    // ---------------------------------------------------------------- 数据

    /// <summary>
    /// 重新读设置与磁盘：先用内存/记录里的体积秒开列表，再把耗时的目录遍历（DirSize）
    /// 放到后台线程异步回填，避免已装项目或着色器缓存很大时把设置页主线程卡死。
    /// </summary>
    private void Reload(bool scanDisk = true)
    {
        if (!_ready)
            return;

        _catalog ??= LauncherRuntime.RepositoryCatalog;
        var previousRepos = _repositories.ToDictionary(entry => entry.Repo, StringComparer.OrdinalIgnoreCase);

        var settings = LauncherRuntime.Settings;
        var builds = LauncherInstalledBuilds.Load();
        _repositories.Clear();

        // 本地仓库 = 登记过的端口 ∪ 只下过构建的仓库。后一种是"下载成功但端口没登记"的
        // 真实状态，藏起来只会让用户在磁盘上看到一堆删不掉的东西。
        var keys = new List<string>();
        void Remember(string repo)
        {
            if (repo.Length == 0)
                return;
            if (keys.Any(existing => Same(existing, repo)))
                return;
            keys.Add(repo);
        }

        foreach (string repo in settings.Installed.Keys)
            Remember(repo);
        foreach (var build in builds)
            Remember(build.Repo);

        var scanInputs = new List<DiskScanInput>(keys.Count);
        foreach (string repo in keys)
        {
            previousRepos.TryGetValue(repo, out var previousRepo);
            var record = _catalog?.Find(repo);
            var port = settings.FindInstalled(repo);
            var repository = new LocalRepository
            {
                Repo = repo,
                Title = record?.Title(_launcherText?.Language ?? "zh-CN") ?? repo,
                Description = record?.Description(_launcherText?.Language ?? "zh-CN") ?? string.Empty,
                Brands = record is null
                    ? string.Empty
                    : string.Join(" · ", LauncherRepositoryBrands.FromTags(BrandTagsOf(record))
                        .Select(LauncherRepositoryBrands.LabelOf)),
                CurrentVersion = port?.Version ?? string.Empty,
                LatestVersion = NewestCatalogVersion(record),
                InstalledAt = port?.DeployedAt ?? string.Empty,
            };
            repository.IconPath = LauncherIcons.Resolve(repo, record?.Icon ?? string.Empty);

            foreach (var build in builds.Where(entry => Same(entry.Repo, repo)))
            {
                var version = repository.Versions.FirstOrDefault(entry => Same(entry.Version, build.Version));
                if (version is null)
                {
                    version = new LocalVersion
                    {
                        Repo = repo,
                        Version = build.Version,
                        Title = DescribeVersion(build.Version, BuiltAtOf(record, build.Version)),
                    };
                    repository.Versions.Add(version);
                }
                version.Builds.Add(build.BuildId);
                version.SizeBytes += build.SizeBytes;
                if (version.Directory.Length == 0)
                    version.Directory = build.Directory;
                if (build.Directory.Length > 0 &&
                    !version.Directories.Any(existing => Same(existing, build.Directory)))
                    version.Directories.Add(build.Directory);
                if (version.InstalledAt.Length == 0)
                    version.InstalledAt = build.InstalledAt;
            }

            // 端口登记了但构建记录已丢（老版本升级、手改过 json）时，也要能看见并卸载。
            if (port is not null && repository.Versions.All(entry => !Same(entry.Version, port.Version)))
            {
                var orphan = new LocalVersion
                {
                    Repo = repo,
                    Version = port.Version,
                    Directory = port.PortDir,
                    SizeBytes = port.SizeBytes,
                    InstalledAt = port.DeployedAt,
                    Title = DescribeVersion(port.Version, BuiltAtOf(record, port.Version)),
                };
                if (port.PortDir.Length > 0)
                    orphan.Directories.Add(port.PortDir);
                repository.Versions.Add(orphan);
            }

            repository.PrimaryDirectory = repository.Versions
                .Where(version => version.Directory.Length > 0)
                .OrderByDescending(version => Same(version.Version, repository.CurrentVersion))
                .Select(version => version.Directory)
                .FirstOrDefault() ?? port?.PortDir ?? string.Empty;

            var input = new DiskScanInput
            {
                Repo = repo,
                PrimaryDirectory = repository.PrimaryDirectory,
            };
            foreach (var version in repository.Versions)
            {
                version.Current = Same(version.Version, repository.CurrentVersion);
                var prevVersion = previousRepo?.Versions.FirstOrDefault(v => Same(v.Version, version.Version));
                if (prevVersion is not null)
                {
                    version.SizeBytes = prevVersion.SizeBytes;
                    version.FolderExists = prevVersion.FolderExists;
                    version.ShaderDirectories.AddRange(prevVersion.ShaderDirectories);
                }
                var candidates = ShaderDirectoriesFor(settings, repo, version.Version)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                input.Versions.Add((version.Version, [.. version.Directories], candidates));
            }

            if (previousRepo is not null)
            {
                repository.PrimaryFolderExists = previousRepo.PrimaryFolderExists;
                repository.ShaderBytes = previousRepo.ShaderBytes;
                repository.ShaderDirectories.AddRange(previousRepo.ShaderDirectories);
            }
            repository.InstallBytes = repository.Versions.Sum(version => version.SizeBytes);
            if (repository.InstalledAt.Length == 0)
                repository.InstalledAt = repository.Versions
                    .Select(version => version.InstalledAt)
                    .FirstOrDefault(value => value.Length > 0) ?? string.Empty;

            _repositories.Add(repository);
            scanInputs.Add(input);
        }

        _repositories.Sort((left, right) =>
        {
            int installed = (right.CurrentVersion.Length > 0 ? 1 : 0) - (left.CurrentVersion.Length > 0 ? 1 : 0);
            if (installed != 0)
                return installed;
            return string.Compare(left.Title, right.Title, StringComparison.CurrentCultureIgnoreCase);
        });

        if (_level == Level.Versions && _repositories.All(repo => !Same(repo.Repo, _versionRepo)))
            _level = Level.Repositories;

        if (_focusRepo.Length == 0 || _repositories.All(repo => !Same(repo.Repo, _focusRepo)))
            _focusRepo = _repositories.FirstOrDefault()?.Repo ?? string.Empty;

        ApplyLevelChrome();
        RebuildRows();

        if (scanDisk && scanInputs.Count > 0)
        {
            int generation = ++_reloadGeneration;
            _ = MeasureDiskUsageAsync(generation, scanInputs);
        }
    }

    private async Task MeasureDiskUsageAsync(int generation, List<DiskScanInput> inputs)
    {
        var results = await Task.Run(() =>
        {
            var list = new List<DiskScanResult>(inputs.Count);
            foreach (var input in inputs)
            {
                var allShaders = new List<string>();
                var seenShaders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var result = new DiskScanResult
                {
                    Repo = input.Repo,
                    PrimaryFolderExists = input.PrimaryDirectory.Length > 0
                                          && System.IO.Directory.Exists(input.PrimaryDirectory),
                };

                foreach (var (version, directories, candidateShaders) in input.Versions)
                {
                    bool folderExists = directories.Any(System.IO.Directory.Exists);
                    long sizeBytes = directories
                        .Where(System.IO.Directory.Exists)
                        .Sum(directory => LauncherPaths.DirSize(directory, 50_000));
                    var existingShaders = new List<string>();
                    foreach (string shader in candidateShaders)
                    {
                        if (!System.IO.Directory.Exists(shader))
                            continue;
                        existingShaders.Add(shader);
                        if (seenShaders.Add(shader))
                            allShaders.Add(shader);
                    }
                    result.Versions[version] = (sizeBytes, folderExists, existingShaders);
                }

                result.ShaderDirectories.AddRange(allShaders);
                long shaderBytes = allShaders.Sum(dir => LauncherPaths.DirSize(dir, 50_000));
                list.Add(new DiskScanResult
                {
                    Repo = result.Repo,
                    PrimaryFolderExists = result.PrimaryFolderExists,
                    ShaderBytes = shaderBytes,
                });
                list[^1].ShaderDirectories.AddRange(result.ShaderDirectories);
                foreach (var pair in result.Versions)
                    list[^1].Versions[pair.Key] = pair.Value;
            }
            return list;
        }).ConfigureAwait(true);

        if (generation != _reloadGeneration || !_ready)
            return;

        foreach (var result in results)
        {
            var repository = _repositories.FirstOrDefault(entry => Same(entry.Repo, result.Repo));
            if (repository is null)
                continue;

            repository.PrimaryFolderExists = result.PrimaryFolderExists;
            repository.ShaderDirectories.Clear();
            repository.ShaderDirectories.AddRange(result.ShaderDirectories);
            repository.ShaderBytes = result.ShaderBytes;

            foreach (var version in repository.Versions)
            {
                if (!result.Versions.TryGetValue(version.Version, out var measured))
                    continue;
                version.SizeBytes = measured.SizeBytes;
                version.FolderExists = measured.FolderExists;
                version.ShaderDirectories.Clear();
                version.ShaderDirectories.AddRange(measured.ShaderDirectories);
            }
            repository.InstallBytes = repository.Versions.Sum(version => version.SizeBytes);
        }

        RebuildRows();
    }

    /// <summary>按当前层级 / 搜索词重建行。行的数据模型与首页面板共用 <see cref="LauncherRepositoryPickerItem"/>。</summary>
    private void RebuildRows()
    {
        if (!_ready)
            return;

        string query = SearchBox.Text?.Trim() ?? string.Empty;
        string? previous = (List.SelectedItem as LauncherRepositoryPickerItem)?.Key;
        _items.Clear();
        _building = true;

        if (_level == Level.Versions)
        {
            var repository = _repositories.FirstOrDefault(entry => Same(entry.Repo, _versionRepo));
            // 最新的排最上面；「当前」只在同一天时优先，免得刚发布的新构建沉到下面。
            foreach (var version in (repository?.Versions ?? [])
                         .OrderByDescending(VersionOrder)
                         .ThenByDescending(version => version.Current))
                _items.Add(CreateVersionItem(repository!, version));
        }
        else
        {
            // 这里以前只按"是否部署"和标题字母序排，最近更新的仓库会沉到最底下；改成按最近构建时间优先。
            foreach (var repository in _repositories
                         .OrderByDescending(repo => repo.Versions.Select(VersionOrder)
                             .DefaultIfEmpty((DateTime.MinValue, 0)).Max())
                         .ThenByDescending(repo => repo.CurrentVersion.Length > 0)
                         .ThenBy(repo => repo.Title, StringComparer.CurrentCultureIgnoreCase))
                _items.Add(CreateRepositoryItem(repository));
        }

        if (query.Length > 0)
            _items.RemoveAll(item => !MatchesSearch(item, query));

        List.ItemsSource = _items.ToList();
        _building = false;

        bool empty = _items.Count == 0;
        List.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        EmptyPanel.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (empty)
        {
            // 两级结构里第二级空了（版本全被删掉）时退回第一级，别留一张空表。
            if (_level == Level.Versions && _repositories.Count > 0 && query.Length == 0)
            {
                _level = Level.Repositories;
                ApplyLevelChrome();
                RebuildRows();
                return;
            }
            // 搜出来是空的时候别写"还没有安装任何仓库"，那是另一回事。
            bool searching = query.Length > 0;
            EmptyTitle.Text = searching
                ? _loc("repositoryPickerEmpty")
                : _level == Level.Versions ? _loc("repoManageEmptyVersionTitle") : _loc("repoManageEmptyTitle");
            EmptyBody.Text = searching
                ? string.Empty
                : _level == Level.Versions ? _loc("repoManageEmptyVersionBody") : _loc("repoManageEmptyBody");
            ChooseRepositoryButton.Visibility = searching || _level == Level.Versions
                ? Visibility.Collapsed
                : Visibility.Visible;
        }
        else
        {
            ChooseRepositoryButton.Visibility = Visibility.Collapsed;
        }

        if (_items.Count == 0)
        {
            List.SelectedIndex = -1;
        }
        else if (previous is not null && TryRestore(previous))
        {
            // 保持原选中行
        }
        else
        {
            List.SelectedIndex = 0;
        }

        UpdateSummary();
        RefreshDetail();
    }

    private bool TryRestore(string key)
    {
        int index = _items.FindIndex(item => Same(item.Key, key));
        if (index < 0)
            return false;
        List.SelectedIndex = index;
        return true;
    }

    private LauncherRepositoryPickerItem CreateRepositoryItem(LocalRepository repository)
    {
        string status = repository.CurrentVersion.Length == 0
            ? _loc("repoManageStatusUnregistered")
            : repository.FolderMissing
                ? _loc("repoManageStatusMissing")
                : repository.HasUpdate ? _loc("repoManageStatusUpdate") : _loc("repoManageStatusInstalled");

        bool healthy = repository.CurrentVersion.Length > 0 && !repository.FolderMissing;
        string summary = string.Format(CultureInfo.CurrentCulture, _loc("repoManageRowSummary"),
            VersionLabelOf(repository), LauncherPaths.FormatBytes(repository.InstallBytes),
            LauncherPaths.FormatBytes(repository.ShaderBytes));

        return new LauncherRepositoryPickerItem
        {
            Key = repository.Repo,
            Repo = repository.Repo,
            Title = repository.Title,
            Summary = summary,
            Status = status,
            StatusBrush = StatusBrush(healthy, repository.HasUpdate),
            StatusBackground = StatusBackground(healthy, repository.HasUpdate),
            Brands = repository.Brands,
            Icon = LoadIcon(repository.IconPath),
            IconPath = repository.IconPath,
            Installed = healthy,
            Deployable = repository.HasUpdate,
            ChipCornerRadius = ChipCorner,
            IconCornerRadius = FrameCorner,
        };
    }

    private LauncherRepositoryPickerItem CreateVersionItem(LocalRepository repository, LocalVersion version)
    {
        bool healthy = !version.FolderMissing;
        string status = version.Current
            ? _loc("repoManageStatusCurrent")
            : healthy ? _loc("repoManageStatusDownloaded") : _loc("repoManageStatusMissing");
        string summary = string.Format(CultureInfo.CurrentCulture, _loc("repoManageVersionSummary"),
            version.Builds.Count > 0 ? string.Join(" · ", version.Builds) : repository.Repo,
            LauncherPaths.FormatBytes(version.SizeBytes));

        return new LauncherRepositoryPickerItem
        {
            Key = $"{repository.Repo}|{version.Version}",
            Repo = repository.Repo,
            Version = version.Version,
            Title = version.Title,
            Summary = summary,
            Status = status,
            StatusBrush = StatusBrush(version.Current, false),
            StatusBackground = StatusBackground(version.Current, false),
            Installed = version.Current,
            Deployable = healthy && !version.Current,
            ChipCornerRadius = ChipCorner,
            IconCornerRadius = FrameCorner,
        };
    }

    private void UpdateSummary()
    {
        if (_level == Level.Versions)
        {
            var repository = _repositories.FirstOrDefault(entry => Same(entry.Repo, _versionRepo));
            SummaryText.Text = string.Format(CultureInfo.CurrentCulture, _loc("repoManageVersionCount"),
                _items.Count, repository?.Title ?? _versionRepo);
            return;
        }

        long install = _repositories.Sum(repo => repo.InstallBytes);
        long shader = _repositories.Sum(repo => repo.ShaderBytes);
        int versions = _repositories.Sum(repo => repo.Versions.Count);
        SummaryText.Text = string.Format(CultureInfo.CurrentCulture, _loc("repoManageSummary"),
            _repositories.Count, versions,
            LauncherPaths.FormatBytes(install + shader));
    }

    /// <summary>详情卡跟着列表选中行走：体积、时间、路径、动作按钮。</summary>
    private void RefreshDetail()
    {
        var repository = _repositories.FirstOrDefault(entry => Same(entry.Repo, _focusRepo));
        DetailCard.Visibility = repository is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateSplitLayout();
        if (repository is null)
            return;

        var current = repository.Versions.FirstOrDefault(version => version.Current);
        var version = _level == Level.Versions && _focusVersion.Length > 0
            ? repository.Versions.FirstOrDefault(entry => Same(entry.Version, _focusVersion)) ?? current
            : current;

        DetailTitle.Text = repository.Title;
        DetailHint.Text = repository.FolderMissing
            ? _loc("repoManageDetailMissing")
            : _loc("repoManageDetailHint");

        VersionValue.Text = version is null
            ? _loc("repoManageVersionUnknown")
            : (version.Current ? version.Title : $"{version.Title} · {_loc("repoManageStatusDownloaded")}");
        InstalledAtValue.Text = FormatTime(version?.InstalledAt ?? repository.InstalledAt);
        // 在版本列表里就看这一个版本的占用与目录；在仓库列表里看整个仓库的合计。
        bool perVersion = _level == Level.Versions && version is not null;
        InstallSizeValue.Text = LauncherPaths.FormatBytes(perVersion ? version!.SizeBytes : repository.InstallBytes);
        ShaderSizeValue.Text = repository.ShaderDirectories.Count == 0
            ? LauncherPaths.FormatBytes(0)
            : string.Format(CultureInfo.CurrentCulture, _loc("repoManageShaderSizeFormat"),
                LauncherPaths.FormatBytes(repository.ShaderBytes), repository.ShaderDirectories.Count);
        string detailPath = perVersion && version!.Directory.Length > 0
            ? version.Directory
            : repository.PrimaryDirectory;
        PathValue.Text = detailPath.Length > 0 ? detailPath : _loc("repoManageFolderUnknown");

        OpenFolderButton.IsEnabled = !repository.FolderMissing;
        SwitchVersionButton.IsEnabled = repository.Versions.Count > 1;
        SwitchVersionButton.Content = _level == Level.Versions
            ? _loc("repoManageBackToRepositories")
            : _loc("repoManageSwitchVersion");
        AutomationProperties.SetName(SwitchVersionButton, SwitchVersionButton.Content as string ?? string.Empty);
        ToolTipService.SetToolTip(SwitchVersionButton,
            repository.Versions.Count > 1 ? _loc("repoManageSwitchVersionHint") : _loc("repoManageSwitchVersionSingle"));
        UninstallButton.IsEnabled = repository.CurrentVersion.Length > 0 || repository.Versions.Count > 0;
        DeleteShadersCheckBox.IsEnabled = repository.ShaderDirectories.Count > 0;
    }

    /// <summary>横屏下列表与详情并排（列表为空时列表撑满整行）；窄宽度时自动上下堆叠。</summary>
    private void UpdateSplitLayout()
    {
        if (SplitLayout is null)
            return;

        bool detailVisible = DetailCard.Visibility == Visibility.Visible;
        bool stacked = ActualWidth > 0 && ActualWidth < 680;
        if (!detailVisible)
        {
            SplitCol0.Width = new GridLength(1, GridUnitType.Star);
            SplitCol1.Width = new GridLength(0);
            Grid.SetRow(ListCard, 0);
            Grid.SetColumn(ListCard, 0);
            Grid.SetColumnSpan(ListCard, 2);
            return;
        }

        if (stacked)
        {
            SplitCol0.Width = new GridLength(1, GridUnitType.Star);
            SplitCol1.Width = new GridLength(0);
            Grid.SetRow(ListCard, 0);
            Grid.SetColumn(ListCard, 0);
            Grid.SetColumnSpan(ListCard, 2);
            Grid.SetRow(DetailCard, 1);
            Grid.SetColumn(DetailCard, 0);
            Grid.SetColumnSpan(DetailCard, 2);
            return;
        }

        SplitCol0.Width = new GridLength(1.05, GridUnitType.Star);
        SplitCol1.Width = new GridLength(1, GridUnitType.Star);
        Grid.SetRow(ListCard, 0);
        Grid.SetColumn(ListCard, 0);
        Grid.SetColumnSpan(ListCard, 1);
        Grid.SetRow(DetailCard, 0);
        Grid.SetColumn(DetailCard, 1);
        Grid.SetColumnSpan(DetailCard, 1);
    }

    // ---------------------------------------------------------------- 层级

    private void EnterVersions(string repo)
    {
        var repository = _repositories.FirstOrDefault(entry => Same(entry.Repo, repo));
        if (repository is null)
            return;
        _versionRepo = repository.Repo;
        _focusRepo = repository.Repo;
        _focusVersion = repository.CurrentVersion;
        _level = Level.Versions;
        ApplyLevelChrome();
        RebuildRows();
        FocusList();
        ForwardRequested?.Invoke(this, EventArgs.Empty);
    }

    private void GoBack()
    {
        if (_level != Level.Versions)
            return;
        string repo = _versionRepo;
        _level = Level.Repositories;
        _focusVersion = string.Empty;
        ApplyLevelChrome();
        RebuildRows();
        // 返回时回到刚才那个仓库那一行，而不是回到列表第一行。
        TryRestore(repo);
        FocusList();
        BackRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>面包屑只在版本列表出现。</summary>
    private void ApplyLevelChrome()
    {
        bool versions = _level == Level.Versions;
        BackButton.Visibility = versions ? Visibility.Visible : Visibility.Collapsed;

        string back = _loc("repoManageBack");
        if (versions)
        {
            var repository = _repositories.FirstOrDefault(entry => Same(entry.Repo, _versionRepo));
            string title = repository?.Title ?? _versionRepo;
            BackLabel.Text = $"{back} · {title}";
            AutomationProperties.SetName(BackButton, $"{back} · {title}");
        }
        else
        {
            BackLabel.Text = string.Empty;
            AutomationProperties.SetName(BackButton, back);
        }

        // 版本列表里「切换版本」变成"返回仓库列表"，视觉上不出现两个返回入口。
        if (SwitchVersionButton is not null)
        {
            SwitchVersionButton.Content = versions
                ? _loc("repoManageBackToRepositories")
                : _loc("repoManageSwitchVersion");
        }
    }

    // ---------------------------------------------------------------- 交互

    private void List_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_building || List.SelectedItem is not LauncherRepositoryPickerItem item)
            return;
        _focusRepo = item.Repo;
        if (_level == Level.Versions)
            _focusVersion = item.Version;
        RefreshDetail();
    }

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

        var repository = _repositories.FirstOrDefault(entry => Same(entry.Repo, item.Repo));
        var version = repository?.Versions.FirstOrDefault(entry => Same(entry.Version, item.Version));
        if (repository is null || version is null)
            return;
        if (version.Current)
        {
            Notice(string.Format(CultureInfo.CurrentCulture, _loc("repoManageAlreadyCurrent"), version.Title));
            return;
        }
        SwitchToVersion(repository, version);
    }

    private void BackButton_Click(object sender, RoutedEventArgs args) => GoBack();

    private void Refresh_Click(object sender, RoutedEventArgs args)
    {
        Reload();
        Notice(_loc("repoManageRefreshed"));
    }

    private void ChooseRepository_Click(object sender, RoutedEventArgs args) =>
        RepositoryPickerRequested?.Invoke(this, EventArgs.Empty);

    private void SwitchVersion_Click(object sender, RoutedEventArgs args)
    {
        if (_level == Level.Versions)
        {
            GoBack();
            return;
        }
        EnterVersions(_focusRepo);
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs args)
    {
        var repository = _repositories.FirstOrDefault(entry => Same(entry.Repo, _focusRepo));
        if (repository is null)
            return;
        if (repository.FolderMissing)
        {
            Notice(_loc("repoManageFolderMissing"));
            return;
        }
        LauncherPaths.RevealInExplorer(repository.PrimaryDirectory);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs args)
    {
        if (!_ready)
            return;
        string? previous = (List.SelectedItem as LauncherRepositoryPickerItem)?.Key;
        RebuildRows();
        if (previous is not null)
            TryRestore(previous);
    }

    // ---------------------------------------------------------------- 键盘

    private void Pane_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        bool inList = IsFocusInList();
        bool inSearch = ReferenceEquals(FocusedElement(), SearchBox);

        switch (args.Key)
        {
            // 列表里 ↑↓ 归 ListView；吃掉事件只为到边界时不要把焦点送出列表。
            // 焦点在下方详情卡的按钮上时，↑↓ 回到列表，别让设置页把它当成"换分类"。
            case VirtualKey.Up:
            case VirtualKey.Down:
                args.Handled = true;
                if (!inList)
                    FocusList();
                return;
            case VirtualKey.Home:
            case VirtualKey.End:
            case VirtualKey.PageUp:
            case VirtualKey.PageDown:
                // 焦点不在列表里时这几个键没有意义，忽略即可。
                return;
            case VirtualKey.Escape:
            case VirtualKey.Back:
                if (inSearch || _level != Level.Versions)
                    return;
                args.Handled = true;
                GoBack();
                return;
            case VirtualKey.Left:
                if (inSearch)
                    return;
                if (_level == Level.Versions)
                {
                    args.Handled = true;
                    GoBack();
                    return;
                }
                if (inList)
                    args.Handled = true;
                else
                    MoveActionFocus(-1);
                return;
            case VirtualKey.Right:
                if (inSearch)
                    return;
                if (_level != Level.Repositories)
                    return;
                if (inList && List.SelectedItem is LauncherRepositoryPickerItem item)
                {
                    args.Handled = true;
                    Activate(item);
                    return;
                }
                MoveActionFocus(1);
                return;
        }
    }

    /// <summary>详情卡里的动作按钮之间用 ←→ 走：它们是一行按钮，不是列表行。</summary>
    private void MoveActionFocus(int direction)
    {
        Control[] candidates = [OpenFolderButton, SwitchVersionButton, DeleteShadersCheckBox, UninstallButton];
        var stops = candidates.Where(control => control.Visibility == Visibility.Visible && control.IsEnabled).ToArray();
        var focused = FocusedElement() as Control;
        int index = Array.FindIndex(stops, control => ReferenceEquals(control, focused));
        if (index < 0)
            return;
        int next = index + direction;
        if (next < 0 || next >= stops.Length)
            return;
        stops[next].Focus(FocusState.Keyboard);
    }

    private bool IsFocusInList()
    {
        var node = FocusedElement();
        while (node is not null && !ReferenceEquals(node, this))
        {
            if (ReferenceEquals(node, List))
                return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private DependencyObject? FocusedElement() =>
        XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as DependencyObject : null;

    private void FocusList()
    {
        if (_items.Count == 0)
            return;
        if (List.SelectedIndex < 0)
            List.SelectedIndex = 0;
        if (!List.Focus(FocusState.Keyboard))
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                () => List.Focus(FocusState.Keyboard));
    }

    // ---------------------------------------------------------------- 行渲染

    private void List_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue)
            return;
        args.ItemContainer.CornerRadius = RowCorner;
        if (args.Item is LauncherRepositoryPickerItem item)
        {
            AutomationProperties.SetAutomationId(args.ItemContainer, item.AutomationId);
            AutomationProperties.SetName(args.ItemContainer, item.AutomationName);
        }
    }

    // ---------------------------------------------------------------- 目录 / 站点目录

    private static IEnumerable<string> ShaderDirectoriesFor(LauncherSettings settings, string repo, string version)
    {
        // 两套真实的缓存位置：预编译按端口一个目录（PortCacheDir），版本契约按 repo/版本一个目录。
        // shared 模式下 PortCacheDir 就是"所有仓库共用的根"，卸载单个仓库绝不能删它。
        if (repo.Length > 0 && settings.Precompile.CacheMode == "perPort")
            yield return LauncherPrecompile.PortCacheDir(settings, repo);
        if (repo.Length > 0 && version.Length > 0)
            yield return settings.ShaderDirFor(repo, version);
    }

    /// <summary>站点仓库目录：标题 / 图标 / "有没有更新" 都靠它，拿不到就退回仓库 id。</summary>
    private async Task FetchCatalogAsync()
    {
        if (_fetching || _catalog is not null)
            return;
        _catalog ??= LauncherRuntime.RepositoryCatalog;
        if (_catalog is not null)
            return;
        _fetching = true;
        try
        {
            var downloader = new RepositoryDownloader(LauncherHttpAccess.Client);
            _catalog = await downloader.FetchCatalogAsync(CancellationToken.None).ConfigureAwait(true);
            LauncherRuntime.RepositoryCatalog = _catalog;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or TaskCanceledException or UnauthorizedAccessException)
        {
            LauncherLog.Write("repository", $"本地仓库页读取站点目录失败：{error.Message}");
        }
        finally
        {
            _fetching = false;
        }

        if (_catalog is not null)
            Reload(scanDisk: false);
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

    private static string NewestCatalogVersion(RepositoryRecord? record) =>
        record?.Versions
            .OrderByDescending(version => LauncherVersionNames.TryParse(version.Name, out var stamp)
                ? (stamp.Date, stamp.Ordinal)
                : (LauncherVersionNames.ParseTime(version.BuiltAt), 0))
            .Select(version => version.Name)
            .FirstOrDefault() ?? string.Empty;

    private static string BuiltAtOf(RepositoryRecord? record, string version) =>
        record?.Versions.FirstOrDefault(entry => Same(entry.Name, version))?.BuiltAt ?? string.Empty;

    /// <summary>
    /// 版本名的展示写法与首页面板一致：<c>20261203_1</c> → <c>2026-12-03 第1次构建</c>；
    /// 不符合规律的名字原样显示。直接复用面板的静态方法，两处文案永远一致。
    /// </summary>
    private string DescribeVersion(string version, string builtAt) =>
        LauncherRepositoryPickerPanel.DescribeVersion(_launcherText, version, builtAt);

    private string VersionLabelOf(LocalRepository repository)
    {
        var current = repository.Versions.FirstOrDefault(version => version.Current);
        if (current is not null)
            return current.Title;
        return repository.CurrentVersion.Length > 0
            ? DescribeVersion(repository.CurrentVersion, string.Empty)
            : _loc("repoManageVersionUnknown");
    }

    private static string FormatTime(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "—";
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
            out DateTime parsed)
            ? parsed.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture)
            : value;
    }

    private static bool MatchesSearch(LauncherRepositoryPickerItem item, string query) =>
        item.Title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        item.Repo.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        item.Version.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        item.Summary.Contains(query, StringComparison.OrdinalIgnoreCase);

    private static (DateTime Date, int Ordinal) VersionOrder(LocalVersion version) =>
        LauncherVersionNames.TryParse(version.Version, out var stamp)
            ? (stamp.Date, stamp.Ordinal)
            : (LauncherVersionNames.ParseTime(version.InstalledAt), 0);

    private static bool Same(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    // ---------------------------------------------------------------- 提示 / 主题

    private void Notice(string message)
    {
        NoticeText.Text = message;
        NoticeText.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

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

    /// <summary>状态色与首页一致：已部署走系统成功色，有更新 / 缺失走警示色。</summary>
    private Brush StatusBrush(bool installed, bool warning)
    {
        string key = warning
            ? "SystemFillColorCautionBrush"
            : installed ? "SystemFillColorSuccessBrush" : string.Empty;
        return key.Length > 0 ? LookupBrush(key) ?? _mutedBrush : _mutedBrush;
    }

    private Brush StatusBackground(bool installed, bool warning)
    {
        Brush color = StatusBrush(installed, warning);
        if (color is not SolidColorBrush solid)
            return _cardBrush;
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

    private static ImageSource? LoadIcon(string path) => LauncherRepositoryPickerPanel.LoadIcon(path);

    private CornerRadius FieldCorner => _rounded ? new CornerRadius(7) : new CornerRadius(0);
    private CornerRadius RowCorner => _rounded ? new CornerRadius(6) : new CornerRadius(0);
    private CornerRadius ChipCorner => _rounded ? new CornerRadius(4) : new CornerRadius(0);
    private CornerRadius FrameCorner => _rounded ? new CornerRadius(6) : new CornerRadius(0);

    internal void AnimateEntrance(bool reduceMotion)
    {
        _entranceStoryboard?.Stop();
        _entranceStoryboard = null;
        if (reduceMotion)
        {
            PaneBody.Opacity = 1;
            PaneMotion.Y = 0;
            return;
        }

        PaneBody.Opacity = 0;
        PaneMotion.Y = 8;
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation
        {
            To = 1,
            Duration = TimeSpan.FromMilliseconds(230),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fade, PaneBody);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);
        var move = new DoubleAnimation
        {
            To = 0,
            Duration = TimeSpan.FromMilliseconds(290),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(move, PaneMotion);
        Storyboard.SetTargetProperty(move, "Y");
        storyboard.Children.Add(move);
        _entranceStoryboard = storyboard;
        storyboard.Begin();
    }
}
