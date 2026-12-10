using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>一次可选组件（extras）安装的结果。失败带一句能直接写进日志的原因。</summary>
// NeedsProxy：失败原因是「没配代理 + 直连不上」。调用方据此提示去「连接」配代理，
// 也用来决定还要不要拿端口自己的命令重试（那条同样直连，只会白等）。
internal readonly record struct RepositoryExtraInstallOutcome(bool Ok, string Message, bool NeedsProxy = false);

/// <summary>安装器的日志出口：一行文字 + 级别（"info" / "warn" / "error"），与作业日志同一套级别名。</summary>
internal delegate void ExtraLog(string line, string level);

/// <summary>
/// 端口的可选组件（DLSS / FidelityFX 这类厂商文件）的安装器。
/// <para>
/// 这一层只认 <c>version.json</c> 的 <c>extras[]</c> 契约，代码里没有任何"哪个仓库要装什么"的知识：
/// <list type="bullet">
/// <item><c>extras[].source</c> —— 启动器自己下载（走「连接」页的代理 / 镜像 / 续传），按 <c>target</c> 落盘；
/// 归档以 <c>source.sha256</c> 为键缓存在 <c>&lt;data&gt;/extras-cache/</c>，同一份内容只下一次网；</item>
/// <item><c>extras[].command</c> —— 端口自己的下载子命令，只当 source 没写或没成时兜底；</item>
/// <item><c>extras[].marker</c> —— 就绪判据（相对 target，整棵子树里找，支持通配）；</item>
/// <item>设置里 <c>extra.&lt;id&gt;</c> —— 已结算记录：<c>skip</c> / <c>done</c> / <c>failed@&lt;秒&gt;</c>，
/// 全部按 id 走，不认识任何具体 id。</item>
/// </list>
/// </para>
/// <para>
/// 为什么要有这一层：端口的下载子命令自己联网，不认启动器的代理 / 镜像设置，网络差的机器上要么下不完、
/// 要么直接失败 —— 于是"缺文件"这个状态一直成立，每次启动又问一遍。把下载收回到启动器里，
/// 并且把结果记成"已结算"，问题才不会复发。
/// </para>
/// </summary>
internal static class RepositoryExtras
{
    /// <summary>设置里每条 extras 的结算状态键前缀；后面直接接契约里的 id。</summary>
    internal const string StateKeyPrefix = "extra.";

    /// <summary>结算状态：用户跳过，永不再自动装。</summary>
    internal const string SkipState = "skip";

    /// <summary>结算状态：已装好。</summary>
    internal const string DoneState = "done";

    /// <summary>
    /// 失败后多久内不再重试。为什么要退避：部署阶段刚失败过，紧接着的启动链路会再走一遍同一个安装，
    /// 不给退避就等于让用户在一次点击里白等两遍（端口的下载子命令最坏能拖满 20 分钟）。
    /// </summary>
    private static readonly TimeSpan FailureBackoff = TimeSpan.FromMinutes(30);

    /// <summary>单个下载的硬上限：只用来挡住契约里写错的地址，正常归档远小于它。</summary>
    private const long MaxDownloadBytes = 4L * 1024 * 1024 * 1024;

    /// <summary>本地调试放行"没有 sha256 的可选文件"；默认拒绝。</summary>
    private static bool AllowUnverifiedExtras =>
        Environment.GetEnvironmentVariable("LAUNCHER_ALLOW_UNVERIFIED_EXTRAS") == "1";

    /// <summary>端口自己的下载子命令最长跑多久（老契约里它可能要下几百 MB）。</summary>
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(20);

    internal static string StateKey(string id) => StateKeyPrefix + id;

    /// <summary>用户点过"跳过"。</summary>
    internal static bool IsSkipState(string? state) =>
        string.Equals(state, SkipState, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 记成"已装好"且目标目录里确实存在契约声明的标记才算结算过。
    /// 为什么要按 <paramref name="marker"/> 判而不是按"目录非空"判：
    /// <c>state</c> 是按仓库记的（<c>extra.&lt;id&gt;</c>），但 <c>target</c> 是版本目录；
    /// 装完旧版本后 state = done，换到新版本时目录里已有端口 exe，
    /// 若只判"目录里有文件"会把新版本的整套 extras 当成已就绪直接跳过。
    /// </summary>
    internal static bool IsSettledState(string? state, string target, string marker)
    {
        if (string.IsNullOrWhiteSpace(state) || target.Length == 0)
            return false;
        bool isDone = string.Equals(state, DoneState, StringComparison.OrdinalIgnoreCase)
            || state.StartsWith(DoneState + ":", StringComparison.OrdinalIgnoreCase);
        if (!isDone)
            return false;
        return MarkerPresent(target, marker);
    }

    /// <summary>是否为可按行去重合并的管线种子清单文件。</summary>
    internal static bool IsPipelineSeedFile(string fileName) =>
        string.Equals(fileName, LauncherPipelineWarmup.LarpDrawnPipelinesFile, StringComparison.OrdinalIgnoreCase)
        || string.Equals(fileName, "quad-pipelines.txt", StringComparison.OrdinalIgnoreCase);

    /// <summary>这条 extras 是社区预置管线种子吗（落盘时需要按行合并，不能覆盖玩家已有记录）。</summary>
    internal static bool IsPipelineSeedExtra(RepositoryExtra extra)
    {
        if (IsPipelineSeedFile(Path.GetFileName(extra.Marker)))
            return true;
        return extra.Source?.Files.Any(file => IsPipelineSeedFile(file.FileName)) == true;
    }

    /// <summary>管线种子 extras 的结算状态：带上源 sha256，种子更新时能触发一次增量合并。</summary>
    internal static string SeedDoneState(RepositoryExtra extra)
    {
        string sha = extra.Source?.Files.FirstOrDefault(file => IsPipelineSeedFile(file.FileName))?.Sha256
            ?? extra.Source?.Sha256
            ?? string.Empty;
        string key = CacheKeyOf(sha);
        return key.Length > 0 ? $"{DoneState}:{key}" : DoneState;
    }

    /// <summary>管线种子 extras 是否已经把当前版本的种子合并过。</summary>
    internal static bool IsSeedSettled(string? state, string target, RepositoryExtra extra)
    {
        if (!MarkerPresent(target, extra.Marker))
            return false;
        string expected = SeedDoneState(extra);
        return string.Equals(state, expected, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>失败状态的写法：<c>failed@&lt;unix 秒&gt;</c>，退避判断只靠它，不写进别的字段。</summary>
    internal static string FailureState() =>
        "failed@" + DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

    /// <summary>最近一次失败还在退避窗口里。</summary>
    internal static bool InFailureBackoff(string? state)
    {
        if (state is null || !state.StartsWith("failed@", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!long.TryParse(state[7..], NumberStyles.Integer, CultureInfo.InvariantCulture, out long seconds))
            return false;
        TimeSpan age = DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(seconds);
        return age >= TimeSpan.Zero && age < FailureBackoff;
    }

    /// <summary>
    /// 契约声明的标记文件是否已经在 <paramref name="target"/> 里（含子目录）。
    /// 端口常把归档解成自己的层级（<c>…/Streamline/bin/x64/sl.interposer.dll</c>），所以必须递归找；
    /// marker 里可以写通配，让契约用一条模式覆盖端口换文件名的情况。
    /// </summary>
    internal static bool MarkerPresent(string target, string marker)
    {
        if (marker.Length == 0 || target.Length == 0)
            return false;
        try
        {
            // marker 可以是**目录**（larp 的 shader-replace/ 与 D3D12/ 就是目录）。
            // 以前只认文件，于是这两个 extras 每次启动都判「未就绪」→ 每次重下 11+4.5 MB，
            // 网络一抖就变成「装不上」，端口随后报 no replacement shaders 退出。
            string direct = Path.Combine(target, marker);
            if (File.Exists(direct) || Directory.Exists(direct))
                return true;
            if (!Directory.Exists(target))
                return false;

            string pattern = marker.Replace('\\', '/');
            int slash = pattern.LastIndexOf('/');
            string name = slash >= 0 ? pattern[(slash + 1)..] : pattern;
            if (name.Length == 0)
                return false;
            // 递归找时目录也要算：归档里目录本身可能就是 marker。
            if (Directory.EnumerateDirectories(target, name, SearchOption.AllDirectories).Any())
                return true;
            return Directory.EnumerateFiles(target, name, SearchOption.AllDirectories).Any();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// 把「连接」页当前生效的代理翻成 curl / Invoke-WebRequest 认的环境变量。
    /// <para>
    /// 为什么：<c>extras[].command</c> 是端口自己的下载器（Darner 那种是内嵌 PowerShell 脚本 + curl.exe），
    /// 它只认系统代理和环境变量，完全不看启动器的设置。不把代理交给它，用户配了代理也白配，
    /// 于是下载永远失败、每次启动都重问。socks5 统一写成 socks5h：让代理解 DNS，别在本地被污染。
    /// </para>
    /// </summary>
    internal static IReadOnlyDictionary<string, string> ProxyEnvironment()
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        var (mode, address) = LauncherConnectionRuntime.Settings.ProxyFor(LauncherNetworkScope.Download);
        if (mode == LauncherProxyMode.Disabled)
            return env;

        string proxy = mode == LauncherProxyMode.System ? SystemProxyAddress() : DescribeProxy(address);
        if (proxy.Length == 0)
            return env;

        // curl 认 ALL_PROXY / HTTPS_PROXY / HTTP_PROXY（大小写两种都试），一起给最省事。
        env["ALL_PROXY"] = proxy;
        env["HTTPS_PROXY"] = proxy;
        env["HTTP_PROXY"] = proxy;
        return env;
    }

    private static string DescribeProxy(Uri? address) => address is null
        ? string.Empty
        : address.Scheme.Equals("socks5", StringComparison.OrdinalIgnoreCase)
            ? $"socks5h://{address.Authority}"
            : address.GetLeftPart(UriPartial.Authority);

    private static string SystemProxyAddress()
    {
        try
        {
            var probe = new Uri("https://github.com/");
            Uri? resolved = WebRequest.GetSystemWebProxy()?.GetProxy(probe);
            return resolved is null || resolved == probe ? string.Empty : resolved.GetLeftPart(UriPartial.Authority);
        }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException)
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 装一条 extras。<c>source</c> 优先（启动器下载），没写或没成才跑端口的 <c>command</c>。
    /// 调用方负责判断"已就绪 / 已跳过 / 在退避"，这里只管装。
    /// </summary>
    internal static async Task<RepositoryExtraInstallOutcome> EnsureAsync(RepositoryExtra extra, string target,
        string portExe, string portDir, IReadOnlyDictionary<string, string> contractEnvironment,
        ExtraLog log, Action<string, double?> report, CancellationToken token,
        string repo = "", string version = "")
    {
        if (extra.Id.Length == 0)
            return new(false, "契约里这条 extras 没有 id");
        if (target.Length == 0)
            return new(false, $"契约里的 target 展开为空，不知道装到哪（{extra.Target}）");

        if (extra.Source is { IsUsable: true } source)
        {
            var outcome = await InstallFromSourceAsync(extra, source, target, log, report, token, repo, version)
                .ConfigureAwait(false);
            if (outcome.Ok)
                return outcome;
            log($"可选文件 {extra.Id}：启动器下载没成功（{outcome.Message}）", "warn");
            if (extra.Command.Count == 0)
                return outcome;
            // 没配代理时端口自己的命令同样是直连（它只读系统代理/环境变量，看不到启动器的设置），
            // 再跑一遍只会白等几分钟，所以直接放弃，把「去配代理」交给界面提示。
            if (outcome.NeedsProxy)
            {
                log($"可选文件 {extra.Id}：没配代理，端口自己的命令同样直连，跳过重试（到「设置 → 连接」配好代理后会再试）", "warn");
                return outcome;
            }
            log($"可选文件 {extra.Id}：改试端口自己的下载命令 {string.Join(' ', extra.Command)}", "info");
        }
        else if (extra.Command.Count == 0)
        {
            return new(false, "契约既没有可用的 source，也没有 command，没法自动安装");
        }

        TimeSpan commandTimeout = extra.Source is { IsUsable: true } ? TimeSpan.FromMinutes(2) : CommandTimeout;
        return await RunCommandAsync(extra, target, portExe, portDir, contractEnvironment, log, report, commandTimeout, token)
            .ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ 启动器下载（source）
    private static async Task<RepositoryExtraInstallOutcome> InstallFromSourceAsync(RepositoryExtra extra,
        RepositoryExtraSource source, string target, ExtraLog log, Action<string, double?> report,
        CancellationToken token, string repo = "", string version = "")
    {
        try
        {
            LauncherPaths.EnsureDir(target);
            return source.Files.Count > 0
                ? await InstallFilesAsync(extra, source, target, log, report, token).ConfigureAwait(false)
                : await InstallArchiveAsync(extra, source, target, log, report, token, repo, version).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // 连接超时走的也是 OperationCanceledException（HttpClient 的 ConnectTimeout=15s），
            // 直接把 error.Message 报出去会变成「The operation was canceled.」——
            // 用户会以为自己按了取消。这里换成明确的超时措辞。
            bool noProxy = ProxyEnvironment().Count == 0;
            return new(false, noProxy
                ? "连接超时：15 秒内没能连上（这台机器没配代理，GitHub 与镜像多半都连不上）"
                : "连接超时：15 秒内没能连上（检查代理是否可用）", noProxy);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                                          or HttpRequestException or NotSupportedException
                                          or ArgumentException)
        {
            token.ThrowIfCancellationRequested();
            bool noProxy = ProxyEnvironment().Count == 0;
            return new(false, error.Message, noProxy && error is HttpRequestException);
        }
    }

    /// <summary><c>source.kind = "files"</c>：逐个下单个文件，按 URL 最后一段（或 name）落盘。</summary>
    private static async Task<RepositoryExtraInstallOutcome> InstallFilesAsync(RepositoryExtra extra,
        RepositoryExtraSource source, string target, ExtraLog log, Action<string, double?> report,
        CancellationToken token)
    {
        var written = new List<string>();
        bool verified = true;
        foreach (RepositoryExtraFile file in source.Files)
        {
            token.ThrowIfCancellationRequested();
            string name = file.FileName;
            if (name.Length == 0)
                return new(false, $"files 里这条没有可用的文件名：{file.Url}");

            // source.dir / file.dir 都空时就是直接落在 target 下（FSR 那种"几个 dll 平铺"的源）。
            string relativeDir = Combine(source.Dir, file.Dir);
            string dir = relativeDir.Length == 0 ? target : SafeJoin(target, relativeDir, log);
            if (dir.Length == 0)
                return new(false, "契约里的目录跳出了 target");
            LauncherPaths.EnsureDir(dir);

            string destination = SafeJoin(dir, name, log);
            if (destination.Length == 0)
                return new(false, $"文件名不安全：{name}");

            if (IsPipelineSeedFile(name) && File.Exists(destination))
            {
                string seedTemp = destination + $".seed-{Guid.NewGuid():N}.tmp";
                try
                {
                    var seedOutcome = await DownloadWithFallbackAsync(extra, file.Url, seedTemp, file.Sha256,
                        file.SizeBytes, log, report, token).ConfigureAwait(false);
                    if (!seedOutcome.Ok)
                        return seedOutcome;
                    var (existingCount, addedCount) = LauncherLarpLaunch.MergePipelineListFile(destination, seedTemp);
                    log($"可选文件 {extra.Id}：{name} 已保留本地 {existingCount} 条记录，合并新增 {addedCount} 条预置管线", "info");
                }
                finally
                {
                    try { if (File.Exists(seedTemp)) File.Delete(seedTemp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                }
            }
            else
            {
                var outcome = await DownloadWithFallbackAsync(extra, file.Url, destination, file.Sha256, file.SizeBytes,
                    log, report, token).ConfigureAwait(false);
                if (!outcome.Ok)
                    return outcome;
            }
            written.Add(destination);
            if (file.Sha256.Length == 0)
            {
                // 目录响应本身没有签名，期望哈希也来自同一份响应，所以"没有哈希"等于完全不可校验。
                // 默认拒绝安装未校验的可选文件；本地调试可显式放开。
                if (!AllowUnverifiedExtras)
                {
                    return new(false,
                        $"契约里 {name} 没有 sha256，拒绝安装未校验的文件（调试可设 LAUNCHER_ALLOW_UNVERIFIED_EXTRAS=1）");
                }

                verified = false;
            }
        }

        return Judge(extra, target, verified, log);
    }

    /// <summary>
    /// <c>source.kind = "zip"</c>：下整个归档，按 entries 只取需要的条目再落盘。
    /// <para>
    /// 归档按 <c>source.sha256</c> 缓存在 <c>&lt;data&gt;/extras-cache/&lt;sha256&gt;.zip</c>：
    /// 同一份内容一辈子只下一次网。larp 每装一个新版本都要这套 18 MB 的着色器，
    /// 而新版本的归档和上一版逐字节相同 —— 以前每版重下一遍，现在第二次就是本机解包。
    /// </para>
    /// </summary>
    private static async Task<RepositoryExtraInstallOutcome> InstallArchiveAsync(RepositoryExtra extra,
        RepositoryExtraSource source, string target, ExtraLog log, Action<string, double?> report,
        CancellationToken token, string repo = "", string version = "")
    {
        if (source.Url.Length == 0)
            return new(false, "kind = zip 时 source.url 不能为空");

        string cacheKey = CacheKeyOf(source.Sha256);
        string archivePath;
        bool fromCache = false;
        if (cacheKey.Length == 0)
        {
            // 没有内容键就没有复用的依据（契约没写整包 sha256）：沿用老行为，只落在下载目录。
            string archiveName = FileNameOf(source.Url);
            if (archiveName.Length == 0)
                archiveName = extra.Id + ".zip";
            archivePath = Path.Combine(LauncherPaths.DownloadDir, "extras", Sanitize(archiveName));
            LauncherPaths.EnsureDir(Path.GetDirectoryName(archivePath)!);
        }
        else
        {
            archivePath = CacheArchivePath(cacheKey);
            LauncherPaths.EnsureDir(LauncherPaths.ExtrasCacheDir);
            fromCache = await CacheHitAsync(cacheKey, archivePath, source, extra.Id, log, token).ConfigureAwait(false);
        }

        if (fromCache)
        {
            log($"可选文件 {extra.Id}：命中 extras 缓存 {cacheKey}.zip" +
                $"（{LauncherPaths.FormatBytes(LengthOf(archivePath))}），不联网，直接解包", "info");
            report($"正在解包 {extra.Id}", null);
        }
        else
        {
            if (cacheKey.Length > 0)
                log($"可选文件 {extra.Id}：extras 缓存里没有 {ShortHash(cacheKey)}，开始下载", "info");
            var download = await DownloadWithFallbackAsync(extra, source.Url, archivePath, source.Sha256,
                source.SizeBytes, log, report, token, FileNameOf(source.Url)).ConfigureAwait(false);
            if (!download.Ok)
            {
                // 半成品（.part）留着给下次续传，但它不是 .zip，永远不会被当成缓存命中。
                return download;
            }
            log($"可选文件 {extra.Id}：归档 {Path.GetFileName(archivePath)} " +
                $"（{LauncherPaths.FormatBytes(LengthOf(archivePath))}）已就位，开始解包", "info");
        }

        RepositoryExtraInstallOutcome outcome;
        try
        {
            outcome = ExtractArchive(extra, source, archivePath, target, log, token, repo, version, cacheKey);
        }
        catch
        {
            // 解不开、解一半：这份归档留不得 —— 留着的话下次"命中缓存"还会在同一处再炸一遍。
            if (cacheKey.Length > 0)
                DiscardArchive(archivePath, extra.Id, "解包失败", log);
            throw;
        }

        if (outcome.Ok && cacheKey.Length > 0)
        {
            WriteMeta(cacheKey, archivePath, source, extra.Id, firstDownload: !fromCache, log);
            PruneCache(CacheMaxEntries, CacheMaxBytes, log);
        }
        return outcome;
    }

    /// <summary>
    /// 按 entries 从归档里挑条目、算落位、解出来。解包本身的失败由调用方收拾归档。
    /// 若同一分卷内已有相同 <c>source.sha256</c> 的已装版本（记在 <c>launcher-builds.json</c>），
    /// 对大小一致的既有文件直接建硬链接复用，失败时无感退回普通解包。
    /// </summary>
    internal static RepositoryExtraInstallOutcome ExtractArchive(RepositoryExtra extra, RepositoryExtraSource source,
        string archivePath, string target, ExtraLog log, CancellationToken token,
        string repo = "", string version = "", string cacheKey = "")
    {
        if (cacheKey.Length == 0)
            cacheKey = CacheKeyOf(source.Sha256);

        var entries = new List<(ZipArchiveEntry Entry, string Name)>();
        using var archive = ZipFile.OpenRead(archivePath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string name = entry.FullName.Replace('\\', '/');
            if (name.EndsWith('/') || entry.Name.Length == 0)
                continue;
            if (MatchesEntries(source.Entries, name))
                entries.Add((entry, name));
        }

        if (entries.Count == 0)
        {
            // 没命中时把归档里真实的路径抖几条出来：契约里写的是通配，写错了光看契约是看不出来的。
            var sample = archive.Entries
                .Where(item => item.Name.Length > 0)
                .Take(8)
                .Select(item => item.FullName.Replace('\\', '/'));
            log($"可选文件 {extra.Id}：归档里没有条目匹配 source.entries" +
                $"（{string.Join(", ", source.Entries)}）；归档里的路径举例：{string.Join("、", sample)}", "error");
            return new(false, "归档里没有条目匹配 source.entries");
        }

        // 归档里通常套着一层"<包名>/"；契约只要能只写 entries，就别逼它记住这个会变的目录名。
        string prefix = source.StripPrefix;
        if (prefix.Length == 0)
            prefix = CommonTopDirectory(entries.Select(item => item.Name).ToArray());

        Dictionary<string, (string FullPath, long SizeBytes)> reusable =
            CollectReusableFiles(repo, extra.Id, cacheKey, target);

        int copied = 0;
        int linked = 0;
        bool verified = source.Sha256.Length > 0;
        var manifestFiles = new List<InstalledExtraFile>(entries.Count);
        foreach ((ZipArchiveEntry entry, string name) in entries)
        {
            token.ThrowIfCancellationRequested();
            string relative = name.Length > 0 && prefix.Length > 0 && name.StartsWith(prefix, StringComparison.Ordinal)
                ? name[prefix.Length..].TrimStart('/')
                : name;
            if (relative.Length == 0)
                continue;
            if (!source.KeepLayout)
                relative = Path.GetFileName(relative);

            string relInTarget = Combine(source.Dir, relative);
            string destination = SafeJoin(target, relInTarget, log);
            if (destination.Length == 0)
                return new(false, $"归档条目路径不安全：{name}");

            LauncherPaths.EnsureDir(Path.GetDirectoryName(destination)!);

            bool hardLinked = false;
            if (reusable.TryGetValue(relInTarget, out var existing)
                && existing.SizeBytes == entry.Length
                && File.Exists(existing.FullPath)
                && LengthOf(existing.FullPath) == entry.Length)
            {
                hardLinked = TryCreateHardLink(destination, existing.FullPath);
            }

            if (hardLinked)
            {
                linked++;
            }
            else
            {
                entry.ExtractToFile(destination, overwrite: true);
                copied++;
                log($"  解出 {relInTarget}" +
                    $"（{LauncherPaths.FormatBytes(entry.Length)}）", "info");
            }

            manifestFiles.Add(new InstalledExtraFile
            {
                RelativePath = relInTarget,
                SizeBytes = entry.Length,
            });
        }

        if (linked > 0)
        {
            log($"可选文件 {extra.Id}：共落盘 {linked + copied} 个文件到 {JoinForDisplay(target, source.Dir)}" +
                $"（同分卷硬链接复用 {linked} 个，新解出 {copied} 个）", "info");
        }
        else
        {
            log($"可选文件 {extra.Id}：共解出 {copied} 个文件到 {JoinForDisplay(target, source.Dir)}", "info");
        }

        var outcome = Judge(extra, target, verified, log);
        if (outcome.Ok && cacheKey.Length > 0 && manifestFiles.Count > 0 && repo.Length > 0 && version.Length > 0)
        {
            LauncherInstalledBuilds.RecordExtraManifest(repo, version, extra.Id, new InstalledExtraManifest
            {
                SourceSha256 = cacheKey,
                Target = Path.GetFullPath(target),
                Files = manifestFiles,
            });
        }
        return outcome;
    }

    /// <summary>
    /// 从 <c>launcher-builds.json</c> 找同分卷内内容哈希一致的已落盘文件，供硬链接复用。
    /// 跨分卷、缺文件或路径越界的一律跳过，不把旧目录的脏状态带进新版本。
    /// </summary>
    private static Dictionary<string, (string FullPath, long SizeBytes)> CollectReusableFiles(
        string repo, string extraId, string cacheKey, string target)
    {
        var map = new Dictionary<string, (string FullPath, long SizeBytes)>(StringComparer.OrdinalIgnoreCase);
        if (cacheKey.Length == 0 || target.Length == 0)
            return map;

        string targetRoot = VolumeRootOf(target);
        if (targetRoot.Length == 0)
            return map;

        foreach (InstalledExtraManifest manifest in
                 LauncherInstalledBuilds.FindReusableExtraManifests(repo, extraId, cacheKey, target))
        {
            if (!string.Equals(VolumeRootOf(manifest.Target), targetRoot, StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (InstalledExtraFile file in manifest.Files)
            {
                if (file.RelativePath.Length == 0 || file.SizeBytes < 0)
                    continue;
                string key = file.RelativePath.Replace('\\', '/');
                if (map.ContainsKey(key))
                    continue;
                string candidate = SafeJoin(manifest.Target, key, static (_, _) => { });
                if (candidate.Length > 0 && File.Exists(candidate))
                    map[key] = (candidate, file.SizeBytes);
            }
        }
        return map;
    }

    private static string VolumeRootOf(string path)
    {
        try
        {
            return Path.GetPathRoot(Path.GetFullPath(path)) ?? string.Empty;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.Empty;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    /// <summary>
    /// 在同分卷内为 <paramref name="existingFile"/> 建硬链接到 <paramref name="destination"/>。
    /// 任何失败（非 NTFS、权限不足、超过链接数上限等）都返回 false，由调用方退回普通解包。
    /// </summary>
    internal static bool TryCreateHardLink(string destination, string existingFile)
    {
        if (!OperatingSystem.IsWindows())
            return false;
        try
        {
            string destFull = Path.GetFullPath(destination);
            string srcFull = Path.GetFullPath(existingFile);
            if (string.Equals(destFull, srcFull, StringComparison.OrdinalIgnoreCase))
                return false;
            if (!string.Equals(Path.GetPathRoot(destFull), Path.GetPathRoot(srcFull), StringComparison.OrdinalIgnoreCase))
                return false;
            if (File.Exists(destFull))
                File.Delete(destFull);
            return CreateHardLinkW(destFull, srcFull, IntPtr.Zero);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------ extras 归档内容缓存
    /// <summary>缓存保留的份数上限（LRU 淘汰）。larp 一个端口也就一两份，20 份足够覆盖几个端口。</summary>
    internal const int CacheMaxEntries = 20;

    /// <summary>缓存总字节上限；份数与字节两个条件谁先破就从最久没用过的那份开始删。</summary>
    internal const long CacheMaxBytes = 2048L * 1024 * 1024;

    /// <summary>可选组件就绪状态，供启动参数设置页提前提示当前选中仓库的准备情况。</summary>
    internal enum ExtraReadiness { NotApplicable, Ready, Skipped, PendingDownload }

    /// <summary>契约声明的组件总字节数（优先整包 sizeBytes，其次逐文件累加，未知返回 0）。</summary>
    internal static long ExtraSizeBytes(RepositoryExtra extra)
    {
        if (extra.Source is not { } source)
            return 0;
        if (source.SizeBytes > 0)
            return source.SizeBytes;
        long total = 0;
        foreach (RepositoryExtraFile file in source.Files)
        {
            if (file.SizeBytes > 0)
                total += file.SizeBytes;
        }
        return total;
    }

    /// <summary>
    /// 按已识别显卡厂商跳过明显用不到的厂商超分包（例如 NVIDIA 卡且未选 FSR 时跳过 fsr，
    /// 纯 AMD/Intel 卡跳过 dlss），避免启动前下载或弹窗误导用户等待数百 MB 无用组件。
    /// 未识别到显卡时不跳过，交给用户或后续逻辑决定。
    /// </summary>
    internal static bool ShouldSkipForGpu(RepositoryExtra extra, IReadOnlyDictionary<string, string> resolved,
        IReadOnlyList<GpuAdapter> adapters, out string reason)
    {
        reason = string.Empty;
        if (adapters.Count == 0 || extra.Id.Length == 0)
            return false;

        bool hasNvidia = adapters.Any(a => string.Equals(a.Vendor, "Nvidia", StringComparison.OrdinalIgnoreCase));
        bool hasAmd = adapters.Any(a => string.Equals(a.Vendor, "AMD", StringComparison.OrdinalIgnoreCase));

        if (string.Equals(extra.Id, "dlss", StringComparison.OrdinalIgnoreCase) && !hasNvidia)
        {
            reason = "未检测到 NVIDIA 显卡，自动跳过 DLSS 可选组件";
            return true;
        }

        if ((string.Equals(extra.Id, "fsr", StringComparison.OrdinalIgnoreCase)
             || string.Equals(extra.Id, "fsr4", StringComparison.OrdinalIgnoreCase))
            && hasNvidia && !hasAmd)
        {
            string fgType = resolved.TryGetValue("fgType", out string? value) ? value : string.Empty;
            if (!string.Equals(fgType, "fsr", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(fgType, "fsr4", StringComparison.OrdinalIgnoreCase))
            {
                reason = "检测到 NVIDIA 显卡且未选用 FSR，自动跳过 FSR 可选组件";
                return true;
            }
        }

        return false;
    }

    /// <summary>评估已装仓库版本里某条可选组件（如 dlss / fsr）当前的就绪状态。</summary>
    internal static ExtraReadiness CheckExtraReadiness(RepositoryVersion? version, VersionContractContext? context,
        IReadOnlyDictionary<string, string> profile, string extraId)
    {
        if (version is null || context is null || extraId.Length == 0)
            return ExtraReadiness.NotApplicable;

        RepositoryExtra? extra = version.Extras.FirstOrDefault(
            item => string.Equals(item.Id, extraId, StringComparison.OrdinalIgnoreCase));
        if (extra is null || !extra.IsActionable)
            return ExtraReadiness.NotApplicable;

        string target = LauncherVersionContract.Expand(extra.Target, context);
        if (target.Length == 0)
            return ExtraReadiness.NotApplicable;

        string stateKey = StateKeyPrefix + extra.Id;
        string state = profile.TryGetValue(stateKey, out string? saved) ? saved : string.Empty;
        if (MarkerPresent(target, extra.Marker))
            return ExtraReadiness.Ready;
        if (IsSkipState(state))
            return ExtraReadiness.Skipped;
        return ExtraReadiness.PendingDownload;
    }

    /// <summary>
    /// 把契约里的 <c>source.sha256</c> 归一成缓存键；不是 64 位十六进制就返回空串。
    /// 为什么要挑食：缓存文件名直接由它拼出来，半个哈希或带路径的值当键，等于让契约决定往哪写文件。
    /// </summary>
    internal static string CacheKeyOf(string sha256)
    {
        string text = (sha256 ?? string.Empty).Trim().ToLowerInvariant();
        if (text.Length != 64 || !text.All(char.IsAsciiHexDigit))
            return string.Empty;
        return text;
    }

    /// <summary>缓存里这份归档的路径。</summary>
    internal static string CacheArchivePath(string cacheKey) =>
        Path.Combine(LauncherPaths.ExtrasCacheDir, cacheKey + ".zip");

    /// <summary>缓存里这份归档的说明文件路径（可选，损坏只影响淘汰顺序）。</summary>
    internal static string CacheMetaPath(string cacheKey) =>
        Path.Combine(LauncherPaths.ExtrasCacheDir, cacheKey + ".json");

    /// <summary>缓存说明：来源、大小、首次下载时间、最近使用时间。为人工排查而写，读不出来也照样命中。</summary>
    private sealed class CacheMeta
    {
        public string Sha256 { get; set; } = string.Empty;
        public string Url { get; set; } = string.Empty;
        public long Bytes { get; set; }
        public string ExtrasId { get; set; } = string.Empty;
        public string FirstDownloadedAt { get; set; } = string.Empty;
        public string LastUsedAt { get; set; } = string.Empty;
    }

    private static readonly JsonSerializerOptions CacheJson = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>
    /// 缓存里有没有这份归档，而且它还是契约要的那份内容。
    /// 命中要重新算一遍 SHA-256：几 MB 只要几十毫秒，换来的是"缓存坏了就当没缓存"，
    /// 而不是每次启动都对着一个坏 zip 解包失败、又因为失败不进缓存而永远修不好。
    /// </summary>
    private static async Task<bool> CacheHitAsync(string cacheKey, string archivePath, RepositoryExtraSource source,
        string id, ExtraLog log, CancellationToken token)
    {
        try
        {
            var info = new FileInfo(archivePath);
            if (!info.Exists)
                return false;
            if (info.Length <= 0)
            {
                DiscardArchive(archivePath, id, "缓存里的归档是空的", log);
                return false;
            }
            if (source.SizeBytes > 0 && info.Length != source.SizeBytes)
            {
                DiscardArchive(archivePath, id,
                    $"缓存大小 {LauncherPaths.FormatBytes(info.Length)} 与契约登记的 " +
                    $"{LauncherPaths.FormatBytes(source.SizeBytes)} 不符", log);
                return false;
            }

            string actual = await LauncherNet.Sha256Async(archivePath, token).ConfigureAwait(false);
            if (!string.Equals(actual, cacheKey, StringComparison.Ordinal))
            {
                DiscardArchive(archivePath, id, "缓存里的归档 SHA-256 与契约不符", log);
                return false;
            }
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException)
        {
            log($"可选文件 {id}：读 extras 缓存失败（{error.Message}），改为重新下载", "warn");
            return false;
        }
    }

    /// <summary>写/更新缓存说明；失败只影响淘汰顺序，不影响这次安装，所以只记 info。</summary>
    private static void WriteMeta(string cacheKey, string archivePath, RepositoryExtraSource source, string id,
        bool firstDownload, ExtraLog log)
    {
        try
        {
            var existing = firstDownload ? null : ReadMeta(cacheKey);
            string now = DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            var meta = new CacheMeta
            {
                Sha256 = cacheKey,
                Url = source.Url,
                Bytes = LengthOf(archivePath),
                ExtrasId = id,
                FirstDownloadedAt = existing is { FirstDownloadedAt.Length: > 0 } ? existing.FirstDownloadedAt : now,
                LastUsedAt = now,
            };
            LauncherPaths.WriteAllTextAtomic(CacheMetaPath(cacheKey), JsonSerializer.Serialize(meta, CacheJson));
            if (firstDownload)
                log($"可选文件 {id}：归档已存进 extras 缓存 {cacheKey}.zip" +
                    $"（{LauncherPaths.FormatBytes(meta.Bytes)}）", "info");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                                          or ArgumentException or NotSupportedException)
        {
            log($"可选文件 {id}：缓存说明没写成（{error.Message}），不影响这次安装", "info");
        }
    }

    private static CacheMeta? ReadMeta(string cacheKey)
    {
        try
        {
            string path = CacheMetaPath(cacheKey);
            if (!File.Exists(path))
                return null;
            return JsonSerializer.Deserialize<CacheMeta>(File.ReadAllText(path), CacheJson);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                                          or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>删掉缓存里的这份归档（连同说明文件），并把原因写进日志。</summary>
    private static void DiscardArchive(string archivePath, string id, string reason, ExtraLog log)
    {
        try
        {
            if (File.Exists(archivePath))
                File.Delete(archivePath);
            string meta = Path.ChangeExtension(archivePath, ".json");
            if (File.Exists(meta))
                File.Delete(meta);
            log($"可选文件 {id}：已删除 extras 缓存 {Path.GetFileName(archivePath)}（{reason}）", "warn");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException)
        {
            log($"可选文件 {id}：删除 extras 缓存 {Path.GetFileName(archivePath)} 失败（{error.Message}）", "warn");
        }
    }

    /// <summary>
    /// 清缓存：份数或总字节超上限时，从最久没用过的那份开始删，删掉的逐个写日志。
    /// <para>
    /// 为什么按"最近使用"而不是"首次下载"：同一份归档会被很多个版本共用，按首次下载淘汰
    /// 会优先删掉最早存下、却正被新版本复用的那份，下次又得重下 —— 正好削掉这条缓存的意义。
    /// </para>
    /// 返回删掉的份数。
    /// </summary>
    internal static int PruneCache(int maxEntries, long maxBytes, ExtraLog log)
    {
        int removed = 0;
        try
        {
            if (!Directory.Exists(LauncherPaths.ExtrasCacheDir))
                return 0;

            var entries = new List<(string Path, long Bytes, DateTimeOffset Used)>();
            foreach (string path in Directory.EnumerateFiles(LauncherPaths.ExtrasCacheDir, "*.zip"))
            {
                string key = CacheKeyOf(Path.GetFileNameWithoutExtension(path));
                var meta = key.Length == 0 ? null : ReadMeta(key);
                entries.Add((path, LengthOf(path), LastUsedAt(path, meta)));
            }
            if (entries.Count == 0)
                return 0;

            long total = entries.Sum(item => item.Bytes);
            if (entries.Count <= maxEntries && total <= maxBytes)
                return 0;

            foreach (var item in entries.OrderBy(item => item.Used))
            {
                if (entries.Count - removed <= maxEntries && total <= maxBytes)
                    break;
                try
                {
                    File.Delete(item.Path);
                    string meta = Path.ChangeExtension(item.Path, ".json");
                    if (File.Exists(meta))
                        File.Delete(meta);
                    removed++;
                    total -= item.Bytes;
                    log($"extras 缓存淘汰 {Path.GetFileName(item.Path)}" +
                        $"（{LauncherPaths.FormatBytes(item.Bytes)}，最近使用 " +
                        $"{item.Used.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}）", "info");
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // 删不掉就跳过：清缓存失败不能把安装搞挂。
                    log($"extras 缓存淘汰 {Path.GetFileName(item.Path)} 失败：{error.Message}", "warn");
                }
            }

            if (removed > 0)
                log($"extras 缓存：淘汰 {removed.ToString(CultureInfo.InvariantCulture)} 份，" +
                    $"剩 {(entries.Count - removed).ToString(CultureInfo.InvariantCulture)} 份 / " +
                    $"{LauncherPaths.FormatBytes(total)}（上限 {maxEntries.ToString(CultureInfo.InvariantCulture)} 份 / " +
                    $"{LauncherPaths.FormatBytes(maxBytes)}）", "info");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            log($"extras 缓存清理跳过：{error.Message}", "warn");
        }
        return removed;
    }

    private static DateTimeOffset LastUsedAt(string archivePath, CacheMeta? meta)
    {
        if (meta is not null && DateTimeOffset.TryParse(meta.LastUsedAt, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out DateTimeOffset stamp))
            return stamp;
        try
        {
            return new DateTimeOffset(File.GetLastWriteTimeUtc(archivePath), TimeSpan.Zero);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return DateTimeOffset.MinValue;
        }
    }

    private static long LengthOf(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return 0;
        }
    }

    private static string ShortHash(string cacheKey) => cacheKey.Length <= 12 ? cacheKey : cacheKey[..12] + "…";

    /// <summary>
    /// 装完的判据：契约的 marker 在 = 一定算成功；marker 不在但契约把文件清单和 SHA-256 都写死了
    /// （说明它自己就是权威清单，我们也逐个校验过）= 算成功，同时把"marker 对不上"记成一条警告，
    /// 让契约作者去改 —— 静默当成失败会变成每次启动都重下一遍。
    /// <para>
    /// 为什么"算成功"还要留警告：larp 的 <c>shader-replace/</c> 没落盘时，日志里看不出"没装对"，
    /// 只有端口自己报 <c>no replacement shaders</c> 然后退出，用户完全不知道是哪一层的问题。
    /// 这条 warning 把 extras 名、marker 名和"去查 dir / stripPrefix"摆在同一行上。
    /// </para>
    /// </summary>
    private static RepositoryExtraInstallOutcome Judge(RepositoryExtra extra, string target,
        bool contractVerified, ExtraLog log)
    {
        if (MarkerPresent(target, extra.Marker))
            return new(true, $"{extra.Id} 已就绪（标记 {extra.Marker}）");

        if (contractVerified)
        {
            log($"extras {extra.Id} 的 marker「{extra.Marker}」未命中，但文件已按契约落盘" +
                $"（逐文件 SHA-256 全部通过，落在 {target}），仍按已安装处理；" +
                "若端口报缺文件，请检查这条 extras 的 dir / stripPrefix（marker 是相对 target 的）", "warn");
            return new(true, $"{extra.Id} 已按契约清单装好（marker 与落盘不一致，已记日志）");
        }

        return new(false, $"文件已写入 {target}，但契约的标记「{extra.Marker}」仍然找不到");
    }

    /// <summary>
    /// 候选地址按 <see cref="UrlCandidates"/> 的顺序逐个试；同一份文件用同一个 <c>.part</c>，换候选继续续传。
    /// <paramref name="displayName"/> 只影响日志：缓存里的文件名是哈希，日志里仍要让人看出下的是什么。
    /// </summary>
    private static async Task<RepositoryExtraInstallOutcome> DownloadWithFallbackAsync(RepositoryExtra extra,
        string url, string destination, string sha256, long declaredSize, ExtraLog log,
        Action<string, double?> report, CancellationToken token, string displayName = "")
    {
        string shown = displayName.Length > 0 ? displayName : Path.GetFileName(destination);
        var failures = new List<string>();
        foreach (string candidate in UrlCandidates(url))
        {
            token.ThrowIfCancellationRequested();
            string label = DescribeSource(candidate);
            log($"可选文件 {extra.Id}：从 {label} 下载 {shown}" +
                (declaredSize > 0 ? $"（登记 {LauncherPaths.FormatBytes(declaredSize)}）" : string.Empty), "info");
            report($"正在下载 {shown}", null);
            try
            {
                var progress = new Progress<(long Received, long Total)>(value =>
                {
                    string size = value.Total > 0
                        ? $"{LauncherPaths.FormatBytes(value.Received)} / {LauncherPaths.FormatBytes(value.Total)}"
                        : LauncherPaths.FormatBytes(value.Received);
                    report($"正在下载 {shown} · {size}",
                        value.Total > 0 ? Math.Clamp(value.Received * 100.0 / value.Total, 0, 100) : null);
                });
                var result = await LauncherNet.DownloadAsync(candidate, destination, MaxDownloadBytes, progress, token,
                    sha256.Length > 0 ? sha256 : null, idleTimeout: TimeSpan.FromSeconds(25)).ConfigureAwait(false);
                log($"可选文件 {extra.Id}：{shown} " +
                    $"{LauncherPaths.FormatBytes(result.Bytes)} 下载完成（{label}）", "info");
                return new(true, "下载完成");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                              or TaskCanceledException or UnauthorizedAccessException
                                              or System.Security.SecurityException or NotSupportedException)
            {
                // 每个地址失败都要留痕：只报最后一个的话，用户根本看不出"直连和镜像都试过了"。
                failures.Add($"{label}：{error.Message}");
                log($"可选文件 {extra.Id}：{label} 下载失败：{error.Message}", "warn");
            }
        }

        return new(false, failures.Count == 0
            ? "没有可用的下载地址"
            : $"全部 {failures.Count} 个地址都失败 —— {string.Join("；", failures)}");
    }

    /// <summary>
    /// 候选地址：仅对 GitHub（github.com / *.githubusercontent.com）附加镜像与备用 gh 镜像，
    /// 排第一的是「连接」页选中的镜像；非 GitHub 自建 CDN 地址直接返回原地址，避免硬拼镜像前缀导致先吃一次超时或 502。
    /// </summary>
    internal static IReadOnlyList<string> UrlCandidates(string url) =>
        UrlCandidates(url, MirrorPrefix());

    internal static IReadOnlyList<string> UrlCandidates(string url, string? preferredMirror)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || !IsGitHubHost(uri))
            return [url];

        var candidates = new List<string>();
        if (!string.IsNullOrEmpty(preferredMirror))
            candidates.Add(preferredMirror + url);
        candidates.Add(url);
        foreach (string mirror in ExtraMirrorPrefixes)
            candidates.Add(mirror + url);
        return candidates.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static bool IsGitHubHost(Uri uri) =>
        uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
        || uri.Host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase)
        || uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);

    // 与「连接」页的 gh 镜像同源；只对 http(s) 直链有效（GitHub release / raw 都能套）。
    private static readonly string[] ExtraMirrorPrefixes =
    [
        "https://ghproxy.net/",
        "https://gh-proxy.com/",
        "https://ghfast.top/",
    ];

    /// <summary>当前生效的镜像前缀（跟随「连接」页的选择）；不是镜像就 null。</summary>
    private static string? MirrorPrefix()
    {
        try
        {
            var source = LauncherConnectionRoutes
                .Resolve(LauncherConnectionRuntime.Settings, LauncherConnectionRuntime.LastProbeResults)
                .EffectiveSource;
            return source switch
            {
                LauncherConnectionSource.GhproxyNet => "https://ghproxy.net/",
                LauncherConnectionSource.GhProxyCom => "https://gh-proxy.com/",
                LauncherConnectionSource.Ghfast => "https://ghfast.top/",
                _ => null,
            };
        }
        catch (Exception error) when (error is InvalidOperationException or IOException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ 端口自己的下载命令（command）
    private static async Task<RepositoryExtraInstallOutcome> RunCommandAsync(RepositoryExtra extra, string target,
        string portExe, string portDir, IReadOnlyDictionary<string, string> contractEnvironment, ExtraLog log,
        Action<string, double?> report, TimeSpan commandTimeout, CancellationToken token)
    {
        if (portExe.Length == 0 || !File.Exists(portExe))
            return new(false, $"端口程序不在，跑不了下载命令：{portExe}");

        var env = new Dictionary<string, string>(contractEnvironment, StringComparer.Ordinal);
        var proxy = ProxyEnvironment();
        foreach ((string key, string value) in proxy)
            env[key] = value;

        string caption = $"{string.Join(' ', extra.Command)}（{Path.GetFileName(portExe)}）";
        log($"可选文件 {extra.Id}：跑端口自己的下载命令 {caption}，" +
            (proxy.Count > 0 ? $"代理 {proxy["ALL_PROXY"]}" : "没配代理，直连（端口不认启动器的镜像设置）"), "info");
        report($"正在安装 {extra.Id}", null);

        System.Diagnostics.Process? process = null;
        try
        {
            // 端口把每行都往日志里塞：它是自己联网的，出问题时日志里得有它的原话。
            process = LauncherExe.StartTracked(portExe, extra.Command, portDir, env,
                line => log(line, "info"), LauncherRuntime.Settings.Ui.LogMode);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(commandTimeout);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            if (process.ExitCode != 0)
                return new(false, $"端口下载命令退出码 {process.ExitCode}");

            return MarkerPresent(target, extra.Marker)
                ? new(true, "端口下载命令完成")
                : new(false, $"端口下载命令退出码 0，但标记「{extra.Marker}」在 {target} 里还是找不到" +
                             "（它可能把文件放到了别的目录，建议契约补 source）");
        }
        catch (OperationCanceledException)
        {
            if (process is { HasExited: false })
                LauncherJob.KillTree(process);
            token.ThrowIfCancellationRequested();
            return new(false, $"端口下载命令超过 {commandTimeout.TotalMinutes:0} 分钟没有结束，已结束它");
        }
        catch (Exception error) when (error is IOException or InvalidOperationException
                                          or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return new(false, $"端口下载命令起不来：{error.Message}");
        }
        finally
        {
            process?.Dispose();
        }
    }

    // ------------------------------------------------------------------ 小工具
    private static string DescribeSource(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            return url;
        return MirrorPrefix() is { } prefix && url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? uri.Host + "（镜像）"
            : uri.Host;
    }

    private static string FileNameOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? Path.GetFileName(uri.AbsolutePath) : string.Empty;

    private static string Sanitize(string name)
    {
        var builder = new System.Text.StringBuilder(name.Length);
        foreach (char c in name)
            builder.Append(Path.GetInvalidFileNameChars().Contains(c) ? '_' : c);
        return builder.Length == 0 ? "download" : builder.ToString();
    }

    private static string Combine(string first, string second)
    {
        string left = first.Trim('/', '\\');
        string right = second.Trim('/', '\\');
        if (left.Length == 0)
            return right;
        return right.Length == 0 ? left : left + "/" + right;
    }

    private static string JoinForDisplay(string root, string relative) =>
        relative.Length == 0 ? root : Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));

    /// <summary>
    /// 把相对路径接到目标目录下，并挡住归档里的 <c>..\</c>（zip-slip）：跳出去就直接判死，不写任何文件。
    /// </summary>
    private static string SafeJoin(string root, string relative, ExtraLog log)
    {
        string cleaned = relative.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        if (cleaned.Length == 0 || Path.IsPathRooted(cleaned))
        {
            log($"跳过不安全的归档条目：{relative}", "warn");
            return string.Empty;
        }

        string rootFull = Path.GetFullPath(root);
        string full = Path.GetFullPath(Path.Combine(rootFull, cleaned));
        string rootWithSeparator = rootFull.EndsWith(Path.DirectorySeparatorChar)
            ? rootFull
            : rootFull + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            log($"跳过跳出目标目录的条目：{relative}", "warn");
            return string.Empty;
        }
        return full;
    }

    /// <summary>所有选中条目共同的顶层目录（含结尾的 /）；没有或不止一个就空串。</summary>
    private static string CommonTopDirectory(IReadOnlyList<string> names)
    {
        if (names.Count == 0)
            return string.Empty;
        int slash = names[0].IndexOf('/');
        if (slash <= 0)
            return string.Empty;
        string top = names[0][..(slash + 1)];
        return names.All(name => name.StartsWith(top, StringComparison.Ordinal)) ? top : string.Empty;
    }

    private static bool MatchesEntries(IReadOnlyList<string> patterns, string name)
    {
        if (patterns.Count == 0)
            return true;
        return patterns.Any(pattern => GlobMatch(pattern.Replace('\\', '/'), name));
    }

    /// <summary>
    /// 极简 glob：<c>*</c> 不跨 <c>/</c>，<c>**</c> 跨，<c>**/</c> 连"一层都没有"也算，<c>?</c> 一个字符。
    /// 为什么不让 <c>*</c> 跨目录：归档里常有 <c>development/bin/x64/</c> 这种同名层级，
    /// 一条 <c>*/bin/x64/*.dll</c> 就该只命中要的那一份；要"任意深度"就显式写 <c>**</c>。
    /// </summary>
    private static bool GlobMatch(string pattern, string name)
    {
        var regex = new System.Text.StringBuilder("^");
        for (int index = 0; index < pattern.Length; index++)
        {
            char c = pattern[index];
            switch (c)
            {
                case '*':
                    if (index + 1 < pattern.Length && pattern[index + 1] == '*')
                    {
                        index++;
                        // **/ 表示"零到任意层目录"：包在一层顶层目录里的归档和摊平的归档用同一条模式。
                        if (index + 1 < pattern.Length && pattern[index + 1] == '/')
                        {
                            regex.Append("(?:.*/)?");
                            index++;
                        }
                        else
                        {
                            regex.Append(".*");
                        }
                    }
                    else
                    {
                        regex.Append("[^/]*");
                    }
                    break;
                case '?':
                    regex.Append("[^/]");
                    break;
                default:
                    regex.Append(Regex.Escape(c.ToString()));
                    break;
            }
        }
        regex.Append('$');
        return Regex.IsMatch(name, regex.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
    }
}



