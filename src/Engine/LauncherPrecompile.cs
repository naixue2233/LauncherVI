using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>预编译进度的一段：Percent 来自控制台回执，Current / Total 是那条回执里的计数。</summary>
internal readonly record struct PrecompileProgress(double Percent, int Current, int Total, string Note, int Shaders = 0,
    int Pipelines = 0, int PipelineTotal = 0, int? MinutesLeft = null);

/// <summary>
/// Precompile engine (shader / pipeline warm-up) with a cache folder the launch
/// step reuses. Ports without a precompile step report that instead of failing.
/// </summary>
internal static class LauncherPrecompile
{
    private static readonly Regex Placeholder = new(@"\{([a-zA-Z0-9_]+)\}", RegexOptions.Compiled);
    private static readonly Regex SinglePlaceholder = new(@"^\{[a-zA-Z0-9_]+\}$", RegexOptions.Compiled);
    private static readonly Regex FlagPrefix = new(@"^--?[a-zA-Z]", RegexOptions.Compiled);
    /// <summary>端口的"我一条管线都不认识"回执：<c>0 pipelines known, 0 to warm, …</c>。</summary>
    private static readonly Regex ZeroKnownPipelines = new(@"^\s*0\s+pipelines\s+known\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly HashSet<string> SingleValueFlags = new(StringComparer.Ordinal)
    {
        "--jobs", "--threads", "--console", "--mode",
    };

    /// <summary>
    /// 端口把"我知道哪些管线"记在 &lt;缓存根&gt;\pipelines\known-pipelines.bin 里，
    /// <c>N pipelines known</c> 里的 N 就是从这个文件读出来的。
    /// 索引和翻译产物必须在同一个缓存根里：指到一个新目录时端口读不到索引，就报
    /// <c>0 pipelines known</c> —— 那不是"没东西可热"，是"账本不在这个目录"。
    /// </summary>
    private const string PipelineIndexFile = "known-pipelines.bin";

    /// <summary>用户在设置里显式指定了「着色器位置」吗？没指定时缓存目录归启动器自己管。</summary>
    internal static bool HasUserCacheDir(LauncherSettings settings) => !string.IsNullOrWhiteSpace(settings.ShaderRoot);

    internal static string InstalledVersionOf(LauncherSettings settings, string repo) =>
        repo.Length > 0 && settings.Installed.TryGetValue(repo, out InstalledPort? port) ? port.Version : string.Empty;

    /// <summary>
    /// 我们自己的缓存根：<c>&lt;数据目录&gt;\ports\&lt;端口&gt;\&lt;版本&gt;\home\cache</c>。
    /// <para>
    /// 刻意不去用端口的全局默认目录（<c>%LOCALAPPDATA%\darner\cache</c>）：那份是"这台机器上所有
    /// 启动器共用的一份缓存"，别的启动器在里面留没留索引、什么时候清掉，都不该左右我们的预热结果，
    /// 我们往里写东西也不该污染它。索引、翻译产物、端口的台账全部收在这一个目录里，
    /// 索引与产物天然同处，换谁都拆不开。
    /// </para>
    /// <para>按版本分目录：端口换了版本，翻译器也可能换了，宁可重译一遍也不要把两代的索引混在一起。</para>
    /// </summary>
    internal static string PrivateCacheDir(LauncherSettings settings, string repo, string version)
    {
        string slug = LauncherPaths.Slugify((repo.Length > 0 ? repo : "port").Replace('/', '-').Replace('\\', '-'));
        string versionSegment = LauncherPaths.RepoSegment(version.Length > 0 ? version : "unknown");
        return Path.Combine(LauncherPaths.DataDir, "ports", slug, versionSegment, "home", "cache");
    }

    /// <summary>缓存根（不含 per-port 细分）：显式指定就用用户的目录，否则用我们自己的私有根。</summary>
    internal static string ResolveCacheDir(LauncherSettings settings) =>
        ResolveCacheDir(settings, settings.Ui.SelectedRepo);

    internal static string ResolveCacheDir(LauncherSettings settings, string repo)
    {
        if (!HasUserCacheDir(settings))
            return PrivateCacheDir(settings, repo, InstalledVersionOf(settings, repo));

        // 显式指定时仍是用户的目录，per-port 细分照旧：那是用户自己的选择，
        // 我们只把这一份目录当端口的缓存根，不改它的含义。
        string baseDir = settings.ShaderRoot;
        return settings.Precompile.CacheMode == "perPort" ? Path.Combine(baseDir, "per-port") : baseDir;
    }

    internal static string PortCacheDir(LauncherSettings settings, string repo)
    {
        if (!HasUserCacheDir(settings))
            return PrivateCacheDir(settings, repo, InstalledVersionOf(settings, repo));
        string baseDir = ResolveCacheDir(settings, repo);
        if (settings.Precompile.CacheMode != "perPort")
            return baseDir;
        return Path.Combine(baseDir, LauncherPaths.Slugify(repo.Replace('/', '-').Replace('\\', '-')));
    }

    // ---------------------------------------------------------------- 缓存目录预检

    /// <summary>缓存预检失败发生在哪一步：建目录，还是往目录里写文件。</summary>
    internal enum CacheProbeStep
    {
        None = 0,
        Create = 1,
        Write = 2,
    }

    /// <summary>
    /// 缓存放得下吗：<paramref name="Dir"/> 是完整路径（报错要原样给用户），
    /// <paramref name="Step"/> 说清失败在创建还是写入，<paramref name="Error"/> 是原始异常文本。
    /// </summary>
    internal readonly record struct CacheProbeResult(bool Ok, string Dir, CacheProbeStep Step, string Error)
    {
        internal static CacheProbeResult Success(string dir) => new(true, dir, CacheProbeStep.None, string.Empty);
    }

    /// <summary>
    /// 启动前把缓存目录建出来、再真的写一个文件进去（写完删掉）。
    /// <para>
    /// 为什么必须先试写：端口要到自己的启动链路里才创建这个目录，写不了的时候报的是
    /// <c>Access to the path '…\home\cache' is denied.</c> —— 既看不出是哪个目录（路径太长被日志截断），
    /// 也看不出是创建失败还是写入失败，用户只能猜（issue #39 / #43）。
    /// </para>
    /// <para>失败只回报，不抛：要不要拦住启动由调用方决定。</para>
    /// </summary>
    internal static CacheProbeResult EnsureCacheWritable(string cacheDir)
    {
        string full = SafeFullPath(cacheDir);
        if (full.Length == 0)
            return new CacheProbeResult(false, cacheDir, CacheProbeStep.Create, "缓存路径无效（无法规范化）");

        try
        {
            Directory.CreateDirectory(full);
        }
        catch (Exception error) when (IsCacheProbeFailure(error))
        {
            return new CacheProbeResult(false, full, CacheProbeStep.Create, error.Message);
        }

        if (!Directory.Exists(full))
            return new CacheProbeResult(false, full, CacheProbeStep.Create, "创建后目录仍不存在");

        string probe = Path.Combine(full, $".launchervi-write-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] payload = System.Text.Encoding.UTF8.GetBytes("launcher vi cache probe");
                stream.Write(payload, 0, payload.Length);
                stream.Flush(true);
            }
        }
        catch (Exception error) when (IsCacheProbeFailure(error))
        {
            return new CacheProbeResult(false, full, CacheProbeStep.Write, error.Message);
        }
        finally
        {
            try
            {
                if (File.Exists(probe))
                    File.Delete(probe);
            }
            catch (Exception error) when (IsCacheProbeFailure(error))
            {
                // 试写文件删不掉只是留一个 0 字节垃圾，不影响结论。
            }
        }

        return CacheProbeResult.Success(full);
    }

    private static bool IsCacheProbeFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or NotSupportedException or ArgumentException;

    /// <summary>端口索引文件的完整路径；没有缓存根时返回空串。</summary>
    internal static string PipelineIndexPath(string cacheDir) =>
        cacheDir.Length == 0 ? string.Empty : Path.Combine(cacheDir, "pipelines", PipelineIndexFile);

    /// <summary>索引文件的字节数；-1 表示不存在（端口读不到它就会报 0 pipelines known）。</summary>
    internal static long PipelineIndexBytes(string cacheDir)
    {
        string path = PipelineIndexPath(cacheDir);
        if (path.Length == 0)
            return -1;
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? file.Length : -1;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException or PathTooLongException)
        {
            return -1;
        }
    }

    /// <summary>一行话说明"这次缓存里有没有索引"，现场看日志就能判断有没有又分流了。</summary>
    internal static string DescribePipelineIndex(string cacheDir)
    {
        long bytes = PipelineIndexBytes(cacheDir);
        return bytes >= 0
            ? $"管线索引 {PipelineIndexFile} {bytes.ToString("N0", CultureInfo.InvariantCulture)} 字节"
            : $"没有 {PipelineIndexFile}，端口读不到索引会报 0 pipelines known";
    }

    /// <summary>这个目录里有没有真正的翻译产物（<c>shaders\</c> 下有没有文件）。</summary>
    internal static bool HasTranslations(string cacheDir)
    {
        try
        {
            string shaders = Path.Combine(cacheDir, "shaders");
            return Directory.Exists(shaders) && Directory.EnumerateFileSystemEntries(shaders).Any();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>我们以前把端口的缓存指过去、现在不再使用的目录（只用来解释，绝不去删）。</summary>
    internal static IEnumerable<string> LegacyCacheDirs(LauncherSettings settings, string repo)
    {
        if (string.IsNullOrWhiteSpace(settings.GameDir))
            yield break;
        yield return Path.Combine(settings.GameDir, "cache");
        if (repo.Length > 0)
            yield return Path.Combine(settings.GameDir, "cache", "per-port",
                LauncherPaths.Slugify(repo.Replace('/', '-').Replace('\\', '-')));
    }

    /// <summary>
    /// 本次缓存选择的说明文字（LauncherJob.Log 按换行拆成多条）。
    /// 重点是把"旧目录有产物、没索引"这件事说清楚：那种目录补不出索引，只能在我们自己的根里重译一遍，
    /// 而且旧目录原样留着不动 —— 用户磁盘上那几万个文件不是我们该删的东西。
    /// </summary>
    internal static string DescribeCacheChoice(LauncherSettings settings, string cacheDir, string repo)
    {
        var lines = new List<string>();
        long bytes = PipelineIndexBytes(cacheDir);
        if (bytes >= 0)
            return $"缓存：{cacheDir}（{DescribePipelineIndex(cacheDir)}，直接续用）";

        lines.Add($"缓存：{cacheDir}（{DescribePipelineIndex(cacheDir)}）");
        string normalized = SafeFullPath(cacheDir);
        foreach (string legacy in LegacyCacheDirs(settings, repo))
        {
            string candidate = SafeFullPath(legacy);
            if (candidate.Length == 0 || string.Equals(candidate, normalized, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!HasTranslations(candidate))
                continue;
            lines.Add($"旧缓存 {candidate} 里有翻译产物但没有 {PipelineIndexFile}：索引补不回来，"
                      + $"已改在 {cacheDir} 重新建立缓存，本次会把着色器重新翻译一遍；旧目录保留，不删");
        }
        return string.Join("\n", lines);
    }

    private static string SafeFullPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Empty;
        }
    }

    /// <summary>端口的 HOME 旋钮名（<c>DARNER_HOME</c> 之类），逻辑在契约展开器那边共用。</summary>
    internal static string HomeEnvKey(string portExe) => LauncherVersionContract.HomeEnvKey(portExe);

    internal static (bool Supported, string Reason) Support(LauncherAdapter adapter)
    {
        var preload = adapter.Preload;
        if (preload is null)
            return (false, "该仓库没有提供预编译/着色器预热命令");
        if (preload.Exe.Length == 0)
            return (false, "该仓库没有预编译程序");
        return (true, string.Empty);
    }

    /// <summary>Build the precompile argv + environment without running it.</summary>
    internal static PrecompilePlan BuildPlan(LauncherAdapter adapter, LauncherSettings settings, InstalledPort? installed,
        string gameExe, string cacheDir)
    {
        var (supported, reason) = Support(adapter);
        if (!supported)
            throw new InvalidOperationException(reason);

        var preload = adapter.Preload!;
        string portDir = installed?.PortDir ?? string.Empty;
        if (portDir.Length == 0 || !LauncherPaths.TryResolveFileInside(portDir, preload.Exe, out string exe))
            throw new InvalidOperationException("预编译程序必须是已部署目录内的可执行文件");
        string target = cacheDir.Length > 0 ? cacheDir : PortCacheDir(settings, adapter.Repo);

        int jobCount = settings.Precompile.Jobs;
        var context = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["gameDir"] = settings.GameDir,
            ["gameExe"] = gameExe,
            ["portDir"] = portDir,
            ["cacheDir"] = target,
            ["dataDir"] = LauncherPaths.DataDir,
            ["repo"] = adapter.Repo,
            // 0 means "let the port decide": --jobs 0 is rejected outright, so an
            // unset count must expand to nothing and take its flag with it.
            ["jobs"] = jobCount > 0 ? jobCount.ToString(CultureInfo.InvariantCulture) : string.Empty,
            ["mode"] = settings.Precompile.Mode,
        };

        string Expand(string value) =>
            Placeholder.Replace(value, match => context.TryGetValue(match.Groups[1].Value, out var found) ? found : string.Empty);

        var args = new List<string>();
        foreach (var item in preload.ArgsTemplate)
        {
            string template = item.Literal ?? string.Empty;
            if (template.Length == 0)
                continue;
            string filled = Expand(template);
            if (filled.Length > 0)
            {
                args.Add(filled);
                continue;
            }
            // A placeholder that resolved to nothing must not leave its flag behind:
            // "--jobs" with no value makes clap exit with code 2.
            if (SinglePlaceholder.IsMatch(template) && args.Count > 0 && FlagPrefix.IsMatch(args[^1]))
                args.RemoveAt(args.Count - 1);
        }

        if (context["jobs"].Length > 0 && preload.SupportsJobs && !args.Contains("--jobs"))
            args.AddRange(["--jobs", context["jobs"]]);

        if (preload.SupportsMode)
        {
            if (context["mode"] == "used" && !args.Contains("--used"))
                args.Add("--used");
            else if (context["mode"] == "all" && !args.Contains("--all"))
                args.Add("--all");
        }

        foreach (string extra in settings.Precompile.ExtraArgs)
        {
            string filled = Expand(extra);
            if (filled.Length > 0)
                args.Add(filled);
        }

        // Extra args are appended blindly, so typing "--jobs 8" there would
        // resurrect the duplicate this function exists to avoid.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var deduped = new List<string>(args.Count);
        for (int index = 0; index < args.Count; index += 1)
        {
            string arg = args[index];
            if (SingleValueFlags.Contains(arg))
            {
                if (!seen.Add(arg))
                {
                    if (index + 1 < args.Count && !args[index + 1].StartsWith('-'))
                        index += 1;
                    continue;
                }
            }
            deduped.Add(arg);
        }

        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in preload.Env)
            env[key] = Expand(value);
        var cacheKeys = preload.CacheEnvKeys.Count > 0 ? preload.CacheEnvKeys : ["VICTORY_CACHE_DIR"];
        foreach (string key in cacheKeys)
            env[key] = target;

        // HOME 只用来钉死"端口的数据与设置文件归谁"，缓存根仍走上面的键：
        // 把 HOME 指到缓存根里会连存档一起搬走，这里刻意不这么做。
        string homeKey = HomeEnvKey(exe);
        if (!env.ContainsKey(homeKey))
            env[homeKey] = LauncherPaths.DataDir;

        return new PrecompilePlan
        {
            Exe = exe,
            Args = deduped,
            Env = env,
            Workdir = portDir,
            CacheDir = target,
            Notes = preload.Notes.Length > 0
                ? preload.Notes + "\n" + DescribeCacheChoice(settings, target, adapter.Repo)
                : DescribeCacheChoice(settings, target, adapter.Repo),
        };
    }

    // 解析逻辑在 LauncherPrecompileParsing（纯函数，可独立测试）；这里保留同名入口给既有调用方。
    internal static (double Percent, string Note)? ParseProgress(string text) => LauncherPrecompileParsing.ParseProgress(text);

    internal static (int Done, int Total, int Percent, int? MinutesLeft)? ParsePipelines(string text) =>
        LauncherPrecompileParsing.ParsePipelines(text);

    internal static int? ParseShaderCount(string text) => LauncherPrecompileParsing.ParseShaderCount(text);

    internal static (int Current, int Total)? ParseCounts(string text) => LauncherPrecompileParsing.ParseCounts(text);

    /// <summary>Run the precompile step for one deployed port.</summary>
    internal static async Task<(bool Ok, string Error, string CacheDir, int ExitCode)> RunAsync(LauncherJob job,
        LauncherAdapter adapter,
        LauncherSettings settings, InstalledPort installed, string gameExe, CancellationToken cancellation,
        IProgress<PrecompileProgress>? progress = null, bool showConsole = false)
    {
        PrecompilePlan plan;
        try
        {
            plan = BuildPlan(adapter, settings, installed, gameExe, PortCacheDir(settings, adapter.Repo));
        }
        catch (InvalidOperationException error)
        {
            return (false, error.Message, string.Empty, -1);
        }

        return await RunPlanAsync(job, plan, cancellation, progress, showConsole).ConfigureAwait(false);
    }

    /// <summary>
    /// 按已展开好的契约计划运行预编译。version.json 路径先把占位符展开成
    /// <see cref="PrecompilePlan"/> 再走这里，进度解析与日志行为与适配器路径完全一致。
    /// </summary>
    internal static async Task<(bool Ok, string Error, string CacheDir, int ExitCode)> RunPlanAsync(LauncherJob job,
        PrecompilePlan plan, CancellationToken cancellation, IProgress<PrecompileProgress>? progress = null,
        bool showConsole = false)
    {
        if (!File.Exists(plan.Exe))
            return (false, $"预编译程序不存在：{plan.Exe}", plan.CacheDir, -1);

        LauncherPaths.EnsureDir(plan.CacheDir);
        // 开局先把"这次用的是哪个缓存、里面有没有索引"写进日志：下次现场只要看一眼这两行，
        // 就知道是端口真的没东西可热，还是我们把索引和产物又拆到了两个目录。
        bool hadPipelineIndex = PipelineIndexBytes(plan.CacheDir) >= 0;
        LauncherSettings.SkipNextWarmAttemptCredit = false;
        job.Log($"预编译：{plan.Exe}");
        job.Log($"参数：{LauncherLaunch.DescribeArgv(plan.Args)}");
        job.Log($"缓存目录：{plan.CacheDir}（{DescribePipelineIndex(plan.CacheDir)}）");
        if (plan.Notes.Length > 0)
            job.Log(plan.Notes);
        job.SetProgress(2, "预编译着色器与管线", Path.GetFileName(plan.Exe));

        // 日志模式：输出仍然重定向（进度解析靠它），同时每行转发一份到镜像控制台窗口。
        using var mirror = showConsole
            ? LauncherConsoleMirror.Start(Path.GetFileName(plan.Exe))
            : null;
        if (mirror is not null)
            job.Log("日志模式：预编译输出同时显示在命令行窗口中");
        var startInfo = LauncherProcess.StartInfo(plan.Exe, plan.Args, plan.Workdir, plan.Env);
        using var process = new System.Diagnostics.Process { StartInfo = startInfo, EnableRaisingEvents = true };
        job.Attach(process);
        if (mirror is not null)
        {
            // 日志模式下这个窗口就是控制面：用户把它关掉，就等于要结束这次编译。
            mirror.WindowClosed += () =>
            {
                job.Log("日志模式的命令行窗口被关闭，结束预编译进程");
                LauncherJob.KillTree(process);
            };
        }

        double lastPercent = 0;
        int lines = 0;
        bool sawZeroKnown = false;
        var errorLines = new List<string>();
        var startedAt = DateTime.UtcNow;

        void OnLine(string? raw)
        {
            if (raw is null)
                return;
            string text = raw.TrimEnd();
            if (text.Length == 0)
                return;
            mirror?.Write(text);
            job.Log(text, "debug");
            lines += 1;
            // 端口认不出任何管线时的回执。配合"开局有没有索引"就能区分两种 0：
            // 目录里压根没有索引（我们的锅，环境问题）vs 有索引但一条也没匹配上（端口自己的事）。
            if (ZeroKnownPipelines.IsMatch(text))
                sawZeroKnown = true;

            // clap writes its complaints as "error: ..." lines; surfacing them
            // beats a bare exit code the user cannot act on.
            if (Regex.IsMatch(text, "^(error|warning):", RegexOptions.IgnoreCase))
            {
                errorLines.Add(text.Trim());
                if (errorLines.Count > 6)
                    errorLines.RemoveAt(0);
            }

            // 管线阶段要单独判一次：它的回执是 `1,400 of 74,416 pipelines (1 %) about 85 min left`，
            // ParseProgress 里没有能匹配它的形状，会返回 null。如果只在 ParseProgress 成功的分支里
            // 才去解析管线，这条线就永远走不到 —— 界面上「管线预热」的进度会一直不动。
            var pipelineProgress = ParsePipelines(text);
            if (pipelineProgress is { } pipelinesInfo)
            {
                lastPercent = Math.Max(lastPercent, pipelinesInfo.Percent);
                string note = pipelinesInfo.MinutesLeft is { } minutes
                    ? $"{pipelinesInfo.Done}/{pipelinesInfo.Total}（约剩 {minutes} 分钟）"
                    : $"{pipelinesInfo.Done}/{pipelinesInfo.Total}（{pipelinesInfo.Percent}%）";
                job.SetProgress(Math.Min(92, 4 + lastPercent / 100 * 88), "预编译着色器与管线", note);
                progress?.Report(new PrecompileProgress(lastPercent, 0, 0, note, 0,
                    pipelinesInfo.Done, pipelinesInfo.Total, pipelinesInfo.MinutesLeft));
                return;
            }

            var parsed = ParseProgress(text);
            if (parsed is { } progressInfo)
            {
                // Ports reprint older counters; the bar must never move backwards.
                lastPercent = Math.Max(lastPercent, progressInfo.Percent);
                job.SetProgress(Math.Min(92, 4 + lastPercent / 100 * 88), "预编译着色器与管线", progressInfo.Note);
                var counts = ParseCounts(text);
                // Darner 每几千个着色器才打一行 "N shaders in the cache"，这行比 file X of Y 更能说明在动。
                progress?.Report(new PrecompileProgress(lastPercent, counts?.Current ?? 0, counts?.Total ?? 0,
                    progressInfo.Note, ParseShaderCount(text) ?? 0, 0, 0, null));
                return;
            }

            double elapsed = (DateTime.UtcNow - startedAt).TotalSeconds;
            lastPercent = Math.Max(lastPercent, Ramp2(elapsed) * 100);
            job.SetProgress(Math.Min(92, Math.Max(4 + lines * 0.4, 4 + lastPercent / 100 * 88)),
                "预编译着色器与管线", text.Length > 120 ? text[..120] : text);
            progress?.Report(new PrecompileProgress(lastPercent, 0, 0, text));
        }

        // 日志模式把同一份输出也发给镜像窗口；重定向本身一直是开着的。
        process.OutputDataReceived += (_, args) => OnLine(args.Data);
        process.ErrorDataReceived += (_, args) => OnLine(args.Data);

        try
        {
            process.Start();
            // 立刻关掉 stdin：端口看到 EOF 就会走非交互分支，不会卡在提问上。
            try { process.StandardInput.Close(); } catch (InvalidOperationException) { }
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            LauncherJob.KillTree(process);
            return (false, "已取消", plan.CacheDir, -1);
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (false, $"无法启动预编译程序：{error.Message}", plan.CacheDir, -1);
        }
        finally
        {
            job.Detach(process);
        }

        if (process.ExitCode != 0)
        {
            string detail = errorLines.Count > 0 ? $"：{errorLines[^1]}" : string.Empty;
            return (false, $"预编译进程退出（代码 {process.ExitCode}）{detail}", plan.CacheDir, process.ExitCode);
        }

        // 开局没有索引 + 端口报 0 pipelines known = 这一趟根本没看见"账本"，
        // 属于环境问题（目录指错了），不是"端口跑了一遍却没产出"。这种空跑不该
        // 消耗「管线预热 2 次尝试」的额度 —— 额度耗光之后，用户把目录修好也不会
        // 再自动预热了。真正跑过、有索引却仍报 0 的，才算一次尝试。
        LauncherSettings.SkipNextWarmAttemptCredit = !hadPipelineIndex && sawZeroKnown;
        if (LauncherSettings.SkipNextWarmAttemptCredit)
            job.Log($"缓存目录里本来就没有 {PipelineIndexFile}，端口报 0 pipelines known；"
                    + "这次算环境问题，不计入管线预热尝试次数", "warn");

        job.SetProgress(100, "预编译完成", plan.CacheDir);
        job.Log("预编译完成，缓存已就绪");
        return (true, string.Empty, plan.CacheDir, process.ExitCode);
    }

    private static double Ramp2(double elapsedSeconds) => 1 - Math.Exp(-elapsedSeconds / 180);

    /// <summary>Remove a port's shader cache (used when the port version changes).</summary>
    internal static void ClearCache(LauncherSettings settings, string repo)
    {
        string dir = PortCacheDir(settings, repo);
        if (!Path.IsPathFullyQualified(dir))
            return;

        // Only ever delete inside the data dir or inside a cache dir the user chose.
        bool insideData = LauncherPaths.IsInside(LauncherPaths.DataDir, dir);
        bool insideCustom = settings.ShaderRoot.Length > 0 &&
                            Path.IsPathFullyQualified(settings.ShaderRoot) &&
                            LauncherPaths.IsInside(settings.ShaderRoot, dir);
        if (!insideData && !insideCustom)
            return;
        if (string.Equals(Path.GetFullPath(dir), Path.GetFullPath(LauncherPaths.DataDir), StringComparison.OrdinalIgnoreCase))
            return;

        LauncherPaths.DeleteTree(dir);
    }
}