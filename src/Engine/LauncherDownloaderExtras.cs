using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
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
/// <item><c>extras[].source</c> —— 启动器自己下载（走「连接」页的代理 / 镜像 / 续传），按 <c>target</c> 落盘；</item>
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

    /// <summary>端口自己的下载子命令最长跑多久（老契约里它可能要下几百 MB）。</summary>
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromMinutes(20);

    internal static string StateKey(string id) => StateKeyPrefix + id;

    /// <summary>用户点过"跳过"。</summary>
    internal static bool IsSkipState(string? state) =>
        string.Equals(state, SkipState, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 记成"已装好"且目标目录里还有东西才算结算过。
    /// 为什么要看目录：用户自己清过 <c>nvidia-sdk</c> 之后就该重装，而不是被一个过期的 done 卡住。
    /// </summary>
    internal static bool IsSettledState(string? state, string target)
    {
        if (!string.Equals(state, DoneState, StringComparison.OrdinalIgnoreCase) || target.Length == 0)
            return false;
        try
        {
            return Directory.Exists(target)
                && Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Any();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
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
            if (File.Exists(Path.Combine(target, marker)))
                return true;
            if (!Directory.Exists(target))
                return false;

            string pattern = marker.Replace('\\', '/');
            int slash = pattern.LastIndexOf('/');
            string name = slash >= 0 ? pattern[(slash + 1)..] : pattern;
            if (name.Length == 0)
                return false;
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
        ExtraLog log, Action<string, double?> report, CancellationToken token)
    {
        if (extra.Id.Length == 0)
            return new(false, "契约里这条 extras 没有 id");
        if (target.Length == 0)
            return new(false, $"契约里的 target 展开为空，不知道装到哪（{extra.Target}）");

        if (extra.Source is { IsUsable: true } source)
        {
            var outcome = await InstallFromSourceAsync(extra, source, target, log, report, token)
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
        CancellationToken token)
    {
        try
        {
            LauncherPaths.EnsureDir(target);
            return source.Files.Count > 0
                ? await InstallFilesAsync(extra, source, target, log, report, token).ConfigureAwait(false)
                : await InstallArchiveAsync(extra, source, target, log, report, token).ConfigureAwait(false);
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

            var outcome = await DownloadWithFallbackAsync(extra, file.Url, destination, file.Sha256, file.SizeBytes,
                log, report, token).ConfigureAwait(false);
            if (!outcome.Ok)
                return outcome;
            written.Add(destination);
            if (file.Sha256.Length == 0)
                verified = false;
        }

        return Judge(extra, target, verified, log);
    }

    /// <summary><c>source.kind = "zip"</c>：下整个归档，按 entries 只取需要的条目再落盘。</summary>
    private static async Task<RepositoryExtraInstallOutcome> InstallArchiveAsync(RepositoryExtra extra,
        RepositoryExtraSource source, string target, ExtraLog log, Action<string, double?> report,
        CancellationToken token)
    {
        if (source.Url.Length == 0)
            return new(false, "kind = zip 时 source.url 不能为空");

        string archiveName = FileNameOf(source.Url);
        if (archiveName.Length == 0)
            archiveName = extra.Id + ".zip";
        string archivePath = Path.Combine(LauncherPaths.DownloadDir, "extras", Sanitize(archiveName));
        LauncherPaths.EnsureDir(Path.GetDirectoryName(archivePath)!);

        var download = await DownloadWithFallbackAsync(extra, source.Url, archivePath, source.Sha256, source.SizeBytes,
            log, report, token).ConfigureAwait(false);
        if (!download.Ok)
            return download;
        log($"可选文件 {extra.Id}：归档 {Path.GetFileName(archivePath)} " +
            $"（{LauncherPaths.FormatBytes(new FileInfo(archivePath).Length)}）已就位，开始解包", "info");

        var entries = new List<(ZipArchiveEntry Entry, string Name)>();
        using (var archive = ZipFile.OpenRead(archivePath))
        {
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

            int copied = 0;
            bool verified = source.Sha256.Length > 0;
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

                string destination = SafeJoin(target, Combine(source.Dir, relative), log);
                if (destination.Length == 0)
                    return new(false, $"归档条目路径不安全：{name}");

                LauncherPaths.EnsureDir(Path.GetDirectoryName(destination)!);
                entry.ExtractToFile(destination, overwrite: true);
                copied++;
                log($"  解出 {Combine(source.Dir, relative)}" +
                    $"（{LauncherPaths.FormatBytes(entry.Length)}）", "info");
            }

            log($"可选文件 {extra.Id}：共解出 {copied} 个文件到 {JoinForDisplay(target, source.Dir)}", "info");
            return Judge(extra, target, verified, log);
        }
    }

    /// <summary>
    /// 装完的判据：契约的 marker 在 = 一定算成功；marker 不在但契约把文件清单和 SHA-256 都写死了
    /// （说明它自己就是权威清单，我们也逐个校验过）= 算成功，同时把"marker 对不上"记成一条警告，
    /// 让契约作者去改 —— 静默当成失败会变成每次启动都重下一遍。
    /// </summary>
    private static RepositoryExtraInstallOutcome Judge(RepositoryExtra extra, string target,
        bool contractVerified, ExtraLog log)
    {
        if (MarkerPresent(target, extra.Marker))
            return new(true, $"{extra.Id} 已就绪（标记 {extra.Marker}）");

        if (contractVerified)
        {
            log($"可选文件 {extra.Id}：契约里的 marker「{extra.Marker}」在 {target} 里找不到，" +
                "但契约给了逐文件 SHA-256 且全部校验通过，按已安装处理（建议契约把 marker 改成实际文件名或通配）", "warn");
            return new(true, $"{extra.Id} 已按契约清单装好（marker 与落盘不一致，已记日志）");
        }

        return new(false, $"文件已写入 {target}，但契约的标记「{extra.Marker}」仍然找不到");
    }

    /// <summary>
    /// 候选地址按 <see cref="UrlCandidates"/> 的顺序逐个试；同一份文件用同一个 <c>.part</c>，换候选继续续传。
    /// </summary>
    private static async Task<RepositoryExtraInstallOutcome> DownloadWithFallbackAsync(RepositoryExtra extra,
        string url, string destination, string sha256, long declaredSize, ExtraLog log,
        Action<string, double?> report, CancellationToken token)
    {
        var failures = new List<string>();
        foreach (string candidate in UrlCandidates(url))
        {
            token.ThrowIfCancellationRequested();
            string label = DescribeSource(candidate);
            log($"可选文件 {extra.Id}：从 {label} 下载 {Path.GetFileName(destination)}" +
                (declaredSize > 0 ? $"（登记 {LauncherPaths.FormatBytes(declaredSize)}）" : string.Empty), "info");
            report($"正在下载 {Path.GetFileName(destination)}", null);
            try
            {
                var progress = new Progress<(long Received, long Total)>(value =>
                {
                    string size = value.Total > 0
                        ? $"{LauncherPaths.FormatBytes(value.Received)} / {LauncherPaths.FormatBytes(value.Total)}"
                        : LauncherPaths.FormatBytes(value.Received);
                    report($"正在下载 {Path.GetFileName(destination)} · {size}",
                        value.Total > 0 ? Math.Clamp(value.Received * 100.0 / value.Total, 0, 100) : null);
                });
                var result = await LauncherNet.DownloadAsync(candidate, destination, MaxDownloadBytes, progress, token,
                    sha256.Length > 0 ? sha256 : null, idleTimeout: TimeSpan.FromSeconds(25)).ConfigureAwait(false);
                log($"可选文件 {extra.Id}：{Path.GetFileName(result.File)} " +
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
    /// 候选地址 = 「连接」页选中的那个源排第一，然后是直连和其余 gh 镜像。
    /// 为什么要全给一遍：GitHub 直连在有些线路上超时，用户没改过「连接」页（默认 GitHub）时
    /// 也得能自动落到镜像上，否则一次失败就等于永远失败。
    /// </summary>
    private static IReadOnlyList<string> UrlCandidates(string url)
    {
        var candidates = new List<string>();
        if (MirrorPrefix() is { } preferred)
            candidates.Add(preferred + url);
        candidates.Add(url);
        foreach (string mirror in ExtraMirrorPrefixes)
            candidates.Add(mirror + url);
        return candidates.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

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



