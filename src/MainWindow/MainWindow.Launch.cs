using System.Diagnostics;
using System.Globalization;
using System.IO;
using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;

namespace LauncherVI;

public sealed partial class MainWindow
{
    private Process? _gameProcess;
    private Process? _watchedGameProcess;
    private readonly HashSet<Process> _forceStoppedProcesses = new(ReferenceEqualityComparer.Instance);
    private CancellationTokenSource? _launchCancellation;
    /// <summary>最近一次从目录接口读到的仓库目录，启动/预编译从这里取 version.json 契约。</summary>
    private RepositoryCatalog? _repositoryCatalog;
    private bool _launchInFlight;
    /// <summary>启动流程代次：60 秒强制复位时自增，让过期流程的收尾不再动共享状态。</summary>
    private int _launchFlowGeneration;
    private bool _forceStoppedByUser;
    private Storyboard? _forceStopStoryboard;
    private LauncherJob? _launchJob;
    private DateTime? _launchFlowStartedAt;

    /// <summary>
    /// 瞬时 / 一次性提示（启动中、已取消、缺游戏目录…）：盖住三段状态行。
    /// null 表示显示「构建版本 · 游戏路径 · 预热状态」，见 <see cref="ComposeLaunchStatus"/>。
    /// </summary>
    private string? _launchHintOverride;

    /// <summary>
    /// 这条提示要一直留着（预检拦下启动就是这么用的），别被下一次状态重算冲掉。
    /// 换仓库或再点一次启动时才清。
    /// </summary>
    private bool _launchHintSticky;

    /// <summary>本次会话日志写入自检的结果：false = 日志落不了盘，界面要明说（issue #43 第 5 条）。</summary>
    private bool _launchLogBroken;

    /// <summary>数据根 / 配置 / 部署清单这一组诊断只写一次，别每次刷状态都往日志里灌。</summary>
    private bool _launchDiagnosticsLogged;

    // 端口回执一分多钟才来一行，计时不能靠它驱动：这里用独立秒表每秒刷新一次副标题。
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _stageTimer;
    private DateTime _stageStartedAt;
    private string _stageCaption = string.Empty;

    /// <summary>按钮进度的分段：部署 0–20、校验落地 20–30、着色器 30–95、启动 95–100。</summary>
    private const double DeployBandEnd = 20;
    private const double VerifyBandEnd = 30;
    private const double ShaderBandEnd = 95;

    /// <summary>闪电（MDL2/Fluent 同码位，E945）：这一步包含着色器编译。</summary>
    private const string FlashGlyph = "\uE945";
    /// <summary>文件夹（E8B7）：还没选游戏目录时按钮上就是这个图标，点它去选目录。</summary>
    private const string FolderGlyph = "\uE8B7";

    /// <summary>
    /// Point the repository selector at the current catalogue choice and render that
    /// project's icon, name and status on the shell button. The list itself lives in
    /// <see cref="LauncherRepositoryPickerPanel"/>, which draws the archive content.
    /// </summary>
    private void RefreshRepositoryList() => RefreshRepositoryList(deferPanelLoad: false);

    private void RefreshRepositoryList(bool deferPanelLoad)
    {
        _launchHintSticky = false;   // 换了仓库/版本：上一次的预检提示不再适用
        var settings = LauncherRuntime.Settings;
        string? priorId = RepositoryPicker.SelectedRepository;
        if (priorId is null && settings.Ui.SelectedRepo.Length > 0)
            priorId = settings.Ui.SelectedRepo;

        string priorVersion = RepositoryPickerPanel.SelectedVersion;
        if (priorVersion.Length == 0)
            priorVersion = settings.Ui.SelectedVersion;

        if (deferPanelLoad)
            RepositoryPickerPanel.AdoptSelection(priorId ?? string.Empty, priorVersion);
        else
            RepositoryPickerPanel.Load(priorId, priorVersion);
        RenderRepositorySelection();
        UpdateLaunchHint();
        UpdateLaunchAvailability();
    }

    /// <summary>
    /// 进度的"心跳闸门"：端口的回执不是每秒都变（Darner 的着色器计数 1~2 分钟才跳一次），
    /// 数字一停超过 4 秒就把进度条切成不确定动画，避免看起来像卡死。
    /// </summary>
    private double? GateProgress(string key, double percent)
    {
        lock (_progressGate)
        {
            if (!string.Equals(key, _lastProgressKey, StringComparison.Ordinal))
            {
                _lastProgressKey = key;
                _lastProgressChangeAt = DateTime.UtcNow;
                return percent;
            }
            return (DateTime.UtcNow - _lastProgressChangeAt).TotalSeconds > 4 ? null : percent;
        }
    }

    private readonly object _progressGate = new();
    private string _lastProgressKey = string.Empty;
    private DateTime _lastProgressChangeAt = DateTime.UtcNow;
    private int _larpPipelinePeak;

    /// <summary>
    /// 游戏自己启动阶段的回执（着色器缓存命中数、file x of y）也显示在加载动画上：
    /// 进度压在 95–99 之间，别让人对着一个不动的 95% 干等。
    /// </summary>
    /// <summary>
    /// 端口启动阶段值得给用户看的日志关键点（原样显示，不翻译）：
    /// 图形设备就绪、DLSS 缺文件、预热完成、真正开始进游戏、以及错误行。
    /// </summary>
    private static readonly string[] StartupHighlights =
    [
        "D3D12 device ready",
        "running without DLSS",
        "no NVIDIA files",
        "Shaders preloaded in",
        "Starting the game",
        "error:",
        "cannot",
        "failed",
    ];

    private void ApplyGameStartupLine(string line)
    {
        if (line.Length == 0)
            return;

        // 先看有没有值得显示的日志关键点：这些比数字更能说明"现在在干什么"。
        foreach (string marker in StartupHighlights)
        {
            if (!line.Contains(marker, StringComparison.OrdinalIgnoreCase))
                continue;
            string caption = line.Length > 90 ? line[..90] + "…" : line;
            double? shownPercent = GateProgress(caption, ShaderBandEnd + 1);
            DispatcherQueue.TryEnqueue(() => SetGameLaunchLoadingStatus(caption, shownPercent));
            return;
        }

        if (LauncherPrecompileParsing.ParseLarpQueued(line) is { Queued: > 0 } larpQueued)
        {
            int peak = Math.Max(Interlocked.CompareExchange(ref _larpPipelinePeak, 0, 0), larpQueued.Queued);
            Interlocked.Exchange(ref _larpPipelinePeak, peak);
            string caption = string.Format(CultureInfo.CurrentCulture, _text.Get("launchPipelineFormat"), 0, peak);
            double? shownLarp = GateProgress($"larp-pipeline 0/{peak}", ShaderBandEnd + 1);
            DispatcherQueue.TryEnqueue(() => SetGameLaunchLoadingStatus(caption, shownLarp));
            return;
        }

        if (LauncherPrecompileParsing.ParseLarpBeingMade(line) is { } larpRemaining)
        {
            int peak = Math.Max(Interlocked.CompareExchange(ref _larpPipelinePeak, 0, 0), larpRemaining);
            Interlocked.Exchange(ref _larpPipelinePeak, peak);
            if (peak > 0)
            {
                int done = Math.Max(0, peak - larpRemaining);
                double pct = Math.Clamp(done * 100.0 / peak, 0, 100);
                string caption = string.Format(CultureInfo.CurrentCulture, _text.Get("launchPipelineFormat"), done, peak);
                double pipelinePercent = ShaderBandEnd + pct * (99 - ShaderBandEnd) / 100;
                double? shownLarp = GateProgress($"larp-pipeline {done}/{peak}", pipelinePercent);
                DispatcherQueue.TryEnqueue(() => SetGameLaunchLoadingStatus(caption, shownLarp));
                return;
            }
        }

        // 管线预热是游戏自己打的另一支回执（`1,400 of 74,416 pipelines (1 %) about 85 min left`），
        // ParseProgress 认不出来。不在这里单独处理的话，加载界面会一直停在着色器计数上。
        if (LauncherPrecompile.ParsePipelines(line) is { } pipeline)
        {
            string caption = string.Format(CultureInfo.CurrentCulture, _text.Get("launchPipelineFormat"),
                pipeline.Done, pipeline.Total);
            if (pipeline.MinutesLeft is { } minutes)
                caption += $"（约剩 {minutes} 分钟）";
            double pipelinePercent = ShaderBandEnd + Math.Clamp(pipeline.Percent, 0, 100) * (99 - ShaderBandEnd) / 100;
            double? shownPipeline = GateProgress($"pipeline {pipeline.Done}/{pipeline.Total}", pipelinePercent);
            DispatcherQueue.TryEnqueue(() => SetGameLaunchLoadingStatus(caption, shownPipeline));
            return;
        }

        var parsed = LauncherPrecompile.ParseProgress(line);
        var counts = LauncherPrecompile.ParseCounts(line);
        if (parsed is null && counts is null)
            return;

        double percent = parsed is { } progress
            ? ShaderBandEnd + Math.Clamp(progress.Percent, 0, 100) * (99 - ShaderBandEnd) / 100
            : ShaderBandEnd + 1;
        string text = counts is { Total: > 0 } counter
            ? string.Format(CultureInfo.CurrentCulture, _text.Get("launchShaderFormat"), counter.Current, counter.Total)
            : _text.Get("launchStarting");
        double? shown = GateProgress(counts is { } gate ? $"{gate.Current}/{gate.Total}" : text, percent);
        DispatcherQueue.TryEnqueue(() => SetGameLaunchLoadingStatus(text, shown));
    }

    /// <summary>等游戏窗口出现（最久 120 秒）；进程先退出就直接返回，交给退出监控处理。</summary>
    private static async Task WaitForGameReadyAsync(Process process, CancellationToken token)
    {
        var deadline = DateTime.UtcNow.AddSeconds(120);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                if (process.HasExited)
                    return;
                process.Refresh();
                if (process.MainWindowHandle != IntPtr.Zero)
                    return;
                await Task.Delay(250, token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (InvalidOperationException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// 目录刷新后记住的版本已经不存在、被面板清掉时重算按钮与副标题：
    /// 否则副标题还写着旧版本，按钮永远停在「切换版本」。
    /// </summary>
    private void RefreshSelectionAfterCatalog()
    {
        RenderRepositorySelection();
        UpdateLaunchHint();
        UpdateLaunchAvailability();
        PersistSelectedRepository();
    }

    private void RenderRepositorySelection()
    {
        string repo = RepositoryPickerPanel.SelectedRepo;
        string placeholder = _text.Get("repository");
        if (repo.Length == 0)
            RepositoryPicker.ShowSelection(null, string.Empty, string.Empty, string.Empty, placeholder);
        else if (repo == CustomRepositoryId)
            RepositoryPicker.ShowSelection(repo, _text.Get("customRepository"),
                Path.GetFileName(LauncherRuntime.Settings.Ui.CustomRepositoryExecutable), string.Empty, placeholder);
        else
        {
            var project = LauncherRuntime.Catalog.Find(repo);
            // 折叠状态下只显示 作者/repo：中文标题太长，主界面这一格放不下；
            // 中文标题仍然留在下面那行说明里。
            RepositoryPicker.ShowSelection(repo, repo,
                DescribeRepositoryDetail(repo), project?.IconPath ?? string.Empty, placeholder);
        }

        // 当前选中的仓库有没有更新的构建：角标跟着选中项走，不看别的仓库。
        string? latest = LauncherRuntime.Settings.Updates.LastResult?.Updates
            .FirstOrDefault(candidate => string.Equals(candidate.Repo, repo, StringComparison.OrdinalIgnoreCase))
            ?.LatestVersion;
        bool newer = latest is { Length: > 0 }
            && LauncherRuntime.Settings.FindInstalled(repo) is { } installed
            && !string.Equals(installed.Version, latest, StringComparison.OrdinalIgnoreCase);
        RepositoryPicker.SetUpdateAvailable(newer);
    }

    /// <summary>
    /// 按钮副标题：选过构建日期就显示「2026-12-03 第1次构建」，
    /// 没有构建日期时退回仓库自己的状态文案。
    /// </summary>
    private string DescribeRepositoryDetail(string repo)
    {
        string version = RepositoryPickerPanel.SelectedVersion;
        return version.Length > 0
            ? LauncherRepositoryPickerPanel.DescribeVersion(_text, version, string.Empty)
            : DescribeRepositoryStatus(repo);
    }

    private string DescribeRepositoryStatus(string repo)
    {
        var installed = LauncherRuntime.InstalledFor(repo);
        if (installed is not null)
            return string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryRowInstalled"), installed.Version);

        var project = LauncherRuntime.Catalog.Find(repo);
        if (project is { Deployable: true })
            return project.Stars > 0
                ? string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryRowAvailable"), project.Stars)
                : _text.Get("repositoryRowAvailableNoStars");
        return _text.Get("repositoryRowUnavailable");
    }

    private string? SelectedRepository => RepositoryPicker.SelectedRepository;

    /// <summary>缓存目录里编译好的着色器属于哪个版本（空 = 还没编译过）。</summary>
    // 「已翻译」「这个版本契约声明无需预编译」以及「未开版本隔离且本地缓存已有可复用产物」都算就绪，
    // 避免仓库升级后明明本地缓存还在、按钮却误退回「编译着色器」。
    private bool ShadersReady(string repo, string version)
    {
        var settings = LauncherRuntime.Settings;
        if (settings.ShadersUsable(repo, version))
            return true;
        if (VersionFor(repo, version) is { ShaderCache.Supported: false })
            return true;
        if (settings.Precompile.CacheMode != "perPort" && HasReusableLocalCache(settings, repo))
            return true;
        return false;
    }

    private static bool HasReusableLocalCache(LauncherSettings settings, string repo)
    {
        string cacheDir = LauncherPrecompile.PortCacheDir(settings, repo);
        return LauncherPipelineWarmup.HasReusableCache(cacheDir, LauncherPipelineWarmup.IsLarpRepo(repo));
    }

    /// <summary>
    /// 端口只把管线写进它自己配置的缓存目录，而这个目录和启动器算出来的可能不是同一个
    /// （契约的默认值、per-port 子目录、用户改过的着色器位置）。候选目录都探一遍，
    /// 谁先有产出就算谁的，免得"明明预热过了还每次重跑"。
    /// </summary>
    private static IEnumerable<string> PipelineWarmupDirs(LauncherSettings settings, string repo)
    {
        // 只认端口真正的缓存根。
        // 这里曾经把 <游戏目录>\cache\pipelines 放在最前面，结果别的启动器留下的
        // warm-done.txt（2.1 MB）会被当成「我们已经预热完了」，直接跳过预热。
        // 现在端口有自己的私有缓存根，索引与台账都在那里，别处的台账不算数。
        var candidates = new List<string>
        {
            settings.PipelineWarmupDir(repo),
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string candidate in candidates)
        {
            string full;
            try
            {
                full = Path.GetFullPath(candidate);
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }
            if (seen.Add(full))
                yield return full;
        }
    }

    /// <summary>
    /// 端口在磁盘上到底有没有留下管线产出。判据是白名单（<see cref="LauncherPipelineWarmup"/>）：
    /// 只认 <c>warm-done.txt</c> 有内容，或者 <paramref name="sinceUtc"/>（本次预编译的开始时间）
    /// 之后写出的 <c>host-pipelines.bin</c>。
    /// <para>
    /// 曾经这里是黑名单：<c>pipelines</c> 目录里除了三本台账，非空的文件全算产物 —— 而 Darner 的
    /// 那个目录里剩下的全是索引/输入（<c>known-pipelines.bin</c> 53 MB、<c>adapters</c> 1 B、
    /// <c>static-samplers.txt</c>……）。玩家玩过一局、端口刚写下清单就判「已预热」，这一版从此
    /// 再也不跑 <c>preload --all</c>，管线全在游戏里现编译。
    /// </para>
    /// 判断依据是磁盘而不是进程退出码：<c>preload --all</c> 只预热"已知"管线，而"已知"只来自
    /// 之前运行留下的清单，所以第一次跑必然是 0 条、退出码照样是 0。
    /// </summary>
    private static LauncherPipelineWarmup.WarmOutput PipelineWarmupOutput(LauncherSettings settings, string repo,
        DateTime? sinceUtc = null) =>
        LauncherPipelineWarmup.Output(PipelineWarmupDirs(settings, repo), sinceUtc, LauncherPipelineWarmup.IsLarpRepo(repo));

    private static bool PipelineWarmupPending(LauncherJob job, LauncherSettings settings, string repo, string version)
    {
        bool isLarp = LauncherPipelineWarmup.IsLarpRepo(repo);
        // 上一趟管线预热如果中途取消/异常退出，不能拿半截 warm-done.txt 冒充「已完成」。
        bool pipelineInterrupted = LauncherPipelineWarmup.HasPipelineIncompleteMarker(
            LauncherPrecompile.PortCacheDir(settings, repo));
        // 1) 端口的预热台账已经有内容（Darner: warm-done.txt；larp: warm-manifest-v1.bin / blobs）。
        //    对 larp 而言，如果管线清单（drawn-pipelines.txt / created-pipelines.bin）在本次发生了变化，
        //    仍应继续走第 3 步补热新增管线，而不是被旧的 blobs 永久挡住。
        var index = settings.CurrentPipelineIndex(repo);
        bool indexChanged = index.Exists && settings.RecordedPipelineIndex(repo, version) != index;
        if (!pipelineInterrupted && (!isLarp || !indexChanged))
        {
            var done = LauncherPipelineWarmup.Output(PipelineWarmupDirs(settings, repo), null, isLarp);
            if (done.Produced)
            {
                if (!settings.IsPipelineWarm(repo, version))
                {
                    settings.MarkPipelineWarmed(repo, version);
                    LauncherRuntime.Save();
                    job.Log($"端口已写下 {done.Evidence}（{done.Dir}），记为管线已预热");
                }
                return false;
            }
        }

        if (pipelineInterrupted)
        {
            job.Log("上次管线预热中途中断，本次接着补完剩余管线");
            return true;
        }

        // 2) 记过、且那时的索引和现在一模一样 → 这一版的预热仍然算数。
        if (settings.IsPipelineWarm(repo, version))
            return false;

        // 3) 索引出现了（或又变了）：管线清单是玩出来的（或刚合并社区种子），现在才真的能预热。
        //    不看尝试上限 —— 以前的空跑全发生在「没有索引」的时候，那是环境问题，
        //    不该把额度吃光，更不该让玩家停在「已经预热过」的假象里。
        if (indexChanged)
        {
            string indexName = isLarp
                ? $"{LauncherPipelineWarmup.LarpDrawnPipelinesFile} / {LauncherPipelineWarmup.LarpCreatedPipelinesFile}"
                : LauncherPipelineWarmup.IndexFile;
            job.Log("缓存目录里已有管线索引 "
                    + $"{indexName}（{index.Size.ToString("N0", CultureInfo.InvariantCulture)} 字节）"
                    + "，本次补跑预热");
            return true;
        }

        // 4) 索引没变、也没产出过：按次数封顶，别每次启动都空转一遍几万条着色器。
        int attempts = settings.PipelineWarmAttempts(repo, version);
        if (attempts >= LauncherSettings.PipelineWarmAttemptLimit)
        {
            job.Log("管线预热已达尝试上限，本次跳过；再玩一局、索引变了会再补一次");
            return false;
        }

        job.Log($"着色器已翻译，管线尚未预热（第 {attempts + 1}/{LauncherSettings.PipelineWarmAttemptLimit} 次尝试）");
        return true;
    }

    // ---------------------------------------------------------------- 启动前预检（issue #39 / #43）

    /// <summary>
    /// 这条启动链路真的要外部游戏路径吗：看契约（version.json）里有没有引用
    /// <c>{gameExe}</c> / <c>{gameDir}</c>，没有契约才回落到适配清单的参数模板。
    /// 不需要外部游戏的端口不受预检影响 —— 那是「不该被要求配游戏目录」的那一半。
    /// </summary>
    private bool LaunchNeedsGamePath(string repo, string version, LauncherAdapter? adapter) =>
        ContractNeedsGamePath(repo, version, adapter) ?? false;

    /// <summary>
    /// 契约 / 适配清单说这个端口要不要游戏路径。<c>null</c> = 两边都查不到（目录还没拉到、
    /// 也不是适配清单里的仓库），此时无法判断 —— 状态行按"可能就是缺游戏目录"提示，
    /// 但启动预检不会拿它去拦人。
    /// </summary>
    private bool? ContractNeedsGamePath(string repo, string version, LauncherAdapter? adapter)
    {
        if (version.Length > 0 && _repositoryCatalog?.Find(repo) is { } project)
        {
            RepositoryVersion? contract = project.Versions.FirstOrDefault(item =>
                string.Equals(item.Name, version, StringComparison.OrdinalIgnoreCase));
            if (contract is not null)
                return LauncherVersionContract.NeedsGamePath(contract);
        }
        if (adapter is not null)
            return AdapterNeedsGamePath(adapter);
        return null;
    }

    /// <summary>适配清单里的参数模板 / 环境变量有没有引用游戏路径（契约缺失时的兜底）。</summary>
    private static bool AdapterNeedsGamePath(LauncherAdapter? adapter)
    {
        if (adapter is null)
            return false;

        if (adapter.Launch is { } launch)
        {
            if (TemplateNeedsGamePath(launch.ArgsTemplate) || TemplateNeedsGamePath(launch.AlwaysArgs))
                return true;
            if (launch.Env.Values.Any(LauncherVersionContract.ReferencesGamePlaceholder))
                return true;
        }

        if (adapter.Preload is { } preload)
        {
            if (TemplateNeedsGamePath(preload.ArgsTemplate))
                return true;
            if (preload.Env.Values.Any(LauncherVersionContract.ReferencesGamePlaceholder))
                return true;
        }

        return false;
    }

    private static bool TemplateNeedsGamePath(IEnumerable<LaunchTemplateItem> items)
    {
        foreach (LaunchTemplateItem item in items)
        {
            if (LauncherVersionContract.ReferencesGamePlaceholder(item.Literal)
                || LauncherVersionContract.ReferencesGamePlaceholder(item.Value))
                return true;
            if (item.Args is { } nested && TemplateNeedsGamePath(nested))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 启动前预检游戏路径。缺失时只在界面上提示去「设置 → 游戏目录」并返回 false ——
    /// 调用方据此直接结束这次启动，端口进程一个都不拉。
    /// <para>
    /// 游戏程序在、归档不在时走另一条收尾：归档是端口启动的硬条件（缺一个就 exit 1），
    /// 而「游戏目录选到了包的外层」这件事只有启动器这边能说清楚，所以直接弹窗，
    /// 不再让用户等一轮预编译 / 预热之后只拿到一句「代码 1」。
    /// </para>
    /// </summary>
    private async Task<bool> PreflightGamePathAsync(LauncherJob job, string repo, LauncherAdapter? adapter)
    {
        var settings = LauncherRuntime.Settings;
        string wanted = RepositoryPickerPanel.SelectedVersion;
        string version = wanted.Length > 0
            ? wanted
            : LauncherRuntime.InstalledFor(repo)?.Version ?? string.Empty;

        if (!LaunchNeedsGamePath(repo, version, adapter))
        {
            // 契约里没有 {gameExe}/{gameDir}：这个端口不需要外部游戏，不拿游戏目录去拦它。
            job.Log("启动前预检：契约没有引用游戏路径，跳过游戏目录检查");
            return true;
        }

        if (!ArchiveCheckDisabled(settings.Params))
            await ResolveNestedGameDirectoryAsync(job).ConfigureAwait(true);
        if (LauncherRuntime.GameReady())
        {
            string? archiveError = await DescribeArchiveProblemAsync(job).ConfigureAwait(true);
            if (archiveError is not null)
            {
                // 端口还没拉起来：任务标记失败 + 应用内错误框，和缓存预检失败同一条收尾。
                job.Finish(LauncherJobState.Failed, null, archiveError);
                await FailAsync(_text.Get("launchGameArchivesTitle"), archiveError).ConfigureAwait(true);
                return false;
            }
            job.Log($"启动前预检：游戏目录就绪 {settings.GameDir}");
            return true;
        }

        bool empty = string.IsNullOrWhiteSpace(settings.GameDir);
        string detail = empty
            ? "未设置游戏目录"
            : $"游戏目录里找不到游戏程序（gameDir={settings.GameDir}，gameExe={(settings.GameExe.Length > 0 ? settings.GameExe : LauncherScan.GameExeName)}）";
        job.Log($"启动前预检未通过：{detail}；这份契约的启动参数引用了游戏路径，"
                + "端口没有它就会在自己的目录里找游戏然后退出。请到「设置 → 游戏目录」里指定。", "error");
        // 留在这里直到用户处理：状态行本身也会写「游戏目录未设置（设置 → 游戏目录）」，
        // 这条只是把"你刚点的这一下为什么没动"当场说清楚。
        SetLaunchHintSticky(_text.Get(empty ? "launchGameDirMissingHint" : "launchGameDirInvalidHint"));
        return false;
    }

    /// <summary>
    /// 归档预检：游戏程序在、<c>.rpf</c> 不在旁边时返回要说给用户的话；能继续启动时返回 null。
    /// <para>
    /// 端口（Darner / VIctory）只在游戏 exe 旁边找归档，缺一个就自己 exit 1，
    /// 用户看到的是「游戏异常退出（代码 1）」。这里把同一件事提前判掉，并指出
    /// 整套归档其实在哪一层 —— 常见原因是解压时多套了一个文件夹。
    /// </para>
    /// <para>
    /// 用户在启动参数里显式关掉端口的归档检查（<c>--set DARNER_ARCHIVE_CHECK=0</c>）
    /// 时不拦：那是给知道自己目录结构的用户留的口子，端口本身也认这个开关。
    /// </para>
    /// </summary>
    private async Task<string?> DescribeArchiveProblemAsync(LauncherJob job)
    {
        var settings = LauncherRuntime.Settings;
        string gameExe = LauncherRuntime.GameExePath();
        if (gameExe.Length == 0)
            return null;

        if (ArchiveCheckDisabled(settings.Params))
        {
            job.Log("启动前预检：已用 --set DARNER_ARCHIVE_CHECK=0 关掉端口归档检查，跳过归档预检");
            return null;
        }

        LauncherGameAssets.ArchiveCheck check;
        try
        {
            // 子目录探测是真的读盘（多套两层时最坏要列几百个目录），别占 UI 线程。
            check = await Task.Run(() => LauncherGameAssets.Inspect(gameExe)).ConfigureAwait(true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            job.Log($"启动前预检：归档检查读盘失败（{error.GetType().Name} {error.Message}），跳过", "warn");
            return null;
        }

        string gameDir = Path.GetDirectoryName(gameExe) ?? settings.GameDir;
        if (check.Ok)
        {
            if (string.Equals(Path.GetFileName(gameExe), LauncherGameAssets.ScarlettExecutable, StringComparison.OrdinalIgnoreCase)
                && LauncherGameAssets.MissingArchives(gameDir).Count < LauncherGameAssets.Archives.Length)
            {
                var missingDlls = LauncherGameAssets.MissingTitleDlls(gameDir);
                if (missingDlls.Count > 0)
                {
                    job.Log($"启动前预检警告：{gameDir} 缺少 {missingDlls.Count} 个随附标题 DLL（{string.Join("、", missingDlls)}），" +
                            "运行时可能报 missing binding 并在初始化阶段崩溃", "warn");
                }
            }
            return null;
        }

        // 标题的导入表引用这 4 个随附 DLL 的导出。缺了 larp 会在绑定阶段打印
        // 「0 title, N missing」，随后在系统初始化阶段触发 0x80000003；
        // 归档的问题一并说清楚，用户才知道这一份目录到底缺什么。
        var absentDlls = LauncherGameAssets.MissingTitleDlls(gameDir);
        string dllNote = absentDlls.Count == 0
            ? string.Empty
            : "\n" + string.Format(CultureInfo.CurrentCulture, _text.Get("launchGameTitleDllsMissingFormat"),
                absentDlls.Count, string.Join("、", absentDlls), gameDir);
        if (absentDlls.Count > 0)
            job.Log($"启动前预检未通过：{gameDir} 还缺 {absentDlls.Count} 个随附标题 DLL（{string.Join("、", absentDlls)}）", "error");

        if (check.ArchiveDir.Length > 0)
        {
            job.Log($"启动前预检未通过：{gameDir} 里没有归档，整套 .rpf 在 {check.ArchiveDir}", "error");
            return string.Format(CultureInfo.CurrentCulture, _text.Get("launchGameArchivesNestedFormat"),
                check.ArchiveDir, gameDir) + dllNote;
        }

        if (check.Missing.Count == LauncherGameAssets.Archives.Length)
        {
            job.Log($"启动前预检未通过：{gameDir} 里一个游戏归档都没有", "error");
            return string.Format(CultureInfo.CurrentCulture, _text.Get("launchGameArchivesEmptyFormat"), gameDir) + dllNote;
        }

        string list = string.Join("、", check.Missing);
        job.Log($"启动前预检未通过：{gameDir} 缺 {check.Missing.Count} 个归档 —— {list}", "error");
        return string.Format(CultureInfo.CurrentCulture, _text.Get("launchGameArchivesPartialFormat"),
            check.Missing.Count, list, gameDir) + dllNote;
    }

    /// <summary>用户在启动参数里关掉了端口的归档检查吗（<c>DARNER_ARCHIVE_CHECK=0</c>）。</summary>
    private static bool ArchiveCheckDisabled(LaunchParamsSettings parameters)
    {
        foreach (var entry in LauncherLaunch.EnabledSets(parameters.ExtraSets))
        {
            if (string.Equals(entry.Name, "DARNER_ARCHIVE_CHECK", StringComparison.OrdinalIgnoreCase)
                && string.Equals(entry.Value.Trim(), "0", StringComparison.Ordinal))
                return true;
        }
        foreach (string argument in parameters.ExtraArgs)
        {
            if (string.Equals(argument.Trim(), "DARNER_ARCHIVE_CHECK=0", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 启动前预检缓存目录：建出来并试写一个文件。失败时报完整路径 + 失败在创建还是写入，
    /// 并提示可以改「着色器位置」（issue #39 建议 2 / #43 建议 2）。
    /// </summary>
    private async Task<bool> PreflightCacheDirAsync(LauncherJob job, string repo, InstalledPort installed)
    {
        var settings = LauncherRuntime.Settings;
        RepositoryVersion? version = VersionFor(repo, installed.Version);
        if (version is not null && !version.ShaderCache.Supported)
        {
            // 这个版本自己声明不用缓存：别为了一个用不到的目录拦住启动。
            job.Log("启动前预检：该版本不使用着色器缓存，跳过缓存目录检查");
            return true;
        }

        string cacheDir = LauncherPrecompile.PortCacheDir(settings, repo);
        if (cacheDir.Length == 0)
        {
            job.Log("启动前预检：没有解析出缓存目录，跳过缓存目录检查", "warn");
            return true;
        }

        job.Log($"启动前预检：试写缓存目录 {cacheDir}");
        // 探一个可移动盘 / 网络盘上可能很慢，别卡住 UI 线程。
        LauncherPrecompile.CacheProbeResult probe =
            await Task.Run(() => LauncherPrecompile.EnsureCacheWritable(cacheDir), CancellationToken.None)
                .ConfigureAwait(true);

        if (probe.Ok)
        {
            job.Log($"启动前预检：缓存目录可写 {probe.Dir}");
            return true;
        }

        string step = _text.Get(probe.Step == LauncherPrecompile.CacheProbeStep.Create
            ? "launchCacheStepCreate"
            : "launchCacheStepWrite");
        string detail = string.Format(CultureInfo.CurrentCulture, _text.Get("launchCacheFailedFormat"),
            probe.Dir, step, probe.Error);
        // 能怎么办：说清可以改「着色器位置」，别让人以为只能去提权（issue #39 建议 2 / #43 建议 2）。
        detail += "\n" + _text.Get("launchCacheHint");
        // 只有真的低完整性 / 日志写不进去时才多这一句；正常环境下弹窗里就是那几行。
        string context = DescribePermissionContext();
        if (context.Length > 0)
            detail += "\n" + context;

        job.Log($"启动前预检未通过：着色器缓存{(probe.Step == LauncherPrecompile.CacheProbeStep.Create ? "创建" : "写入")}"
                + $"失败 —— {probe.Dir}：{probe.Error}", "error");
        job.Finish(LauncherJobState.Failed, null, detail);
        await FailAsync(_text.Get("launchCacheFailedTitle"), detail).ConfigureAwait(true);
        return false;
    }

    /// <summary>
    /// 权限类失败的额外一句：低完整性 / 日志写不进去时，光说 Access is denied 谁也猜不到原因。
    /// 正常 Medium/High 且日志正常时返回空串（界面不出现任何额外提示）。
    /// </summary>
    private string DescribePermissionContext()
    {
        var lines = new List<string>();
        if (LauncherIntegrity.IsLow)
            lines.Add(_text.Get("launchLowIntegrityHint"));
        if (_launchLogBroken || LauncherLog.WriteBroken)
            lines.Add(string.Format(CultureInfo.CurrentCulture, _text.Get("launchLogUnavailableFormat"),
                LauncherLog.LogFilePath));
        return string.Join("\n", lines);
    }

    // ---------------------------------------------------------------- 状态行与诊断（三段分开）

    /// <summary>主界面副标题：构建版本 / 游戏路径 / 预热状态三段各自取值，谁都不替谁下结论。</summary>
    private string ComposeLaunchStatus()
    {
        EnsureLaunchDiagnostics();
        // 别的面板可能已经把仓库目录拉回来了：拿到就用，状态行才不会在"查不到契约"上含糊。
        _repositoryCatalog ??= LauncherRuntime.RepositoryCatalog;

        // 这两句与选没选仓库无关：低完整性 / 日志写不进去的时候，用户连仓库那一栏都可能是空的，
        // 而偏偏这两种情况才是"点了就是不动"的真正原因。
        var warnings = new List<string>();
        if (LauncherIntegrity.IsLow)
            warnings.Add(_text.Get("launchStatusLowIntegrity"));
        if (_launchLogBroken || LauncherLog.WriteBroken)
            warnings.Add(_text.Get("launchStatusLogBroken"));

        string body = SelectedRepository is not { Length: > 0 } repo
            ? _text.Get("chooseRepository")
            : ComposeRepositoryStatus(repo);

        return warnings.Count > 0 ? string.Join("\n", warnings) + "\n" + body : body;
    }

    /// <summary>
    /// 启动按钮的副标题。**非必要不显示**：正常情况下返回空串，按钮下面干干净净。
    /// 只有三类内容值得占这行位置：
    /// <list type="bullet">
    /// <item>拦得住启动的问题（没配游戏目录）</item>
    /// <item>用户主动关掉了启动预热（会影响体验，得让他知道）</item>
    /// <item>正在跑任务时的进度/提示 —— 那条走 <see cref="RenderLaunchHint"/> 的 hint 参数，不在这里</item>
    /// </list>
    /// 构建版本号以前一直挂着，但它随时可在「关于」和仓库面板看到，属于"不必要"。
    /// </summary>
    private string ComposeRepositoryStatus(string repo)
    {
        var settings = LauncherRuntime.Settings;
        var installed = LauncherRuntime.InstalledFor(repo);

        // 没部署：按钮本身就是「一键部署」，不需要再解释一句。
        if (installed is null)
            return string.Empty;

        var notes = new List<string>();
        if (string.IsNullOrWhiteSpace(settings.GameDir))
            notes.Add(_text.Get("launchStatusGameDirMissing"));
        if (!settings.Precompile.OnLaunch)
            notes.Add(_text.Get("launchStatusWarmDisabled"));

        return string.Join(" · ", notes);
    }

    /// <summary>
    /// 预热状态。原先拼在三段状态里，现在只在「启动预热被关掉」时用得上。
    /// 判定顺序：没部署 → 已就绪 → 启动预热已关 → 缺游戏目录被跳过 → 还没预热。
    /// </summary>
    private string DescribeShaderStatus(string repo, InstalledPort? installed)
    {
        if (installed is null)
            return _text.Get("launchStatusWarmNotDeployed");

        var settings = LauncherRuntime.Settings;
        if (ShadersReady(repo, installed.Version))
            return _text.Get("launchShadersReady");
        if (!settings.Precompile.OnLaunch)
            return _text.Get("launchStatusWarmDisabled");
        // 契约查得到就说实话（不需要游戏路径的端口不受影响），查不到时按"可能就是缺游戏目录"提示：
        // 宁可少说一句「已就绪」，也不能把一句没兑现的完成状态给用户。
        bool? needsGame = ContractNeedsGamePath(repo, installed.Version, LauncherRuntime.AdapterFor(repo));
        if (!LauncherRuntime.GameReady() && needsGame != false)
            return _text.Get("launchStatusWarmSkippedNoGame");
        return _text.Get("launchStatusWarmPending");
    }

    /// <summary>把状态行写进按钮副标题；<paramref name="hint"/> 为 null 时用三段状态。</summary>
    private void RenderLaunchHint(string? hint)
    {
        string text = hint ?? string.Empty;
        if (LaunchHint.Text != text)
            LaunchHint.Text = text;
        LaunchHint.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        // 按钮内容里的 TextBlock 在 UIA 树上不一定单独可读：同一句话挂到按钮的 HelpText 上，
        // 屏幕阅读器与 UI 自动化都能取到（排查问题时也靠它取证）。
        AutomationProperties.SetHelpText(LaunchButton, text);
        ToolTipService.SetToolTip(LaunchButton, DescribeDiagnostics());
    }

    /// <summary>
    /// 诊断信息（issue #39 建议 4 / #43 建议 6）：当前进程实际用着哪一套目录。
    /// 用户很容易把另一套数据目录里的版本当成「当前状态」，所以这三行必须在状态与日志里都出现。
    /// </summary>
    private static string DescribeDiagnostics() =>
        $"数据根目录：{LauncherPaths.DataDir}\n"
        + $"配置文件：{LauncherPaths.SettingsFile}\n"
        + $"部署清单：{LauncherInstalledBuilds.StoreFile}";

    /// <summary>本次会话第一次算状态时做一次：日志写入自检 + 把诊断与完整性级别写进日志。</summary>
    private void EnsureLaunchDiagnostics()
    {
        if (_launchDiagnosticsLogged)
            return;
        _launchDiagnosticsLogged = true;

        // 先自检：日志写不进去时，后面所有"失败要落盘"的话都无从谈起，界面必须知道这件事。
        _launchLogBroken = !LauncherLog.VerifyWritable("启动器启动");
        LauncherLog.Write("launch", $"{DescribeDiagnostics().Replace("\n", "；")}；{LauncherIntegrity.Describe()}");
        if (_launchLogBroken)
        {
            // 这条写不进日志也不奇怪 —— 所以它同时会在状态行里出现（ComposeLaunchStatus）。
            LauncherLog.Write("launch", $"日志写入失败：{LauncherLog.LastWriteFailure}");
        }
    }

    /// <summary>每次启动都把这套诊断写进任务日志：拉起端口之后回头翻，能确认是哪一套目录在跑。</summary>
    private void LogLaunchDiagnostics(LauncherJob job, string repo)
    {
        EnsureLaunchDiagnostics();
        foreach (string line in DescribeDiagnostics().Split('\n'))
            job.Log(line);
        job.Log($"完整性：{LauncherIntegrity.Describe()}");
        if (LauncherRuntime.Settings.GameDir.Length == 0)
            job.Log("游戏目录：未设置（「设置 → 游戏目录」）", "warn");
        else
            job.Log($"游戏目录：{LauncherRuntime.Settings.GameDir}（游戏程序：{LauncherRuntime.GameExePath()}）");
        job.Log($"选中仓库：{repo}（版本 {RepositoryPickerPanel.SelectedVersion}）");
        if (_launchLogBroken || LauncherLog.WriteBroken)
            job.Log($"日志写入失败：{LauncherLog.LastWriteFailure}（本次诊断可能只剩界面上的这几行）", "error");
    }

    /// <summary>
    /// 启动按钮是一条链：预检（游戏路径 / 缓存）→ 部署（未装 / 版本不一致）→ 编译着色器
    /// （开关打开且未编译）→ 启动。点击一次就跑完，界面上只看到按钮文案与进度在往前走。
    /// </summary>
    private async Task RunLaunchFlowAsync()
    {
        if (_closed)
            return;
        if (_launchInFlight)
        {
            // 上一次流程可能卡在收尾（隐藏加载动画失败等）没放开旗标：超时直接复位，
            // 否则按钮看着能点、点下去永远没反应。
            if (_launchFlowStartedAt is { } started && (DateTime.UtcNow - started).TotalSeconds > 60)
            {
                LauncherLog.Write("launch", "上次启动流程超过 60 秒未收尾，强制复位");
                // 先把旧流程作废再放开旗标：它下次醒过来时 finally 会因为代次不匹配而跳过状态清理，
                // 否则它会把新一轮的 _launchInFlight 反手清掉，变成两轮并行部署。
                _launchFlowGeneration++;
                try
                {
                    _launchCancellation?.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // 旧流程已经自己收过 CTS，忽略。
                }
                _launchInFlight = false;
            }
            else
            {
                return;
            }
        }
        if (SelectedRepository is not { Length: > 0 } repo)
        {
            OpenRepositoryPicker();
            return;
        }

        var settings = LauncherRuntime.Settings;
        // 适配器只用来补启动契约（参数模板 / 预编译命令）。本站仓库直接下载安装，
        // 没有适配器条目也照常部署启动，不再在这里拦下来。
        var adapter = LauncherRuntime.AdapterFor(repo);
        if (settings.Launch.SingleInstance && _gameProcess is { HasExited: false })
        {
            SetLaunchHint(_text.Get("launchAlreadyRunning"));
            return;
        }

        if (repo == CustomRepositoryId)
        {
            await LaunchCustomRepositoryAsync();
            return;
        }

        _launchInFlight = true;
        int launchGeneration = ++_launchFlowGeneration;
        _forceStoppedByUser = false;
        _launchFlowStartedAt = DateTime.UtcNow;
        _launchHintSticky = false;   // 新的一次启动尝试：上一次的预检提示不再有效
        _launchHintOverride = null;
        _seriesSRetryAttempted = false;
        Interlocked.Exchange(ref _larpPipelinePeak, 0);
        _launchCancellation = new CancellationTokenSource();
        CancellationToken token = _launchCancellation.Token;
        UpdateForceStopButton();
        await BeginGameLaunchLoadingAsync();

        var job = LauncherRuntime.Jobs.Start("launch", repo, repo);
        _launchJob = job;
        try
        {
            // 契约来自目录接口：已安装的端口不会再走安装分支，这里单独补齐一次。
            await EnsureRepositoryCatalogAsync(token).ConfigureAwait(true);
            LogLaunchDiagnostics(job, repo);

            // 启动前预检游戏路径（issue #39 / #43）：只查这份契约真的用到的路径。
            // 缺了当场提示去「设置 → 游戏目录」，绝不先把端口拉起来让它在终端里喊找不到游戏。
            if (!await PreflightGamePathAsync(job, repo, adapter).ConfigureAwait(true))
            {
                job.Finish(LauncherJobState.Failed, null, _launchHintOverride);
                return;
            }

            // 点下去之前先看清"这一步到底要做什么"：已装好、只是没编译，就走"只编译"。
            var installedBefore = LauncherRuntime.InstalledFor(repo);
            string wantedVersion = RepositoryPickerPanel.SelectedVersion;
            bool needsInstall = installedBefore is null
                || (wantedVersion.Length > 0
                    && !string.Equals(installedBefore.Version, wantedVersion, StringComparison.OrdinalIgnoreCase));
            bool shadersTranslated = installedBefore is not null && ShadersReady(repo, installedBefore.Version);
            // 翻译过一次不再翻译，但管线预热是另一件事：它得等端口攒出"已知管线"，所以有补跑窗口。
            bool pipelinesPending = false;
            if (settings.Precompile.OnLaunch && shadersTranslated && installedBefore is { } ready)
                pipelinesPending = PipelineWarmupPending(job, settings, repo, ready.Version);
            bool needsCompile = settings.Precompile.OnLaunch
                && (installedBefore is null || !shadersTranslated || pipelinesPending);

            var installed = await EnsureInstalledAsync(job, adapter, repo, token).ConfigureAwait(true);
            if (installed is null)
                return;

            // 启动前预检缓存目录：建出来再试写一次，失败就带着完整路径说清是哪一步（issue #39 / #43）。
            if (!await PreflightCacheDirAsync(job, repo, installed).ConfigureAwait(true))
                return;

            // 先确保 extras 就绪再跑预编译：larp 需要 shader-replace/、D3D12/、vcrun 以及社区预置的
            // drawn-pipelines.txt 种子，Darner 也需要 mingw-runtime，缺文件时预编译会直接失败或空转。
            if (!await EnsureExtrasAsync(job, installed, repo, token).ConfigureAwait(true))
            {
                job.Finish(LauncherJobState.Cancelled);
                SetLaunchHint(null);
                UpdateLaunchAvailability();
                return;
            }

            // extras 若刚合并了新的社区管线种子（drawn-pipelines.txt），索引指纹会变：复查一次是否需要补热。
            if (settings.Precompile.OnLaunch && !needsCompile && shadersTranslated)
            {
                pipelinesPending = PipelineWarmupPending(job, settings, repo, installed.Version);
                needsCompile = pipelinesPending;
            }

            if (needsCompile)
            {
                if (!await CompileShadersAsync(job, adapter, settings, installed, token).ConfigureAwait(true))
                    return;

                // 按钮写着「编译着色器」就只编译：不启动游戏，也不弹窗。
                // 编译完按钮会自己变成「启动游戏」。
                // 只有"这一趟本来就是为了翻译着色器"才停在这里；补管线预热的那一趟翻译早就
                // 完成了，用户点的就是「启动游戏」，不能点完什么都不发生。
                if (!needsInstall && !shadersTranslated)
                {
                    job.Finish(LauncherJobState.Done);
                    await ReturnFromLaunchLoadingAsync().ConfigureAwait(true);
                    // 编译完不写死一句「着色器已就绪」：构建 / 游戏路径 / 预热三段一起给，
                    // 缺游戏路径导致预热被跳过时，这里就不会再冒出「已就绪」（issue #43 第 4 条）。
                    UpdateLaunchHint();
                    UpdateLaunchAvailability();
                    return;
                }
            }

            // 首次启动前让用户按 version.json 的选项选一次画质/配置（一个仓库只问一次），
            // 之后随时可以在侧栏「启动参数」里改。
            if (!settings.HasLaunchProfile(repo)
                && VersionFor(repo, installed.Version) is { Settings.Count: > 0 } profileVersion)
            {
                await ReturnFromLaunchLoadingAsync().ConfigureAwait(true);
                if (!await ShowLaunchProfileDialogAsync(repo, profileVersion).ConfigureAwait(true))
                {
                    job.Finish(LauncherJobState.Cancelled);
                    SetLaunchHint(null);
                    UpdateLaunchAvailability();
                    return;
                }
                await BeginGameLaunchLoadingAsync().ConfigureAwait(true);
            }

            // 首次配置弹窗可能刚选了需要额外组件的档位，这里再幂等兜底一次。
            if (!await EnsureExtrasAsync(job, installed, repo, token).ConfigureAwait(true))
            {
                job.Finish(LauncherJobState.Cancelled);
                SetLaunchHint(null);
                UpdateLaunchAvailability();
                return;
            }

            token.ThrowIfCancellationRequested();
            StartStage(_text.Get("launchStarting"));

            // 有适配器才按它的取值修正参数；本站仓库没有适配器，参数保持原样。
            var activeParams = settings.EffectiveParamsFor(repo);
            var corrected = adapter is null
                ? []
                : LauncherLaunch.ReconcileParams(adapter, activeParams);
            if (corrected.Count > 0 && adapter is not null)
            {
                job.Log($"参数已按 {adapter.Repo} 的取值修正：{string.Join("；", corrected)}", "warn");
                LauncherRuntime.Save();
            }

            string gameExe = LauncherRuntime.GameExePath();
            string cacheDir = LauncherPrecompile.PortCacheDir(settings, repo);
            // 启动契约：version.json 的 launch 优先，缺失字段再回落适配器；设置页的启动参数同步合并进去。
            LaunchPlan? plan = null;
            string contractError = string.Empty;
            if (VersionFor(repo, installed.Version) is { } contractVersion)
                plan = LauncherLaunch.BuildContractLaunchPlan(contractVersion, settings, installed, adapter, out contractError);

            plan ??= adapter is not null
                ? LauncherLaunch.BuildLaunch(adapter, settings, installed, gameExe, cacheDir)
                : null;

            if (plan is null)
            {
                await FailAsync(_text.Get("launchFailedTitle"),
                    contractError.Length > 0 ? contractError : _text.Get("launchNoLaunchContract"))
                    .ConfigureAwait(true);
                return;
            }

            if (plan.Exe.Length == 0 || !File.Exists(plan.Exe))
            {
                await FailAsync(_text.Get("launchFailedTitle"),
                    string.Format(CultureInfo.CurrentCulture, _text.Get("launchMissingExeFormat"), installed.PortDir))
                    .ConfigureAwait(true);
                return;
            }

            if (LauncherExe.IsXboxTitle(plan.Exe))
            {
                await FailAsync(_text.Get("launchFailedTitle"), _text.Get("launchXboxTitleAsPort")).ConfigureAwait(true);
                return;
            }
            var larpGpu = LauncherLarpLaunch.IsPackage(plan.Exe) ? LauncherLarpLaunch.SelectGpu(LauncherGpuInventory.Detect()) : null;
            plan = LauncherLarpLaunch.Prepare(plan, larpGpu, gameExe, LauncherPaths.DataDir);
            var larpOutput = LauncherLarpLaunch.IsPackage(plan.Exe) ? new LauncherLarpLaunch.Output() : null;
            if (larpOutput is not null)
                await PrepareLarpShaderHeapAsync(plan, larpGpu, token).ConfigureAwait(true);

            if (activeParams.OverrideGameSettings)
            {
                var menuSynced = LauncherLaunch.SyncRuntimeMenuSettings(plan, activeParams, LauncherPaths.DataDir);
                if (menuSynced.Count > 0)
                    job.Log($"已同步 F1 菜单配置文件（防止旧保存覆盖启动参数）：{string.Join("；", menuSynced)}");
            }

            string activeSlot = settings.Saves.ActiveSlots.TryGetValue(repo, out string? repoSlot) && repoSlot.Length > 0
                ? repoSlot
                : settings.Saves.ActiveSlot;
            string runtimeSavesDir = LauncherSaves.ResolveRuntimeSavesDir(plan.Env, LauncherPaths.DataDir);
            token.ThrowIfCancellationRequested();
            var pendingSave = LauncherSaves.ApplyPendingSlot(settings, repo, runtimeSavesDir,
                () => LauncherSettingsStore.Save(settings));
            if (pendingSave is { Ok: false })
            {
                await FailAsync(_text.Get("launchFailedTitle"), pendingSave.Error ?? "同步存档失败")
                    .ConfigureAwait(true);
                return;
            }
            if (pendingSave is { Ok: true })
                job.Log($"已从选中的来源同步存档：{activeSlot} → {runtimeSavesDir}");
            else if (activeSlot.Length > 0 && runtimeSavesDir.Length > 0
                     && !LauncherSaves.ListSlots(runtimeSavesDir).Any(s => string.Equals(s.Id, activeSlot, StringComparison.OrdinalIgnoreCase)))
            {
                // Older settings only stored a slot ID. Try the configured root before discovery
                // when the game has no copy yet, and leave existing game progress alone.
                var candidates = LauncherSaves.DiscoverRoots(LauncherRuntime.Settings).Select(root => root.SavesDir)
                    .Prepend(LauncherSaves.ResolveSavesDirFor(settings, repo));
                foreach (string sourceSavesDir in candidates)
                {
                    if (!LauncherSaves.ListSlots(sourceSavesDir).Any(s => string.Equals(s.Id, activeSlot, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    var saveApplied = LauncherSaves.EnsureSlotInSavesDir(sourceSavesDir, runtimeSavesDir, activeSlot);
                    if (saveApplied.Ok)
                        job.Log($"已同步存档：{activeSlot} → {runtimeSavesDir}");
                    break;
                }
            }

            // Capture the port's output so a refusal ("invalid value for --res", a missing
            // DLL) shows up in the console and the log instead of vanishing.
            var gameJob = job;

            // 插件 Mod：在进程拉起之前把参数、环境变量和文件挂进这次启动。
            // 插件抛错只会少它这一份贡献，启动照常继续。
            var launchSession = new LaunchSessionInfo
            {
                RepositoryId = repo,
                Executable = plan.Exe,
                Arguments = plan.Args.ToArray(),
                WorkingDirectory = plan.Workdir,
                Environment = new Dictionary<string, string>(plan.Env, StringComparer.Ordinal),
            };
            if (_pluginHost is not null)
            {
                foreach (string note in _pluginHost.ApplyMods(plan, repo, repo, installed.Version))
                    job.Log(note);
                launchSession.Arguments = plan.Args.ToArray();
                launchSession.Environment = new Dictionary<string, string>(plan.Env, StringComparer.Ordinal);
                _pluginHost.NotifyLaunching(launchSession);
            }

            job.Log($"启动：{plan.Exe}");
            job.Log($"参数：{LauncherLaunch.DescribeArgv(plan.Args)}");
            job.Log(plan.Env.Count == 0
                ? "环境：继承启动器进程"
                : "环境：" + string.Join("; ", plan.Env.Select(pair => pair.Key + "=" + pair.Value)));
            foreach (string note in plan.Notes)
                job.Log($"说明：{note}");
            job.Log($"工作目录：{plan.Workdir}");
            // 日志模式：输出照样回显到这里，同时多开一个命令行窗口显示同一份内容。
            bool showConsole = settings.Ui.LogMode;
            if (showConsole)
                job.Log("日志模式：命令行窗口已打开，输出会同时显示在那里");
            _gameProcess = LauncherExe.StartTracked(plan.Exe, plan.Args, plan.Workdir, plan.Env,
                line =>
                {
                    larpOutput?.Observe(line);
                    gameJob.Log(line);
                    // 游戏自己在启动阶段也会打进度（着色器缓存、管线预热），一起塞进加载动画。
                    ApplyGameStartupLine(line);
                }, showConsole);
            if (_pluginHost is not null && _gameProcess is { } startedGame)
            {
                launchSession.ProcessId = startedGame.Id;
                _pluginHost.NotifyStarted(launchSession);
            }
            UpdateForceStopButton();
            settings.Stats.Launches++;
            settings.Stats.LastLaunchAt = DateTime.Now.ToString("o", CultureInfo.InvariantCulture);
            LauncherRuntime.Save();
            job.SetProgress(100, "started", plan.Exe);
            job.Finish();

            // 等游戏自己的窗口出来再收起动画；进程提前退出或超时就照常收尾。
            await WaitForGameReadyAsync(_gameProcess, token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();
            if (_gameProcess is null)
                return;
            await ReturnFromLaunchLoadingAsync().ConfigureAwait(true);
            SetLaunchHint(_text.Get("launchRunning"));
            _watchedGameProcess = _gameProcess;
            _ = WatchGameExitAsync(_gameProcess, plan, repo, larpOutput, larpGpu);
        }
        catch (OperationCanceledException)
        {
            job.Finish(LauncherJobState.Cancelled);
            await ReturnFromLaunchLoadingAsync().ConfigureAwait(true);
            SetLaunchHint(_text.Get(_forceStoppedByUser ? "launchForceStopped" : "launchCancelled"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                                          or ArgumentException or HttpRequestException or InvalidDataException
                                          or System.ComponentModel.Win32Exception)
        {
            job.Finish(LauncherJobState.Failed, null, error.Message);
            await FailAsync(_text.Get("launchFailedTitle"), error.Message).ConfigureAwait(true);
        }
        finally
        {
            if (launchGeneration != _launchFlowGeneration)
            {
                // 这次流程已被"超过 60 秒未收尾"判定为过期：新一轮已经开始，
                // 它自己的收尾绝不能再动共享状态（否则会把新一轮的 _launchInFlight 清掉，两轮叠着跑）。
                LauncherLog.Write("launch", "过期的启动流程收尾，跳过状态清理");
            }
            else
            {
                if (job.State is LauncherJobState.Running)
                    job.Finish(LauncherJobState.Failed);
                _launchInFlight = false;
                _forceStoppedByUser = false;
                _launchJob = null;
                StopStage();
                _launchFlowStartedAt = null;
                _launchCancellation?.Dispose();
                _launchCancellation = null;
                // 任何出口（成功 / 取消 / 异常）都要把加载态收干净，否则按钮会永久留在禁用态。
                await ReturnFromLaunchLoadingAsync().ConfigureAwait(true);
                UpdateLaunchAvailability();
                UpdateForceStopButton();
            }
        }
    }

    /// <summary>打开仓库面板（没选仓库时点击启动按钮就是这一步）。</summary>
    private void OpenRepositoryPicker()
    {
        RepositoryPicker.FocusTargetButton.Focus(FocusState.Keyboard);
        SuppressNextRepositoryPickerOpenSound();
        RepositoryPickerPanel.Show(SelectedRepository);
    }

    /// <summary>
    /// 部署段：把选中仓库的（选中或最新）版本下到一个按仓库 / 版本 / 构建隔离的目录，
    /// 校验通过后登记，同时补一条旧版启动路径需要的 InstalledPort。
    /// </summary>
    private async Task<InstalledPort?> EnsureInstalledAsync(LauncherJob job, LauncherAdapter? adapter, string repo,
        CancellationToken token)
    {
        var settings = LauncherRuntime.Settings;
        var installed = LauncherRuntime.InstalledFor(repo);
        string wanted = RepositoryPickerPanel.SelectedVersion;
        bool needsInstall = installed is null
            || (wanted.Length > 0 && !string.Equals(installed.Version, wanted, StringComparison.OrdinalIgnoreCase));
        if (!needsInstall)
            return installed;

        StartStage(_text.Get("launchDeploying"));
        var downloader = new RepositoryDownloader(LauncherHttpAccess.Client);
        RepositoryCatalog catalog;
        try
        {
            catalog = await downloader.FetchCatalogAsync(token).ConfigureAwait(true);
            _repositoryCatalog = catalog;
            LauncherRuntime.RepositoryCatalog = catalog;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or TaskCanceledException or UnauthorizedAccessException)
        {
            await FailAsync(_text.Get("launchDeployFailedTitle"), error.Message).ConfigureAwait(true);
            return null;
        }

        var progress = new Progress<(long Received, long Total)>(value =>
        {
            double fraction = value.Total > 0 ? Math.Clamp(value.Received / (double)value.Total, 0, 1) : 0;
            string text = string.Format(CultureInfo.CurrentCulture, _text.Get("launchDownloadingFormat"),
                LauncherPaths.FormatBytes(value.Received), LauncherPaths.FormatBytes(value.Total));
            job.SetProgress(fraction * DeployBandEnd, "部署仓库", text);
            UpdateStageCaption(text);
        });

        var result = await LauncherRepositoryInstall
            .InstallAsync(catalog, settings, downloader, repo, wanted, LauncherAuth.AccessToken, progress, token)
            .ConfigureAwait(true);
        if (!result.Ok)
        {
            job.Log(result.Message, "error");
            await FailAsync(_text.Get("launchDeployFailedTitle"), DescribeInstallFailure(result)).ConfigureAwait(true);
            return null;
        }

        token.ThrowIfCancellationRequested();
        UpdateStageCaption(_text.Get("launchVerifying"));
        job.SetProgress(VerifyBandEnd, "校验通过", result.Build?.Directory ?? string.Empty);

        var port = RegisterInstalledPort(adapter, repo, result.Build!);
        settings.ForgetShaderCompiled(repo);
        // 更新版本后按契约与本地已有缓存判断是否可直接复用，避免无谓提示重跑着色器。
        if (VersionFor(repo, port.Version) is { ShaderCache.Supported: false })
        {
            settings.MarkPrecompileUnsupported(repo, port.Version);
        }
        else if (settings.Precompile.CacheMode != "perPort" && HasReusableLocalCache(settings, repo))
        {
            settings.MarkShaderCompiled(repo, port.Version);
            job.Log($"本地缓存已有可复用的着色器产物（{LauncherPrecompile.PortCacheDir(settings, repo)}），升级版本后无需重跑着色器预编译");
        }
        LauncherRuntime.Save();

        // 组件（DLSS / FidelityFX 这类）在部署阶段就装好：用户可能只部署不启动，
        // 而放在启动链路里"缺就弹窗问一次"正是要修掉的老毛病。装失败只记日志，不判部署失败 ——
        // 端口本身已经装好了，缺厂商文件时它会退回自带的升采样。
        if (!await EnsureExtrasAsync(job, port, repo, token).ConfigureAwait(true))
            return null;

        // 装完就把选择对齐到实际这个版本，并落盘：否则下次打开仍然拿着旧版本名，
        // 按钮会一直显示「切换版本」。
        RepositoryPickerPanel.AdoptSelection(repo, port.Version);
        PersistSelectedRepository();
        UpdateLaunchAvailability();
        return port;
    }

    /// <summary>
    /// 新仓库下载链路只登记 launcher-builds.json；旧启动路径按 InstalledPort 取目录与启动契约，
    /// 这里把两者接上，免得「部署成功却启动不了」。
    /// </summary>
    private static InstalledPort RegisterInstalledPort(LauncherAdapter? adapter, string repo, InstalledBuild build)
    {
        var port = new InstalledPort
        {
            Repo = repo,
            PortDir = build.Directory,
            Exe = build.FileName,
            Version = build.Version,
            DeployedAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            SizeBytes = build.SizeBytes,
            AdapterId = adapter?.Id ?? string.Empty,
            Source = "repository",
            Launch = adapter?.Launch,
            Preload = adapter?.Preload,
        };
        LauncherRuntime.Settings.Installed[repo] = port;
        return port;
    }

    /// <summary>
    /// 没有适配器时的启动计划：直接跑下载下来的可执行文件，工作目录就是安装目录，
    /// 着色器缓存目录通过 cacheDir 环境变量带进去（与适配器路径保持同一套约定）。
    /// </summary>
    private static LaunchPlan BuildRepositoryLaunch(InstalledPort installed, string cacheDir)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        if (cacheDir.Length > 0)
            env["cacheDir"] = cacheDir;

        return new LaunchPlan
        {
            Exe = Path.Combine(installed.PortDir, installed.Exe),
            Workdir = installed.PortDir,
            Env = env,
        };
    }

    private string DescribeInstallFailure(RepositoryInstallResult result) => result.Failure switch
    {
        RepositoryInstallFailure.Quota => LauncherAuth.IsSignedIn
            ? string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryQuotaFormat"), result.RetryAfterSeconds)
            : $"{string.Format(CultureInfo.CurrentCulture, _text.Get("repositoryQuotaFormat"), result.RetryAfterSeconds)} {_text.Get("repositoryQuotaGuestHint")}",
        RepositoryInstallFailure.Authorization => _text.Get("repositoryAuthExpired"),
        RepositoryInstallFailure.NoBuild => _text.Get("repositoryBuildNoMatch"),
        _ => result.Message.Length > 0 ? result.Message : _text.Get("launchNoDeploySource"),
    };

    /// <summary>
    /// 着色器段：进度来自预编译进程的控制台回执（文件 12 / 345 这类计数），
    /// 汇总到按钮进度的 30–95 之间。
    /// </summary>
    private async Task<bool> CompileShadersAsync(LauncherJob job, LauncherAdapter? adapter, LauncherSettings settings,
        InstalledPort installed, CancellationToken token)
    {
        string repo = installed.Repo;
        StartStage(_text.Get("launchPrecompiling"));
        job.SetProgress(VerifyBandEnd, "编译着色器");

        // 没有游戏目录就没法预热：契约里的 {gameDir} 会展开成空串，参数变成
        // `preload --all`，端口立刻报「no paths given and none configured」然后退出 0。
        // 那样既没预热、又会被当成「已完成」，用户看到的就是「一闪就显示可游玩」。
        // 只对**真的引用了游戏路径**的端口这么判：不需要外部游戏的端口照样预热，
        // 不能因为用户没配游戏目录就把一件本来能做的事跳过（issue #39 复现步骤第 4 条）。
        RepositoryVersion? version = VersionFor(repo, installed.Version);
        PrecompilePlan? contract = null;
        if (version is not null && version.ShaderCache.Supported && version.ShaderCache.Precompile is not null)
        {
            contract = LauncherVersionContract.BuildPrecompilePlan(version, BuildContractContext(installed),
                out string contractError);
            if (contract is null && contractError.Length > 0)
                job.Log("预编译契约不可用：" + contractError, "warn");
        }

        // 这份预编译契约到底要不要游戏路径：契约里写了 {gameExe}/{gameDir} 才需要。
        // 拿不到契约（走适配器兜底）时按老规矩保守处理 —— 适配器模板里的占位符到这一步已经被
        // 展开掉了，没法再判断一次。
        bool warmupNeedsGame = contract is not null
            ? version is not null && LauncherVersionContract.PrecompileNeedsGamePath(version)
            : true;
        if (warmupNeedsGame && !LauncherRuntime.GameReady())
        {
            job.Log("未设置游戏目录，跳过着色器预热（在「设置 → 游戏目录」里指定后会自动补上）", "warn");
            UpdateStageCaption("未设置游戏目录，跳过着色器预热");
            // 这里不能算「已就绪」：ShadersReady 保持 false，状态行因此显示「着色器未预热（缺游戏目录）」。
            return true;
        }

        if (contract is null)
        {
            if (adapter is null)
            {
                // 注意：这里不能标记「已编译」。
                // 拿不到契约通常不是因为「这个仓库本来就没有预热」，而是仓库目录还没拉到、
                // 或者刚发布的版本还不在目录快照里。以前在这里 MarkShaderCompiled，
                // 结果是一次临时的目录/网络问题会把预热永久关掉 —— 群友遇到的就是
                // 第一次启动没预热直接进游戏，之后再也没补。
                job.Log(version is null
                    ? $"仓库目录里还查不到 {repo} {installed.Version} 的契约，本次跳过着色器预热（下次启动会重试）"
                    : "该仓库这一个版本没有声明 shaderCache.precompile，本次跳过着色器预热（下次启动会重试）", "warn");
                // 版本在目录里、但 supported=false 且没有预编译契约 —— 这是「这个仓库本来就不需要预热」，
                // 不是临时故障（mandy 那种）。必须记下来，否则已编译标记永远写不进，
                // 启动按钮就永远停在「编译着色器」，点了也只跳过，进不去游戏。
                if (version is not null && !version.ShaderCache.Supported)
                {
                    settings.MarkPrecompileUnsupported(repo, installed.Version);
                    LauncherRuntime.Save();
                    job.Log($"该版本声明不支持着色器缓存，已记为「无需预热」，后续启动直接进游戏");
                }
                return true;
            }

            var support = LauncherPrecompile.Support(adapter);
            if (!support.Supported)
            {
                job.Log(support.Reason + "（本次跳过着色器预热）", "warn");
                return true;
            }
        }

        double band = ShaderBandEnd - VerifyBandEnd;
        var stageStartedAt = DateTime.UtcNow;
        var progress = new Progress<PrecompileProgress>(value =>
        {
            double percent = VerifyBandEnd + band * Math.Clamp(value.Percent, 0, 100) / 100;
            // 着色器计数（N shaders in the cache）优先：它才是端口真正在推进的那个数。
            // 管线阶段优先：着色器翻译完之后，才是这段几万条管线的活。
            string text;
            if (value.PipelineTotal > 0)
            {
                text = string.Format(CultureInfo.CurrentCulture, _text.Get("launchPipelineFormat"),
                    value.Pipelines, value.PipelineTotal);
                if (value.MinutesLeft is { } minutes)
                    text += " · " + string.Format(CultureInfo.CurrentCulture, _text.Get("launchMinutesLeft"), minutes);
            }
            else if (value.Shaders > 0)
            {
                text = string.Format(CultureInfo.CurrentCulture, _text.Get("launchShaderCountFormat"), value.Shaders);
            }
            else if (value.Total > 0)
            {
                text = string.Format(CultureInfo.CurrentCulture, _text.Get("launchShaderFormat"), value.Current, value.Total);
            }
            else
            {
                text = value.Current > 0
                    ? string.Format(CultureInfo.CurrentCulture, _text.Get("launchShaderFormat"), value.Current, value.Current)
                    : _text.Get("launchPrecompiling");
            }
            // 没有数字的行不能把已经显示的计数冲掉。
            // 端口一分多钟才跳一次计数；没有数字的行（"Preloading shaders…" 之类）不能把已经显示的
            // 「已完成 N」冲掉，否则看起来像退回了「正在启动预编译进程」。
            if (value.Pipelines > 0 || value.Shaders > 0 || value.Total > 0 || value.Current > 0 || _stageCaption.Length == 0)
                UpdateStageCaption(text);
            double? shown = GateProgress($"{stageStartedAt.Ticks}:{value.Pipelines}/{value.PipelineTotal}:{value.Current}/{value.Total}", percent);
            job.SetProgress(percent, "编译着色器", text);

        });

        if (contract is not null && LauncherLarpLaunch.IsPackage(contract.Exe))
        {
            var larpGpu = LauncherLarpLaunch.SelectGpu(LauncherGpuInventory.Detect());
            contract = LauncherLarpLaunch.PreparePrecompile(contract, larpGpu, LauncherRuntime.GameExePath(),
                LauncherPaths.DataDir, settings.Precompile.Jobs);
            await PrepareLarpShaderHeapAsync(contract.Exe, contract.Args, contract.Workdir, larpGpu, token)
                .ConfigureAwait(true);
        }

        // 日志模式：预编译进程自己开命令行窗口，输出直接给它，不再拉到启动器面板里。
        bool showConsole = settings.Ui.LogMode;
        string targetCacheDir = contract is not null && contract.CacheDir.Length > 0
            ? contract.CacheDir
            : LauncherPrecompile.PortCacheDir(settings, repo);
        // 开跑前先打未完成标记：中途取消或崩溃会把它留在磁盘上，避免半成品被当成「已完成」。
        LauncherPipelineWarmup.MarkIncomplete(targetCacheDir,
            shaders: !settings.ShadersUsable(repo, installed.Version),
            pipelines: true);
        // 第三项曾经是 CacheDir，被当成退出码打进日志（"预编译进程退出码 C:\…\home\cache"），
        // 现场只能猜那一趟到底跑没跑。真正的退出码在第四项里。
        var (ok, error, cacheDir, exitCode) = contract is not null
            ? await LauncherPrecompile.RunPlanAsync(job, contract, token, progress, showConsole).ConfigureAwait(true)
            : await LauncherPrecompile.RunAsync(job, adapter!, settings, installed,
                LauncherRuntime.GameExePath(), token, progress, showConsole).ConfigureAwait(true);
        // 退出码写进日志：以前端口自己报错退出 0，我们当成功，界面上什么都不留。
        job.Log($"预编译进程退出码 {exitCode.ToString(CultureInfo.InvariantCulture)}（缓存 {cacheDir}）", "info");
        if (!ok)
        {
            // 用户按 Esc 取消不是失败：不弹错误框，状态交给流程的 finally 收尾。
            if (token.IsCancellationRequested)
                return false;
            // 预编译是优化而不是启动前置条件：默认记 warn 并继续启动游戏，不把「已预热」写进状态；
            // 只有契约显式声明 requireBeforeLaunch=true 时才拦住启动。
            bool requireBeforeLaunch = contract?.RequireBeforeLaunch == true;
            if (requireBeforeLaunch)
            {
                await FailAsync(_text.Get("launchFailedTitle"), error).ConfigureAwait(true);
                return false;
            }
            job.Log($"预编译未完成（{error}），本次跳过预编译并继续启动游戏（下次启动会自动重试）", "warn");
            return true;
        }

        LauncherPipelineWarmup.ClearIncomplete(cacheDir.Length > 0 ? cacheDir : targetCacheDir);
        settings.MarkShaderCompiled(repo, installed.Version);
        settings.Stats.LastPrecompileAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);

        // 退出码 0 只说明进程没报错，管线那一半可能一条都没预热：端口手里没有"已知管线"
        // 清单时它就是 "0 pipelines known" 然后退出 0。所以预热是否真的完成只看磁盘产出
        // （白名单判据：warm-done.txt 有内容 / 本次跑出了 host-pipelines.bin），
        // 并且这次尝试无论成败都要记 —— 只记成功的话，清单不存在就成了每次启动都空跑。
        int attempt = settings.RecordPipelineWarmAttempt(repo, installed.Version);
        bool isLarpRepo = LauncherPipelineWarmup.IsLarpRepo(repo);
        var produced = PipelineWarmupOutput(settings, repo, stageStartedAt);
        // larp 全部管线已命中旧缓存 blob 时不会重写磁盘文件，只要本次确切收到 preload done 回执且已有缓存产出即算完成。
        if (!produced.Produced && isLarpRepo && LauncherPrecompile.LastLarpPreloadCompleted)
            produced = PipelineWarmupOutput(settings, repo, null);
        if (produced.Produced)
        {
            settings.MarkPipelineWarmed(repo, installed.Version);
            job.Log($"管线预热产出：{produced.Evidence}（{produced.Dir}）");
        }
        else
        {
            // static-samplers.txt / early-pipelines.txt 这类副作用文件写出来了也不算产出：
            // 只有 warm-done.txt 或本次写出的 host-pipelines.bin（larp 为 warm-manifest-v1.bin / blobs）才算。
            var index = settings.CurrentPipelineIndex(repo);
            string indexName = isLarpRepo
                ? $"{LauncherPipelineWarmup.LarpDrawnPipelinesFile} / {LauncherPipelineWarmup.LarpCreatedPipelinesFile}"
                : LauncherPipelineWarmup.IndexFile;
            job.Log(index.Exists
                ? isLarpRepo
                    ? $"管线预热没有留下新产物：本次没有写出 {LauncherPipelineWarmup.LarpWarmManifestFile} 或新的 {LauncherPipelineWarmup.LarpBlobsDir} 缓存"
                    : $"管线预热没有留下产物：本次没有写出 {LauncherPipelineWarmup.LibraryFile}，"
                      + $"{LauncherPipelineWarmup.DoneFile} 也是空的"
                : $"管线预热产出：0 条（缓存目录里没有 {indexName}，端口读不到已知管线）");
            job.Log(attempt >= LauncherSettings.PipelineWarmAttemptLimit
                ? $"管线预热未产出，已达尝试上限（{attempt}/{LauncherSettings.PipelineWarmAttemptLimit}）；"
                  + "再玩一局、索引变了会再补一次"
                : $"管线预热未产出，已记录第 {attempt}/{LauncherSettings.PipelineWarmAttemptLimit} 次尝试；"
                  + "玩过一局、端口写下索引后，下次启动会再补一次",
                "warn");
        }
        LauncherRuntime.Save();
        if (!isLarpRepo)
            WriteWarmupMarker(installed);
        return true;
    }

    /// <summary>
    /// 端口（Darner）用 <c>%DARNER_HOME%\warmed\&lt;blake3(exe)[:16]&gt;</c> 判断"这个 exe 已经预热过"；
    /// 我们的预编译已经把它该做的事做完了，替它写好标记，启动时它就不再跑一遍、也不再弹
    /// <c>DarnerPreload</c> 窗口。写失败只是回到"端口自己再预热一次"，不影响启动。
    /// </summary>
    private static void WriteWarmupMarker(InstalledPort installed)
    {
        try
        {
            string exe = Path.Combine(installed.PortDir, installed.Exe);
            if (!File.Exists(exe))
                return;
            // launch 契约里 DARNER_HOME={dataDir}，端口看到的 home 就是启动器数据目录。
            string warmed = Path.Combine(LauncherPaths.DataDir, "warmed");
            Directory.CreateDirectory(warmed);
            string mark = Path.Combine(warmed, LauncherBlake3.FilePrefix16(exe));
            if (!File.Exists(mark))
                File.WriteAllText(mark, "warmed by Launcher VI after its own precompile\r\n");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException)
        {
            LauncherLog.Write("launch", $"写入预热标记失败：{error.Message}");
        }
    }

    /// <summary>找出版本契约：仓库 + 版本名都匹配才算数。</summary>
    /// <summary>确保已读到仓库目录：启动/预编译都要从这里取 version.json 契约。</summary>
    private async Task EnsureRepositoryCatalogAsync(CancellationToken token)
    {
        _repositoryCatalog ??= LauncherRuntime.RepositoryCatalog;
        if (_repositoryCatalog is not null)
            return;
        try
        {
            var downloader = new RepositoryDownloader(LauncherHttpAccess.Client);
            _repositoryCatalog = await downloader.FetchCatalogAsync(token).ConfigureAwait(true);
            LauncherRuntime.RepositoryCatalog = _repositoryCatalog;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                          or TaskCanceledException or UnauthorizedAccessException)
        {
            // 读不到契约不该拦住本地启动：记录一条，后面按"没有契约"回落适配器/报错。
            LauncherLog.Write("repository", $"启动前读取仓库目录失败：{error.Message}");
        }
    }

    private RepositoryVersion? VersionFor(string repo, string version) =>
        _repositoryCatalog?.Find(repo)?.Versions.FirstOrDefault(item =>
            string.Equals(item.Name, version, StringComparison.OrdinalIgnoreCase));

    /// <summary>展开契约用的路径上下文：安装目录、游戏目录、缓存、数据目录、仓库 slug 与设置参数。</summary>
    private static VersionContractContext BuildContractContext(InstalledPort installed, RepositoryVersion? version = null) =>
        LauncherLaunch.BuildContractContext(installed, LauncherRuntime.Settings, version);

    /// <summary>
    /// 首次启动前的配置弹窗：按 version.json 的 <c>settings[]</c> 渲染选项，
    /// 确认后存成这个仓库自己的配置档；取消就这次不启动。
    /// </summary>
    private async Task<bool> ShowLaunchProfileDialogAsync(string repo, RepositoryVersion version)
    {
        if (_closed || Root.XamlRoot is not { } xamlRoot)
            return true;
        var optionsTheme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        return await RepositoryOptionDialog.ShowAsync(xamlRoot, repo, version, _text, optionsTheme).ConfigureAwait(true);
    }

    // ---------------------------------------------------------------- 端口的可选组件（extras）

    /// <summary>
    /// 一条 extras 的结算状态键（存在这个仓库的配置档里）：<c>skip</c> / <c>done</c> /
    /// <c>failed@&lt;秒&gt;</c>。语义全在 <see cref="RepositoryExtras"/> 里，这里只负责读写，
    /// 不认任何具体 id。
    /// </summary>
    private static string ExtraStateKey(string id) => RepositoryExtras.StateKey(id);

    private static string ExtraState(LauncherSettings settings, string repo, string id) =>
        settings.LaunchProfileFor(repo).TryGetValue(ExtraStateKey(id), out string? state)
            ? state ?? string.Empty
            : string.Empty;

    private static void MarkExtraState(LauncherSettings settings, string repo, string id, string state)
    {
        var values = new Dictionary<string, string>(settings.LaunchProfileFor(repo), StringComparer.OrdinalIgnoreCase)
        {
            [ExtraStateKey(id)] = state,
        };
        settings.SaveLaunchProfile(repo, values);
        LauncherRuntime.Save();
    }

    /// <summary>日志里写清楚这条 extras 走哪条路装，省得用户以为又在让端口裸连。</summary>
    private static string DescribeExtra(RepositoryExtra extra)
    {
        if (extra.Source is { IsUsable: true } source)
        {
            var urls = new List<string>();
            if (source.Files.Count > 0)
            {
                foreach (RepositoryExtraFile file in source.Files)
                    urls.Add(file.Url);
            }
            else
            {
                urls.Add(source.Url);
            }
            var shown = urls.Select(url => url.Length > 72 ? url[..72] + "…" : url);
            return $"启动器下载（{string.Join("、", shown)}）";
        }

        return extra.Command.Count > 0
            ? $"端口自己的下载命令 {string.Join(' ', extra.Command)}"
            : "契约没有可用的安装方式";
    }

    /// <summary>
    /// 端口的可选组件（<c>version.json</c> 的 <c>extras[]</c>）：部署完就装好，启动前再补一次。
    /// <para>
    /// 为什么不再弹窗问：以前每次启动发现缺文件就弹一次「要不要现在下载」，而端口自己的下载子命令
    /// 自己联网、不认启动器的代理和镜像，网络差时永远下不完 —— 文件一直不在，于是每次启动都问一遍，
    /// 用户看到的就是"点了下载，下次还问"。现在缺就自动装、装完记成已结算；
    /// 只有用户明确点过「跳过」、或者契约声明该档位不用（<c>skipWhen</c>）才不装。
    /// </para>
    /// <para>
    /// 装不上不拦启动：端口缺这些文件会退回自带的升采样，让用户连游戏都进不去更糟。
    /// 但失败必须在日志和提示里说清楚，不能像以前那样悄悄留到下一次再问。
    /// </para>
    /// </summary>
    private async Task<bool> EnsureExtrasAsync(LauncherJob job, InstalledPort installed, string repo,
        CancellationToken token)
    {
        if (VersionFor(repo, installed.Version) is not { Extras.Count: > 0 } version)
            return true;

        var settings = LauncherRuntime.Settings;
        var context = BuildContractContext(installed, version);
        var resolved = LauncherVersionContract.ResolveSettings(version, context);
        var contractEnvironment = LauncherVersionContract.BuildLaunchEnvironment(version, context, resolved);
        string exe = Path.Combine(installed.PortDir, installed.Exe);

        foreach (RepositoryExtra extra in version.Extras)
        {
            token.ThrowIfCancellationRequested();

            // 契约说这个档位用不着（dlss = off、fgType = off 之类），那就别下。
            if (extra.SettingKey.Length > 0
                && resolved.TryGetValue(extra.SettingKey, out string? current)
                && extra.SkipWhen.Any(skip => string.Equals(skip, current, StringComparison.OrdinalIgnoreCase)))
                continue;

            if (RepositoryExtras.ShouldSkipForGpu(extra, resolved, LauncherGpuInventory.Detect(), out string gpuSkipReason))
            {
                job.Log($"可选文件 {extra.Id}：{gpuSkipReason}", "debug");
                continue;
            }

            string target = LauncherVersionContract.Expand(extra.Target, context);
            if (target.Length == 0)
            {
                job.Log($"可选文件 {extra.Id}：契约的 target 展开为空（{extra.Target}），跳过", "warn");
                continue;
            }

            string state = ExtraState(settings, repo, extra.Id);
            bool isSeedExtra = RepositoryExtras.IsPipelineSeedExtra(extra);
            if (isSeedExtra)
            {
                if (RepositoryExtras.IsSeedSettled(state, target, extra))
                {
                    job.Log($"可选文件 {extra.Id}：预置管线种子已合并（{target} 里有 {extra.Marker}）", "debug");
                    continue;
                }
            }
            else if (RepositoryExtras.MarkerPresent(target, extra.Marker))
            {
                // 文件已经在就算结算过；顺手补一条 done，下次连目录都不用扫。
                // 记 debug 级：每次启动都写一行 info 太吵，但排查"到底检没检查"需要它。
                job.Log($"可选文件 {extra.Id}：已就绪（{target} 里有 {extra.Marker}）", "debug");
                if (!RepositoryExtras.IsSettledState(state, target, extra.Marker))
                    MarkExtraState(settings, repo, extra.Id, RepositoryExtras.DoneState);
                continue;
            }

            if (RepositoryExtras.IsSkipState(state))
            {
                job.Log($"可选文件 {extra.Id}：之前选了跳过，不再自动安装" +
                        $"（要装就把设置里的 {ExtraStateKey(extra.Id)} 删掉）");
                continue;
            }

            if (!isSeedExtra && RepositoryExtras.IsSettledState(state, target, extra.Marker))
                continue;

            if (RepositoryExtras.InFailureBackoff(state))
            {
                job.Log($"可选文件 {extra.Id}：刚装过一次没成功（{state}），这次不再重试，下次启动会再试", "warn");
                continue;
            }

            string caption = Localized(extra.Downloading, _text.Get("extraDownloading"));
            StartStage(caption);
            SetGameLaunchLoadingStatus(caption, null);
            if (Root.XamlRoot is { } xamlRoot)
            {
                var theme = LauncherDialogTheme.FromPalette(_palette,
                    _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
                string extraTitle = Localized(extra.Titles,
                    string.Format(CultureInfo.CurrentCulture, _text.Get("extraDownloadTitle"), extra.Id));
                string baseBody = Localized(extra.Bodies, _text.Get("extraDownloadChoice"));
                long extraBytes = RepositoryExtras.ExtraSizeBytes(extra);
                string body = extraBytes > 0
                    ? $"{baseBody}\n\n{string.Format(CultureInfo.CurrentCulture, _text.Get("extraDownloadSizeFormat"), LauncherPaths.FormatBytes(extraBytes))}"
                    : baseBody;
                var dialog = LauncherDialog.Create(xamlRoot, theme,
                    extraTitle,
                    LauncherDialog.Text(body, theme),
                    primaryButtonText: _text.Get("extraDownloadNow"),
                    secondaryButtonText: _text.Get("extraDownloadSkipForever"),
                    closeButtonText: _text.Get("extraDownloadSkip"),
                    defaultButton: ContentDialogButton.Close);
                using var dismiss = token.Register(() => DispatcherQueue.TryEnqueue(() => dialog.Hide()));
                var choice = await dialog.ShowAsync();
                token.ThrowIfCancellationRequested();
                if (choice == ContentDialogResult.Secondary)
                {
                    MarkExtraState(settings, repo, extra.Id, RepositoryExtras.SkipState);
                    job.Log($"可选文件 {extra.Id}：用户选择不再自动安装", "info");
                    continue;
                }
                if (choice != ContentDialogResult.Primary)
                {
                    MarkExtraState(settings, repo, extra.Id, RepositoryExtras.FailureState());
                    job.Log($"可选文件 {extra.Id}：用户选择暂时跳过，本次继续启动", "info");
                    continue;
                }
            }

            job.Log($"可选文件 {extra.Id}：{target} 里还没有 {extra.Marker}，开始安装 —— {DescribeExtra(extra)}");

            var outcome = await RepositoryExtras.EnsureAsync(extra, target, exe, installed.PortDir,
                contractEnvironment,
                (line, level) => job.Log(line, level),
                (text, percent) => DispatcherQueue.TryEnqueue(() =>
                {
                    // 下载回调是在后台线程排进来的，轮到执行时这次启动可能已经被取消、
                    // 加载层也已经拆掉了。这时候再去动加载状态就是拿空控件当活的用，
                    // WinRT 那一侧会抛 0x8000FFFF（灾难性故障），进程直接没了。
                    if (_closed || token.IsCancellationRequested)
                        return;
                    if (!_inlineLaunchLoading && !_launchLoadingScreenOpen)
                        return;
                    try
                    {
                        SetGameLaunchLoadingStatus(text, percent);
                    }
                    catch (Exception error) when (error is InvalidOperationException
                                                      or System.Runtime.InteropServices.COMException)
                    {
                        Engine.LauncherLog.Write("extras", $"更新下载进度失败（界面已收）：{error.GetType().Name} {error.Message}");
                    }
                }),
                token, repo, installed.Version).ConfigureAwait(true);

            if (outcome.Ok)
            {
                MarkExtraState(settings, repo, extra.Id,
                    isSeedExtra ? RepositoryExtras.SeedDoneState(extra) : RepositoryExtras.DoneState);
                job.Log($"可选文件 {extra.Id}：装好了 —— {outcome.Message}");
                continue;
            }

            if (token.IsCancellationRequested)
                return false;

            // 失败要留痕：状态记成 failed@<时间>（30 分钟内不再重试），日志和提示都给一句话，
            // 而不是像以前那样把"缺文件"原样留给下一次启动再问一遍。
            MarkExtraState(settings, repo, extra.Id, RepositoryExtras.FailureState());
            job.Log($"可选文件 {extra.Id}：安装失败 —— {outcome.Message}", "error");
            // 没配代理导致的失败，提示要指到「连接」那页去 —— 否则用户只会反复点启动。
            SetLaunchHint(outcome.NeedsProxy
                ? string.Format(CultureInfo.CurrentCulture, _text.Get("extraInstallNoProxyFormat"), extra.Id)
                : string.Format(CultureInfo.CurrentCulture, _text.Get("extraInstallFailedFormat"), extra.Id));
        }

        StopStage();
        return true;
    }

    /// <summary>四语文案：按当前语言，退回简中，再退回给定兜底。</summary>
    private string Localized(IReadOnlyDictionary<string, string> map, string fallback)
    {
        foreach (string key in new[] { _text.Language, "zh-CN", "en", "ja", "zh-Hant", "zh-TW" })
        {
            if (map.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value))
                return value;
        }
        return fallback;
    }

    /// <summary>失败收尾：先收回加载动画，再弹应用内错误框（复制 / 关闭），最后回到默认按钮状态。</summary>
    private async Task FailAsync(string title, string detail)
    {
        // 失败必须落盘（issue #39 建议 5 / #43 建议 5）：预编译退出、缓存不可写、启动计划缺失
        // 这些以前只活在弹窗里，用户把窗口一关就什么都不剩。日志写不进去时
        // LauncherLog 会把状态挂在 WriteBroken 上，界面照样会提示（ComposeLaunchStatus）。
        LauncherLog.Write("launch",
            $"失败：{title} —— {detail.Replace("\r", string.Empty).Replace("\n", " / ")}");
        await ReturnFromLaunchLoadingAsync().ConfigureAwait(true);
        SetLaunchHint(null);
        UpdateLaunchAvailability();
        if (!_closed)
            await ShowErrorDialogAsync(title, detail).ConfigureAwait(true);
    }

    /// <summary>Wait for the game to exit, then explain the exit code when it is not 0.</summary>
    private async Task WatchGameExitAsync(Process process, LaunchPlan? plan, string repo,
        LauncherLarpLaunch.Output? larpOutput = null, GpuAdapter? larpGpu = null, bool larpRetried = false)
    {
        bool forceStopped = false;
        int code;
        // 标题自己写的转储只有「本次运行之后」的才算数，先把起点记下来。
        DateTime startedUtc;
        try
        {
            startedUtc = process.StartTime.ToUniversalTime();
        }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException
            or System.ComponentModel.Win32Exception)
        {
            startedUtc = DateTime.UtcNow.AddMinutes(-30);
        }
        try
        {
            await process.WaitForExitAsync(_lifetime.Token);
            // Read the exit code before disposing: Process throws
            // "No process is associated with this object" once it has been disposed.
            code = process.ExitCode;
        }
        catch (Exception error) when (error is OperationCanceledException or InvalidOperationException)
        {
            return;
        }
        finally
        {
            forceStopped = _forceStoppedProcesses.Remove(process);
            if (ReferenceEquals(_watchedGameProcess, process))
                _watchedGameProcess = null;
            process.Dispose();
            if (ReferenceEquals(_gameProcess, process))
                _gameProcess = null;
            if (!_closed)
                UpdateForceStopButton();
        }

        _pluginHost?.NotifyExited(new GameExitInfo
        {
            RepositoryId = repo,
            Executable = plan?.Exe ?? string.Empty,
            ExitCode = code,
            DurationSeconds = _launchFlowStartedAt is { } startedAt
                ? Math.Max(0, (DateTime.UtcNow - startedAt).TotalSeconds)
                : 0,
        });

        if (_closed || forceStopped)
            return;

        var diagnosis = LauncherLaunch.DescribeExitCode(code);
        if (code == 0)
        {
            SetLaunchHint(null);
            return;
        }

        if (plan is null)
        {
            string summary = $"0x{code:X8}";
            string report = BuildCrashDiagnosticReport(repo, code, summary, null);
            SetLaunchHint(null);
            await ShowErrorDialogAsync(_text.Get("launchExitTitle"), summary, report);
            return;
        }

        var larpFailures = larpOutput?.Failures ?? LauncherLarpLaunch.Failure.None;
        if (larpOutput is not null && _gameProcess is null && !_lifetime.IsCancellationRequested
            && LauncherLarpLaunch.RecoveryPlan(plan, larpGpu, code, larpFailures, larpRetried) is { } recovery
            && TryRestartLarp(recovery, repo, larpGpu))
            return;

        // A startup crash on a Series S-capable port gets one automatic relaunch
        // with the Series S profile before we bother the user with a dialog.
        var adapter = LauncherRuntime.AdapterFor(repo);
        if (larpOutput is null && adapter is not null && ShouldRetryWithSeriesS(code, plan, adapter, repo))
        {
            await RetryWithSeriesSAsync(plan, adapter, repo);
            return;
        }

        var evidence = LauncherLaunch.ScanVictoryLog(startedUtc.ToLocalTime(), plan.Workdir);
        // 端口已经把话说清楚时别再让用户猜错误码：日志里常有「哪个文件坏了」「崩在镜像哪个偏移」。
        // 只认本次进程启动之后写下的记录 —— 早于 startedUtc 的是上一次运行留下的，
        // 拿它当本次证据会把旧崩溃的偏移安到新崩溃上。
        var portLog = LauncherPortLog.Scan(startedUtc);
        // 端口自己写的崩溃日志（victory 系在端口目录、larp 在数据目录），与上面那条日志扫描互补。
        var gameCrash = LauncherLaunch.ScanGameCrashLog(plan, startedUtc.ToLocalTime());
        string detail = $"{diagnosis.Title} (0x{code:X8})";
        string reason = diagnosis.Hint.Length > 0 ? diagnosis.Hint : diagnosis.Title;
        if (diagnosis.Hint.Length > 0)
            detail += $"\n{diagnosis.Hint}";
        if (larpFailures.HasFlag(LauncherLarpLaunch.Failure.DriverCapability))
        {
            reason = _text.Get("launchLarpDriverCapability");
            if (larpGpu is { DriverVersion.Length: > 0 })
                detail += $"\n{larpGpu.Name} · {larpGpu.DriverVersion}";
        }
        else if (larpFailures.HasFlag(LauncherLarpLaunch.Failure.CommitExhausted))
            reason = _text.Get("launchLarpCommitExhausted");
        else if (larpFailures.HasFlag(LauncherLarpLaunch.Failure.OutOfMemory))
            reason = _text.Get("launchLarpOutOfMemory");
        else if (larpFailures.HasFlag(LauncherLarpLaunch.Failure.DeviceLost))
            reason = _text.Get("launchLarpDeviceLost");
        if (larpFailures != LauncherLarpLaunch.Failure.None)
            detail += $"\n{reason}";
        if (portLog is { Report.Length: > 0 } crash)
            detail += $"\n{crash.Report}";
        // 标题（Breakpad）崩之前会自己写转储，就落在端口的临时目录里；抄出来才好交给端口作者。
        var titleDumps = await Task.Run(() => LauncherTitleDumps.Collect(startedUtc, LauncherPaths.DataDir, LauncherPaths.LogDir)).ConfigureAwait(true);
        if (titleDumps is { } dumps)
            detail += $"\n{dumps.Report}";
        if (evidence is { Error.Length: > 0 } found)
            detail += $"\n{found.Name}: {found.Error}";
        // 变量名别叫 crash：上面端口日志那一块已经用过这个模式变量名。
        if (gameCrash is { File.Length: > 0 } crashed)
        {
            if (crashed.Exception.Length > 0)
                detail += $"\n{crashed.Name}: {crashed.Exception}";
            if (crashed.Frame.Length > 0 && !crashed.Exception.Contains(crashed.Frame, StringComparison.Ordinal))
                detail += $"\n栈顶: {crashed.Frame}";
            detail += $"\n崩溃日志: {crashed.File}";
            LauncherLog.Write("launch",
                $"游戏崩溃证据：{crashed.File}（{crashed.Exception}）");
        }
        if (plan.Notes.Count > 0)
            detail += "\n" + string.Join("\n", plan.Notes);
        string diagnosticReport = BuildCrashDiagnosticReport(repo, code, detail, plan);
        // 进程已经退出了，副标题别再挂着「游戏运行中」。
        SetLaunchHint(null);
        // 崩溃弹窗只给三行 + 三个按钮，完整证据走「复制错误报告」。
        await ShowGameCrashDialogAsync(reason, code, diagnosticReport).ConfigureAwait(true);
    }

    private static string BuildCrashDiagnosticReport(string repo, int exitCode, string summary, LaunchPlan? plan)
    {
        var recentLines = LauncherLog.ReadSessions(50, 24576).Current.Lines;
        string gpuSummary = LauncherGpuInventory.Describe(LauncherGpuInventory.Detect());
        string portVersion = LauncherRuntime.InstalledFor(repo)?.Version ?? string.Empty;
        return LauncherDiagnostics.BuildCrashReport(
            LauncherBuildInfo.DisplayVersion,
            repo,
            portVersion,
            exitCode,
            summary,
            plan?.Exe,
            plan?.Args,
            plan?.Env,
            plan?.Notes,
            gpuSummary,
            recentLines,
            LauncherRuntime.Settings.GameDir);
    }

    /// <summary>用户主动点击「强行停止」：中止部署 / 预编译 / 启动等待或结束已拉起的游戏进程树。</summary>
    private void ForceStopCurrentLaunch()
    {
        if (_closed)
            return;
        bool hadPending = _launchInFlight || _inlineLaunchLoading || _launchLoadingScreenOpen;
        bool hadProcess = _gameProcess is { HasExited: false };
        if (!hadPending && !hadProcess)
            return;

        PlayThemeSound("back");
        _forceStoppedByUser = true;
        CancelPendingLaunch();
        if (hadPending)
        {
            _ = ReturnFromLaunchLoadingAsync();
        }
        else
        {
            SetLaunchHint(_text.Get("launchForceStopped"));
            UpdateLaunchAvailability();
        }
        UpdateForceStopButton();
    }

    /// <summary>根据启动状态与跟踪进程是否存活，决定是否在主按钮槽位内显示「强行停止」。</summary>
    private void UpdateForceStopButton()
    {
        if (ForceStopButton is null)
            return;

        bool show = !_closed && (_launchInFlight || _inlineLaunchLoading || _gameProcess is { HasExited: false });
        var target = show ? Visibility.Visible : Visibility.Collapsed;
        if (ForceStopButton.Visibility == target)
            return;

        _forceStopStoryboard?.Stop();
        _forceStopStoryboard = null;
        bool hadFocus = !show && ForceStopButton.FocusState != FocusState.Unfocused;
        ForceStopButton.Visibility = target;
        ForceStopButton.IsEnabled = show;
        if (show)
        {
            if (_reduceMotion)
            {
                ForceStopButton.Opacity = 1;
            }
            else
            {
                ForceStopButton.Opacity = 0;
                var fade = new DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = TimeSpan.FromMilliseconds(180),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                };
                Storyboard.SetTarget(fade, ForceStopButton);
                Storyboard.SetTargetProperty(fade, "Opacity");
                var storyboard = new Storyboard();
                storyboard.Children.Add(fade);
                storyboard.Completed += (_, _) =>
                {
                    // 只有"自己还是当前动画"时才把透明度钉到 1：隐藏/重开时旧动画的
                    // Completed 也可能晚一步到达，否则会把新一次的显示状态改掉。
                    if (ReferenceEquals(_forceStopStoryboard, storyboard))
                        ForceStopButton.Opacity = 1;
                };
                _forceStopStoryboard = storyboard;
                storyboard.Begin();
            }
            DispatcherQueue.TryEnqueue(UpdateFocusTargets);
        }
        else
        {
            ForceStopButton.Opacity = 1;
            if (hadFocus && !PreferencesPane.IsOpen && LaunchButton.IsEnabled)
                LaunchButton.Focus(FocusState.Programmatic);
            UpdateFocusTargets();
        }
    }

    /// <summary>Cancel a launch that is still in its deploy / precompile / startup phase.</summary>
    private void CancelPendingLaunch()
    {
        _launchCancellation?.Cancel();
        // 预编译/下载子进程挂在任务上，任务取消了才会被 KillTree 带走。
        _launchJob?.Cancel();
        // 端口（Darner 这类）会再拉起自己的 preload / 预热子进程；取消时必须整棵树带走，
        // 否则任务管理器里会堆一堆 darner.exe。
        if (_gameProcess is { } process)
            _forceStoppedProcesses.Add(process);
        KillTrackedPortProcesses(_forceStoppedByUser ? "强行停止" : "取消启动");
    }

    /// <summary>结束当前跟踪的端口进程树（取消启动、关闭窗口时调用）。</summary>
    private void KillTrackedPortProcesses(string reason)
    {
        try
        {
            if (_gameProcess is not { HasExited: false } process)
                return;
            LauncherLog.Write("launch", $"{reason}：结束端口进程树（pid {process.Id}）");
            LauncherJob.KillTree(process);
            _gameProcess = null;
            if (!ReferenceEquals(_watchedGameProcess, process))
            {
                _forceStoppedProcesses.Remove(process);
                process.Dispose();
            }
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception
                                          or NotSupportedException)
        {
            LauncherLog.Write("launch", $"{reason}：结束端口进程失败：{error.Message}");
        }
    }

    /// <summary>
    /// 启动按钮的文案与图标。三种状态：
    /// <list type="bullet">
    /// <item>没选游戏目录 → 文件夹图标 +「选择游戏目录」（点了打开目录选择，不启动）</item>
    /// <item>选了目录、没部署 →「一键部署」；版本不一致 →「切换版本」</item>
    /// <item>已部署 →「编译着色器」/「启动游戏」</item>
    /// </list>
    /// 图标表示"这一步包含着色器编译"：部署 / 切换看开关，启动看缓存是否已编译完成。
    /// </summary>
    private void UpdateLaunchAvailability()
    {
        if (LaunchLabel is null)
            return;
        // 启动流程进行中时按钮文案由加载态接管（「启动游戏中」），
        // 这里再刷一次会把「编译着色器」之类的中间态写回去，看起来像流程断了。
        if (_launchInFlight)
            return;

        // 没选游戏目录：这个按钮不负责启动，负责把目录选出来。判断只走 LauncherRuntime.HasGameDirectory。
        if (!LauncherRuntime.HasGameDirectory)
        {
            LaunchButton.IsEnabled = true;
            LaunchLabel.Text = _text.Get("launchChooseGameDir");
            LaunchGlyph.Glyph = FolderGlyph;
            LaunchGlyph.Visibility = Visibility.Visible;
            AutomationProperties.SetName(LaunchButton, LaunchLabel.Text);
            return;
        }

        string? repo = SelectedRepository;
        var settings = LauncherRuntime.Settings;
        string labelKey;
        bool lightning = false;

        if (repo is null)
        {
            labelKey = "chooseRepository";
        }
        else if (repo == CustomRepositoryId)
        {
            labelKey = IsCustomExecutable(LauncherRuntime.Settings.Ui.CustomRepositoryExecutable) ? "launch" : "customRepositoryChoose";
        }
        else
        {
            var installed = LauncherRuntime.InstalledFor(repo);
            string wanted = RepositoryPickerPanel.SelectedVersion;
            if (installed is null)
            {
                labelKey = "launchDeployNow";
                lightning = settings.Precompile.OnLaunch;
            }
            else if (wanted.Length > 0 && !string.Equals(installed.Version, wanted, StringComparison.OrdinalIgnoreCase))
            {
                labelKey = "launchSwitchVersion";
                lightning = settings.Precompile.OnLaunch;
            }
            else if (settings.Precompile.OnLaunch && !ShadersReady(repo, installed.Version))
            {
                labelKey = "launchCompileShaders";
                lightning = true;
            }
            else
            {
                labelKey = "launch";
                lightning = ShadersReady(repo, installed.Version);
            }
        }

        LaunchButton.IsEnabled = true;
        LaunchLabel.Text = _text.Get(labelKey);
        LaunchGlyph.Glyph = FlashGlyph;
        LaunchGlyph.Visibility = lightning ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(LaunchButton, LaunchLabel.Text);
    }

    // ---------------------------------------------------------------- 阶段计时

    /// <summary>开始一个阶段：记下起始时间，并起一个每秒刷新的秒表（不受端口日志频率影响）。</summary>
    private void StartStage(string caption)
    {
        _stageCaption = caption;
        _stageStartedAt = DateTime.UtcNow;
        _stageTimer ??= DispatcherQueue.CreateTimer();
        if (_stageTimer is not { } timer)
            return;
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.Tick -= StageTick;
        timer.Tick += StageTick;
        if (!timer.IsRunning)
            timer.Start();
        // 主题加载页：先推一次起始文案（之后只在内容变化时推，避免重置标题扫光）。
        if (_launchLoadingScreenOpen)
            SetGameLaunchLoadingStatus(caption, null);
        else
            RenderStage();
    }

    /// <summary>阶段内的文案更新（不动起始时间）。</summary>
    private void UpdateStageCaption(string caption)
    {
        if (_stageCaption.Length == 0)
        {
            StartStage(caption);
            return;
        }
        _stageCaption = caption;
        // 主题加载页：内容变了就推一次（不逐秒推，避免重置标题扫光）。
        if (_launchLoadingScreenOpen)
        {
            SetGameLaunchLoadingStatus(caption, null);
            return;
        }
        RenderStage();
    }

    private void StageTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) => RenderStage();

    private void RenderStage()
    {
        if (_stageCaption.Length == 0)
            return;
        // 主题包的加载页每收到一次状态就重绘整块 DOM，标题上的扫光会被重置。
        // 所以走主题加载页时不逐秒推送（内容变化由 UpdateStageCaption 负责）；
        // 秒表只给启动器自己的内联加载态用。
        if (_launchLoadingScreenOpen)
            return;
        TimeSpan elapsed = DateTime.UtcNow - _stageStartedAt;
        string text = $"{_stageCaption} · {(int)elapsed.TotalMinutes}:{elapsed.Seconds:D2}";
        SetGameLaunchLoadingStatus(text, null);
    }

    private void StopStage()
    {
        _stageCaption = string.Empty;
        _stageTimer?.Stop();
    }
}

