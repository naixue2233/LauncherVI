using System.Diagnostics;
using System.Globalization;
using System.IO;
using LauncherVI.Engine;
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
    private bool _forceStoppedByUser;
    private Storyboard? _forceStopStoryboard;
    private LauncherJob? _launchJob;
    private DateTime? _launchFlowStartedAt;

    // 端口回执一分多钟才来一行，计时不能靠它驱动：这里用独立秒表每秒刷新一次副标题。
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _stageTimer;
    private DateTime _stageStartedAt;
    private string _stageCaption = string.Empty;

    /// <summary>按钮进度的分段：部署 0–20、校验落地 20–30、着色器 30–95、启动 95–100。</summary>
    private const double DeployBandEnd = 20;
    private const double VerifyBandEnd = 30;
    private const double ShaderBandEnd = 95;

    /// <summary>
    /// Point the repository selector at the current catalogue choice and render that
    /// project's icon, name and status on the shell button. The list itself lives in
    /// <see cref="LauncherRepositoryPickerPanel"/>, which draws the archive content.
    /// </summary>
    private void RefreshRepositoryList() => RefreshRepositoryList(deferPanelLoad: false);

    private void RefreshRepositoryList(bool deferPanelLoad)
    {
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
            RepositoryPicker.ShowSelection(repo, project?.Title ?? repo,
                DescribeRepositoryDetail(repo), project?.IconPath ?? string.Empty, placeholder);
        }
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
    private bool ShadersReady(string repo, string version) => LauncherRuntime.Settings.IsShaderCompiled(repo, version);

    /// <summary>端口管线目录里的三本台账：它们记录过程，不代表预热出了东西。</summary>
    private static readonly string[] PipelineLedgerFiles = ["slow-pipelines.txt", "warm-bad.txt", "warm-done.txt"];

    /// <summary>
    /// 端口只把管线清单写进它自己配置的缓存目录，而这个目录和启动器算出来的可能不是同一个
    /// （契约的默认值、per-port 子目录、用户改过的着色器位置）。三处都探一遍，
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
            Path.Combine(LauncherPrecompile.PortCacheDir(settings, repo), "pipelines"),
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
    /// 端口在磁盘上到底有没有留下管线产出。判断依据必须是磁盘而不是进程退出码：
    /// <c>preload --all</c> 只预热"已知"管线，而"已知"只来自之前运行留下的清单，
    /// 所以第一次跑必然是 0 条、退出码照样是 0；反过来玩家玩过几局后端口会自己写下
    /// 管线清单，那时不用再跑预热也该算完成。
    /// </summary>
    private static (bool Produced, int Files, string Dir) PipelineWarmupOutput(LauncherSettings settings, string repo)
    {
        foreach (string dir in PipelineWarmupDirs(settings, repo))
        {
            if (!Directory.Exists(dir))
                continue;
            int files = 0;
            bool warmDone = false;
            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                {
                    var info = new FileInfo(file);
                    if (info.Length <= 0)
                        continue;
                    if (PipelineLedgerFiles.Contains(info.Name, StringComparer.OrdinalIgnoreCase))
                    {
                        // warm-done.txt 有内容 = 端口自己宣布这一轮预热跑完了。
                        warmDone |= string.Equals(info.Name, "warm-done.txt", StringComparison.OrdinalIgnoreCase);
                        continue;
                    }
                    files += 1;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException)
            {
                continue;
            }
            if (warmDone || files > 0)
                return (true, files, dir);
        }
        return (false, 0, string.Empty);
    }

    /// <summary>
    /// 这次启动还该不该跑管线预热。判定顺序：端口自己的产出 → 我们的记录 → 尝试次数。
    /// 上限不是"永远放弃"：端口一产出清单，上面那条磁盘判定就会把这一版收掉。
    /// </summary>
    private static bool PipelineWarmupPending(LauncherJob job, LauncherSettings settings, string repo, string version)
    {
        var produced = PipelineWarmupOutput(settings, repo);
        if (produced.Produced)
        {
            if (!settings.IsPipelineWarm(repo, version))
            {
                // 玩家已经玩过几局、端口自己写下了管线清单：那就不必再空跑一遍预热，直接记上。
                settings.MarkPipelineWarmed(repo, version);
                LauncherRuntime.Save();
                job.Log($"端口已产出管线清单（{produced.Dir}），记为管线已预热");
            }
            return false;
        }

        if (settings.IsPipelineWarm(repo, version))
            return false;

        int attempts = settings.PipelineWarmAttempts(repo, version);
        if (attempts >= LauncherSettings.PipelineWarmAttemptLimit)
        {
            job.Log("管线预热已达尝试上限，本次跳过；端口产出清单后会在下次启动补上");
            return false;
        }

        job.Log($"着色器已翻译，管线尚未预热（第 {attempts + 1}/{LauncherSettings.PipelineWarmAttemptLimit} 次尝试）");
        return true;
    }

    /// <summary>
    /// 启动按钮是一条链：部署（未装 / 版本不一致）→ 编译着色器（开关打开且未编译）→ 启动。
    /// 点击一次就跑完，界面上只看到按钮文案与进度在往前走。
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
        _forceStoppedByUser = false;
        _launchFlowStartedAt = DateTime.UtcNow;
        _seriesSRetryAttempted = false;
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
                    SetLaunchHint(_text.Get("launchShadersReady"));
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

            // 端口首次启动可能缺可选文件（Darner 的 DLSS / FidelityFX）。它自己在终端里问，
            // 启动器的子进程没有终端，所以改由启动器弹窗问，再跑端口自己的下载子命令。
            if (!await RunExtrasAsync(job, installed, settings, repo, token).ConfigureAwait(true))
            {
                job.Finish(LauncherJobState.Cancelled);
                SetLaunchHint(null);
                UpdateLaunchAvailability();
                return;
            }

            token.ThrowIfCancellationRequested();
            StartStage(_text.Get("launchStarting"));

            // 有适配器才按它的取值修正参数；本站仓库没有适配器，参数保持原样。
            var corrected = adapter is null
                ? []
                : LauncherLaunch.ReconcileParams(adapter, settings.Params);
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

            var menuSynced = LauncherLaunch.SyncRuntimeMenuSettings(plan, settings.Params, LauncherPaths.DataDir);
            if (menuSynced.Count > 0)
                job.Log($"已同步 F1 菜单配置文件（防止旧保存覆盖启动参数）：{string.Join("；", menuSynced)}");

            string activeSlot = settings.Saves.ActiveSlots.TryGetValue(repo, out string? repoSlot) && repoSlot.Length > 0
                ? repoSlot
                : settings.Saves.ActiveSlot;
            string runtimeSavesDir = LauncherSaves.ResolveRuntimeSavesDir(plan.Env, LauncherPaths.DataDir);
            if (activeSlot.Length > 0 && runtimeSavesDir.Length > 0)
            {
                string sourceSavesDir = runtimeSavesDir;
                if (!LauncherSaves.ListSlots(runtimeSavesDir).Any(s => string.Equals(s.Id, activeSlot, StringComparison.OrdinalIgnoreCase)))
                {
                    foreach (var root in LauncherSaves.DiscoverRoots())
                    {
                        if (LauncherSaves.ListSlots(root.SavesDir).Any(s => string.Equals(s.Id, activeSlot, StringComparison.OrdinalIgnoreCase)))
                        {
                            sourceSavesDir = root.SavesDir;
                            break;
                        }
                    }
                }
                var saveApplied = LauncherSaves.EnsureSlotInSavesDir(sourceSavesDir, runtimeSavesDir, activeSlot);
                if (saveApplied.Ok)
                    job.Log($"已同步并激活存档：{activeSlot} → {runtimeSavesDir}");
            }

            // Capture the port's output so a refusal ("invalid value for --res", a missing
            // DLL) shows up in the console and the log instead of vanishing.
            var gameJob = job;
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
                    gameJob.Log(line);
                    // 游戏自己在启动阶段也会打进度（着色器缓存、管线预热），一起塞进加载动画。
                    ApplyGameStartupLine(line);
                }, showConsole);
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
            _ = WatchGameExitAsync(_gameProcess, plan, repo);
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

    /// <summary>打开仓库面板（没选仓库时点击启动按钮就是这一步）。</summary>
    private void OpenRepositoryPicker()
    {
        RepositoryPicker.Focus(FocusState.Keyboard);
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
        LauncherRuntime.Save();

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
        if (string.IsNullOrWhiteSpace(settings.GameDir))
        {
            job.Log("未设置游戏目录，跳过着色器预热（在「设置 → 游戏目录」里指定后会自动补上）", "warn");
            UpdateStageCaption("未设置游戏目录，跳过着色器预热");
            return true;
        }

        // 先用 version.json 的 shaderCache.precompile 契约；没有才回落到适配器。
        RepositoryVersion? version = VersionFor(repo, installed.Version);
        PrecompilePlan? contract = null;
        if (version is not null && version.ShaderCache.Supported && version.ShaderCache.Precompile is not null)
        {
            contract = LauncherVersionContract.BuildPrecompilePlan(version, BuildContractContext(installed),
                out string contractError);
            if (contract is null && contractError.Length > 0)
                job.Log("预编译契约不可用：" + contractError, "warn");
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

        // 日志模式：预编译进程自己开命令行窗口，输出直接给它，不再拉到启动器面板里。
        bool showConsole = settings.Ui.LogMode;
        var (ok, error, exitCode) = contract is not null
            ? await LauncherPrecompile.RunPlanAsync(job, contract, token, progress, showConsole).ConfigureAwait(true)
            : await LauncherPrecompile.RunAsync(job, adapter!, settings, installed,
                LauncherRuntime.GameExePath(), token, progress, showConsole).ConfigureAwait(true);
        // 退出码写进日志：以前端口自己报错退出 0，我们当成功，界面上什么都不留。
        job.Log($"预编译进程退出码 {exitCode}", "info");
        if (!ok)
        {
            // 用户按 Esc 取消不是失败：不弹错误框，状态交给流程的 finally 收尾。
            if (token.IsCancellationRequested)
                return false;
            await FailAsync(_text.Get("launchFailedTitle"), error).ConfigureAwait(true);
            return false;
        }

        settings.MarkShaderCompiled(repo, installed.Version);
        settings.Stats.LastPrecompileAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);

        // 退出码 0 只说明进程没报错，管线那一半可能一条都没预热：端口手里没有"已知管线"
        // 清单时它就是 "0 pipelines known" 然后退出 0。所以预热是否真的完成只看磁盘产出，
        // 并且这次尝试无论成败都要记 —— 只记成功的话，清单不存在就成了每次启动都空跑。
        int attempt = settings.RecordPipelineWarmAttempt(repo, installed.Version);
        var produced = PipelineWarmupOutput(settings, repo);
        if (produced.Produced)
        {
            settings.MarkPipelineWarmed(repo, installed.Version);
            job.Log(produced.Files > 0
                ? $"管线预热产出：{produced.Files} 个管线文件（{produced.Dir}）"
                : $"管线预热产出：端口已写下 warm-done.txt（{produced.Dir}）");
        }
        else
        {
            job.Log("管线预热产出：0 条（端口没有已知管线清单）");
            job.Log(attempt >= LauncherSettings.PipelineWarmAttemptLimit
                ? $"管线预热未产出，已达尝试上限（{attempt}/{LauncherSettings.PipelineWarmAttemptLimit}）；端口产出清单后会在下次启动补上"
                : $"管线预热未产出，已记录第 {attempt}/{LauncherSettings.PipelineWarmAttemptLimit} 次尝试；玩过一局、端口留下清单后下次启动会补",
                "warn");
        }
        LauncherRuntime.Save();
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

    // ---------------------------------------------------------------- 端口的可选文件（extras）

    /// <summary>用户在本次会话里对这个 optional 文件的选择（存进这个仓库的配置档）。</summary>
    private static string ExtraStateKey(string id) => "extra." + id;

    private static bool IsExtraSkipped(LauncherSettings settings, string repo, string id) =>
        settings.LaunchProfileFor(repo).TryGetValue(ExtraStateKey(id), out string? state)
        && string.Equals(state, "skip", StringComparison.OrdinalIgnoreCase);

    private static bool IsExtraMarkerPresent(string target, string marker)
    {
        if (marker.Length == 0 || target.Length == 0)
            return false;
        try
        {
            if (File.Exists(Path.Combine(target, marker)))
                return true;
            if (!Directory.Exists(target))
                return false;
            // Darner 等端口会把 Streamline 解压到 target/Streamline/bin/x64/<marker> 这类子目录里。
            return Directory.EnumerateFiles(target, marker, SearchOption.AllDirectories).Any();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    private static void MarkExtraState(LauncherSettings settings, string repo, string id, string state)
    {
        var values = new Dictionary<string, string>(settings.LaunchProfileFor(repo), StringComparer.OrdinalIgnoreCase)
        {
            [ExtraStateKey(id)] = state,
        };
        settings.SaveLaunchProfile(repo, values);
        LauncherRuntime.Save();
    }

    /// <summary>
    /// 端口的 <c>extras[]</c>：首次启动缺文件时用自己的弹窗问，再跑端口自己的下载子命令。
    /// 返回 false 表示用户取消或下载失败。
    /// </summary>
    private async Task<bool> RunExtrasAsync(LauncherJob job, InstalledPort installed, LauncherSettings settings,
        string repo, CancellationToken token)
    {
        if (VersionFor(repo, installed.Version) is not { Extras.Count: > 0 } version)
            return true;

        var context = BuildContractContext(installed, version);
        var resolved = LauncherVersionContract.ResolveSettings(version, context);
        bool loadingHidden = false;

        foreach (RepositoryExtra extra in version.Extras)
        {
            if (extra.SettingKey.Length > 0
                && resolved.TryGetValue(extra.SettingKey, out string? current)
                && extra.SkipWhen.Any(skip => string.Equals(skip, current, StringComparison.OrdinalIgnoreCase)))
                continue;

            string target = LauncherVersionContract.Expand(extra.Target, context);
            if (target.Length == 0)
                continue;
            if (IsExtraMarkerPresent(target, extra.Marker))
                continue;
            if (IsExtraSkipped(settings, repo, extra.Id))
                continue;

            if (!loadingHidden)
            {
                await ReturnFromLaunchLoadingAsync().ConfigureAwait(true);
                loadingHidden = true;
            }

            int choice = await AskExtraAsync(extra).ConfigureAwait(true);
            if (choice == 0)
                return false;
            if (choice == 2)
            {
                MarkExtraState(settings, repo, extra.Id, "skip");
                continue;
            }

            // 先切回加载态再跑下载子命令，让用户能实时看到下载文案、进度条和「强行停止」按钮。
            if (loadingHidden)
            {
                await BeginGameLaunchLoadingAsync().ConfigureAwait(true);
                loadingHidden = false;
            }

            bool ok = await FetchExtraAsync(job, installed, version, extra, context, resolved, token).ConfigureAwait(true);
            MarkExtraState(settings, repo, extra.Id, ok ? "done" : "failed");
            if (!ok)
            {
                token.ThrowIfCancellationRequested();
                await FailAsync(_text.Get("launchFailedTitle"), _text.Get("extraDownloadFailed")).ConfigureAwait(true);
                return false;
            }
        }

        if (loadingHidden)
            await BeginGameLaunchLoadingAsync().ConfigureAwait(true);
        return true;
    }

    /// <summary>0 = 取消启动，1 = 现在下载，2 = 跳过。</summary>
    private async Task<int> AskExtraAsync(RepositoryExtra extra)
    {
        if (_closed || Root.XamlRoot is not { } xamlRoot)
            return 2;

        var theme = LauncherDialogTheme.FromPalette(_palette,
            _appearance.WindowStyle == AppearanceWindowStyle.Windows11);
        var dialog = LauncherDialog.Create(xamlRoot, theme, Localized(extra.Titles, extra.Id),
            LauncherDialog.Text(Localized(extra.Bodies, string.Empty), theme),
            primaryButtonText: _text.Get("extraDownloadNow"),
            secondaryButtonText: _text.Get("extraSkip"),
            closeButtonText: _text.Get("launchProfileCancel"),
            defaultButton: ContentDialogButton.Primary);

        var result = await dialog.ShowAsync();
        return result switch
        {
            ContentDialogResult.Primary => 1,
            ContentDialogResult.Secondary => 2,
            _ => 0,
        };
    }

    /// <summary>跑端口自己的下载子命令（例如 <c>get-dlss</c>），传入契约环境变量并同步显示进度与日志。</summary>
    private async Task<bool> FetchExtraAsync(LauncherJob job, InstalledPort installed, RepositoryVersion version,
        RepositoryExtra extra, VersionContractContext context, IReadOnlyDictionary<string, string> resolved,
        CancellationToken token)
    {
        string exe = Path.Combine(installed.PortDir, installed.Exe);
        if (!File.Exists(exe))
            return false;

        string baseCaption = Localized(extra.Downloading, _text.Get("extraDownloading"));
        StartStage(baseCaption);
        SetGameLaunchLoadingStatus(baseCaption, null);
        job.Log($"下载可选文件：{extra.Id}（{string.Join(' ', extra.Command)}）");

        var env = LauncherVersionContract.BuildLaunchEnvironment(version, context, resolved);
        Process? process = null;
        try
        {
            process = LauncherExe.StartTracked(exe, extra.Command, installed.PortDir, env, line =>
            {
                job.Log(line);
                ApplyExtraProgressLine(line, baseCaption);
            }, LauncherRuntime.Settings.Ui.LogMode);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(20));
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(true);
            // 端口自己的下载子命令失败时，它只打自己的输出；把退出码也记下来，免得全靠猜。
            job.Log(process.ExitCode == 0
                ? $"可选文件 {extra.Id} 下载完成"
                : $"可选文件 {extra.Id} 下载失败（退出码 {process.ExitCode}）", process.ExitCode == 0 ? "info" : "error");
            return process.ExitCode == 0;
        }
        catch (OperationCanceledException)
        {
            if (process is { HasExited: false })
                LauncherJob.KillTree(process);
            return false;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException
                                          or System.ComponentModel.Win32Exception)
        {
            job.Log(error.Message, "error");
            return false;
        }
        finally
        {
            process?.Dispose();
        }
    }

    private void ApplyExtraProgressLine(string line, string baseCaption)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;

        var parsed = LauncherPrecompile.ParseProgress(line);
        if (parsed is { } progress)
        {
            double percent = Math.Clamp(progress.Percent, 0, 100);
            string caption = $"{baseCaption} ({percent:0}%)";
            DispatcherQueue.TryEnqueue(() =>
            {
                if (_inlineLaunchLoading || _launchLoadingScreenOpen)
                    SetGameLaunchLoadingStatus(caption, percent);
            });
            return;
        }

        string trimmed = line.Trim();
        if (trimmed.Length > 60)
            trimmed = trimmed[..60] + "…";
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_inlineLaunchLoading || _launchLoadingScreenOpen)
                UpdateStageCaption($"{baseCaption} · {trimmed}");
        });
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
        await ReturnFromLaunchLoadingAsync().ConfigureAwait(true);
        SetLaunchHint(null);
        UpdateLaunchAvailability();
        if (!_closed)
            await ShowErrorDialogAsync(title, detail).ConfigureAwait(true);
    }

    /// <summary>Wait for the game to exit, then explain the exit code when it is not 0.</summary>
    private async Task WatchGameExitAsync(Process process, LaunchPlan? plan, string repo)
    {
        bool forceStopped = false;
        int code;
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
            SetLaunchHint(null);
            await ShowErrorDialogAsync(_text.Get("launchExitTitle"), $"0x{code:X8}");
            return;
        }

        // A startup crash on a Series S-capable port gets one automatic relaunch
        // with the Series S profile before we bother the user with a dialog.
        var adapter = LauncherRuntime.AdapterFor(repo);
        if (adapter is not null && ShouldRetryWithSeriesS(code, plan, adapter, repo))
        {
            await RetryWithSeriesSAsync(plan, adapter, repo);
            return;
        }

        var evidence = LauncherLaunch.ScanVictoryLog(DateTime.Now.AddMinutes(-30), plan.Workdir);
        string detail = $"{diagnosis.Title} (0x{code:X8})";
        if (diagnosis.Hint.Length > 0)
            detail += $"\n{diagnosis.Hint}";
        if (evidence is { Error.Length: > 0 } found)
            detail += $"\n{found.Name}: {found.Error}";
        if (plan.Notes.Count > 0)
            detail += "\n" + string.Join("\n", plan.Notes);
        // 进程已经退出了，副标题别再挂着「游戏运行中」。
        SetLaunchHint(null);
        await ShowErrorDialogAsync(_text.Get("launchExitTitle"), detail).ConfigureAwait(true);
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
                storyboard.Completed += (_, _) => ForceStopButton.Opacity = 1;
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
    /// 启动按钮的文案与小闪电：
    /// 未选仓库 →「请选择仓库」；未部署 →「一键部署」；版本不一致 →「切换版本」；
    /// 已部署且开关打开但还没编译 →「编译着色器」；其余 →「启动游戏」。
    /// 闪电表示"这一步包含着色器编译"：部署 / 切换看开关，启动看缓存是否已编译完成。
    /// </summary>
    private void UpdateLaunchAvailability()
    {
        if (LaunchLabel is null)
            return;
        // 启动流程进行中时按钮文案由加载态接管（「启动游戏中」），
        // 这里再刷一次会把「编译着色器」之类的中间态写回去，看起来像流程断了。
        if (_launchInFlight)
            return;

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

