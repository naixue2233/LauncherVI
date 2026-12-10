using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

internal sealed class DeployOutcome
{
    internal InstalledPort? Port { get; init; }
    internal string? Error { get; init; }
    internal bool Skipped { get; init; }
    internal bool Ok => Port is not null;
}

/// <summary>
/// Deploy engine: resolve release -> pick asset -> download -> extract -> find exe.
/// Conservative by design: it never invents an artifact. A repository with no
/// release fails with the adapter's skip reason instead of deploying something
/// arbitrary.
/// </summary>
internal static class LauncherDeploy
{
    private const long MaxAssetBytes = 8L * 1024 * 1024 * 1024;
    private static readonly Regex UnsafeName = new(@"[\\/:*?""<>|]", RegexOptions.Compiled);

    /// <summary>Score an asset: higher means more likely the Windows build we want.</summary>
    internal static double ScoreAsset(AdapterAsset asset, LauncherAdapter adapter)
    {
        string name = asset.Name ?? string.Empty;
        string lower = name.ToLowerInvariant();
        double score = 0;

        if ((lower.Contains("source code") || lower.EndsWith(".tar.gz")) && !lower.Contains("win"))
            score -= 50;
        if (lower.Contains("win") || lower.Contains("x64") || lower.Contains("x86_64") || lower.Contains("amd64"))
            score += 25;
        if (lower.Contains("linux") || lower.Contains("proton") || lower.Contains("steamdeck") ||
            lower.Contains("macos") || lower.Contains("darwin") || lower.Contains("android"))
            score -= 40;
        if (lower.Contains("debug") || lower.Contains("pdb") || lower.Contains("symbols") ||
            lower.Contains("sdk") || lower.Contains("source"))
            score -= 30;

        score += LauncherArchive.KindOf(name) switch
        {
            "zip" => 12,
            "7z" => 8,
            "installer" => 4,
            "rar" => -5,
            _ => -10,
        };

        string pattern = adapter.Release?.AssetPattern ?? string.Empty;
        if (pattern.Length > 0)
        {
            try
            {
                if (Regex.IsMatch(name, pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(200)))
                    score += 100;
            }
            catch (Exception error) when (error is ArgumentException or RegexMatchTimeoutException)
            {
                // A bad pattern from a remote manifest must not break deployment.
            }
        }

        if (asset.Size > 0)
            score += Math.Min(20, Math.Log10(Math.Max(1, asset.Size)) * 3);
        return score;
    }

    internal static AdapterAsset? PickAsset(IReadOnlyList<AdapterAsset> assets, LauncherAdapter adapter)
    {
        var usable = assets.Where(asset => LauncherArchive.KindOf(asset.Name) != "other" ||
                                           Regex.IsMatch(asset.Name ?? string.Empty, @"\.(exe|zip|7z|rar|tgz)$",
                                               RegexOptions.IgnoreCase)).ToList();
        if (usable.Count == 0)
            return null;
        return usable.OrderByDescending(asset => ScoreAsset(asset, adapter)).First();
    }

    internal static AdapterRelease? PickRelease(IReadOnlyList<AdapterRelease> releases)
    {
        var list = releases.Where(release => !string.IsNullOrWhiteSpace(release.Tag)).ToList();
        if (list.Count == 0)
            return null;
        return list.OrderByDescending(release => ParseDate(release.PublishedAt)).First();
    }

    /// <summary>
    /// 本地已有产物是否可直接复用：适配器契约里没有哈希，只能核对大小；
    /// 只要解压/校验阶段报错都会让本次部署失败，不会静默装坏包。
    /// </summary>
    private static bool VerifyCachedArchive(string archive, long expectedSize)
    {
        try
        {
            return expectedSize <= 0 || new FileInfo(archive).Length == expectedSize;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static DateTime ParseDate(string value) =>        DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var parsed)
            ? parsed
            : DateTime.MinValue;

    /// <summary>Fetch the release list from GitHub when the adapter snapshot is stale.</summary>
    internal static async Task<IReadOnlyList<AdapterRelease>> FetchReleasesAsync(string repo, CancellationToken cancellation)
    {
        if (!GithubApi.IsValidRepo(repo))
            throw new ArgumentException("仓库标识不合法");

        var node = await GithubApi.ReleasesAsync(repo, string.Empty, cancellation).ConfigureAwait(false);
        if (node is not JsonArray array)
            throw new InvalidDataException("GitHub 返回的发布列表格式不正确");

        var releases = new List<AdapterRelease>();
        foreach (var child in array.OfType<JsonObject>())
        {
            if (child["draft"]?.GetValue<bool>() == true)
                continue;
            string tag = child["tag_name"]?.GetValue<string>() ?? string.Empty;
            if (tag.Length == 0)
                continue;

            releases.Add(new AdapterRelease
            {
                Tag = tag,
                Name = child["name"]?.GetValue<string>() ?? tag,
                PublishedAt = child["published_at"]?.GetValue<string>() ?? string.Empty,
                Page = child["html_url"]?.GetValue<string>() ?? $"https://github.com/{repo}/releases/tag/{tag}",
                Assets = child["assets"] is JsonArray assets
                    ? assets.OfType<JsonObject>().Select(asset => new AdapterAsset
                    {
                        Name = asset["name"]?.GetValue<string>() ?? string.Empty,
                        Size = asset["size"]?.GetValue<long>() ?? 0,
                        Url = asset["browser_download_url"]?.GetValue<string>() ?? string.Empty,
                        Kind = LauncherArchive.KindOf(asset["name"]?.GetValue<string>()),
                    }).Where(asset => asset.Url.Length > 0).ToList()
                    : [],
            });
        }
        return releases;
    }

    /// <summary>
    /// Decide whether an archive's single top-level folder should be lifted.
    /// The manifest's entry hint is the only thing that can tell the shapes apart.
    /// </summary>
    internal static (string Wrapper, bool Lift) PlanStripRoot(string staging, string exeHint, LauncherAdapter adapter)
    {
        if (!adapter.Deploy.StripRootDir)
            return (string.Empty, false);

        string[] entries;
        try
        {
            entries = Directory.GetFileSystemEntries(staging);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (string.Empty, false);
        }

        if (entries.Length != 1 || !Directory.Exists(entries[0]))
            return (string.Empty, false);

        string wrapper = Path.GetFileName(entries[0]);
        string hint = (exeHint ?? string.Empty).Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar);
        if (hint.Length == 0)
            return (wrapper, true);

        bool atRoot = File.Exists(Path.Combine(staging, hint)) || Directory.Exists(Path.Combine(staging, hint));
        bool insideWrapper = File.Exists(Path.Combine(staging, wrapper, hint)) ||
                             Directory.Exists(Path.Combine(staging, wrapper, hint));
        if (atRoot)
            return (wrapper, false);
        if (insideWrapper)
            return (wrapper, true);
        if (string.Equals(hint.Split(Path.DirectorySeparatorChar)[0], wrapper, StringComparison.OrdinalIgnoreCase))
            return (wrapper, false);
        return (wrapper, true);
    }

    /// <summary>Deploy one adapter into the deploy root. Runs on a job thread.</summary>
    internal static async Task<DeployOutcome> DeployAsync(LauncherJob job, LauncherAdapter adapter, LauncherCatalog catalog,
        bool preferGithub, CancellationToken cancellation)
    {
        if (!adapter.Deployable)
            return new DeployOutcome { Error = adapter.SkipReason, Skipped = true };

        var settings = LauncherSettingsStore.Current;
        string repo = adapter.Repo;
        job.SetProgress(2, "解析发布信息", repo);
        job.Log($"仓库：{repo}");
        job.Log($"适配：{adapter.FamilyLabel} · 部署方式 {adapter.Deploy.Strategy}");

        // 1. release ---------------------------------------------------------
        AdapterRelease? release = null;
        string releaseSource = "adapter";
        if (!preferGithub && adapter.Release is { Assets.Count: > 0 } pinned)
        {
            release = pinned;
        }
        else
        {
            job.Log("查询 GitHub Releases…");
            try
            {
                var releases = await FetchReleasesAsync(repo, cancellation).ConfigureAwait(false);
                release = PickRelease(releases);
                releaseSource = "github";
            }
            catch (Exception error) when (error is HttpRequestException or InvalidDataException or ArgumentException
                                              or OperationCanceledException)
            {
                return new DeployOutcome { Error = $"无法获取发布信息：{error.Message}" };
            }
            if (release is null)
                return new DeployOutcome { Error = adapter.SkipReason.Length > 0 ? adapter.SkipReason : "该仓库没有发布任何 Release，无法一键部署" };
        }

        var asset = PickAsset(release.Assets, adapter);
        if (asset is null)
            return new DeployOutcome { Error = "该 Release 没有可用的构建产物（可能只提供源码）" };
        if (!LauncherNet.IsHttpsUrl(asset.Url))
            return new DeployOutcome { Error = "发布产物的下载地址不是 HTTPS" };

        string tag = release.Tag.Length > 0 ? release.Tag : release.Name;
        job.Log($"发布版本：{tag}（{(releaseSource == "adapter" ? "内置清单" : "GitHub")}）");
        job.Log($"产物：{asset.Name}{(asset.Size > 0 ? $"（{asset.Size / 1048576.0:0.0} MB）" : string.Empty)}");
        job.SetProgress(6, "下载构建产物", asset.Name);

        // 2. download --------------------------------------------------------
        string downloadDir = LauncherPaths.EnsureDir(Path.Combine(LauncherPaths.DownloadDir,
            LauncherPaths.RepoSegment(repo), LauncherPaths.Slugify(tag)));
        string archive = Path.Combine(downloadDir, UnsafeName.Replace(asset.Name, "_"));

        bool complete = false;
        try
        {
            if (File.Exists(archive) && VerifyCachedArchive(archive, asset.Size))
                complete = true;
        }
        catch (IOException)
        {
        }

        if (complete)
        {
            job.Log("本地已有完整产物，跳过下载");
        }
        else
        {
            long lastReport = 0;
            var progress = new Progress<(long Received, long Total)>(report =>
            {
                long now = Environment.TickCount64;
                if (now - lastReport < 180 && report.Total > 0 && report.Received < report.Total)
                    return;
                lastReport = now;
                double percent = report.Total > 0 ? report.Received * 100.0 / report.Total : 0;
                job.SetProgress(6 + percent * 0.6, "下载构建产物",
                    $"{report.Received / 1048576.0:0.0} / {(report.Total > 0 ? (report.Total / 1048576.0).ToString("0.0") : "?")} MB");
            });

            try
            {
                await LauncherNet.DownloadAsync(asset.Url, archive, MaxAssetBytes, progress, cancellation)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
                                              or OperationCanceledException)
            {
                return new DeployOutcome { Error = $"下载失败：{error.Message}" };
            }
        }
        job.ThrowIfCancelled();

        // 3. deploy ----------------------------------------------------------
        // 仓库位置只从「显式部署目录 → 游戏目录下的 repo」得出：没选游戏目录时这里是空串，
        // 不再回落到数据目录（C 盘那份本地目录），下面这句检查会把它拦下来。
        string deployRoot = settings.EffectivePortsDir;
        if (!Path.IsPathFullyQualified(deployRoot))
            return new DeployOutcome { Error = "仓库位置还没定：请先在设置里选择游戏目录" };
        LauncherPaths.EnsureDir(deployRoot);

        string portDir = Path.Combine(deployRoot, LauncherPaths.RepoSegment(repo));
        if (!LauncherPaths.IsInside(deployRoot, portDir))
            return new DeployOutcome { Error = "部署目录越界" };

        string exeHint = adapter.Launch?.Exe ?? string.Empty;
        job.SetProgress(70, "部署到本地目录", portDir);
        job.Log($"目标目录：{portDir}");

        string assetKind = LauncherArchive.KindOf(asset.Name);
        bool singleExe = adapter.Deploy.Strategy == "single-exe" || assetKind == "installer";
        if (singleExe)
        {
            string staging = portDir + ".staging";
            LauncherPaths.DeleteTree(staging);
            try
            {
                LauncherPaths.EnsureDir(staging);
                File.Copy(archive, Path.Combine(staging, Path.GetFileName(archive)), overwrite: true);
                LauncherPaths.ReplaceDirectory(staging, portDir);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                LauncherPaths.DeleteTree(staging);
                return new DeployOutcome { Error = $"写入部署目录失败：{error.Message}" };
            }
            job.Log($"已放置可执行文件：{Path.GetFileName(archive)}");
        }
        else
        {
            string staging = portDir + ".staging";
            LauncherPaths.DeleteTree(staging);
            LauncherPaths.EnsureDir(staging);
            job.SetProgress(74, "解压构建产物", asset.Name);
            try
            {
                await LauncherArchive.ExtractAsync(archive, staging,
                    line => job.Log(line.TrimEnd(), "debug"), cancellation).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException
                                              or NotSupportedException or OperationCanceledException
                                              or UnauthorizedAccessException)
            {
                LauncherPaths.DeleteTree(staging);
                return new DeployOutcome { Error = $"解压失败：{error.Message}" };
            }

            var (wrapper, lift) = PlanStripRoot(staging, exeHint, adapter);
            string sourceRoot = lift && wrapper.Length > 0 ? Path.Combine(staging, wrapper) : staging;
            if (wrapper.Length > 0)
                job.Log(lift ? $"已跳过压缩包顶层目录：{wrapper}" : $"保留压缩包顶层目录：{wrapper}");

            job.SetProgress(84, "写入部署目录", portDir);
            try
            {
                LauncherPaths.ReplaceDirectory(sourceRoot, portDir);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return new DeployOutcome { Error = $"写入部署目录失败：{error.Message}" };
            }
            finally
            {
                LauncherPaths.DeleteTree(staging);
            }
        }

        // 4. locate the entry -------------------------------------------------
        job.SetProgress(92, "定位启动程序");
        string exe = string.Empty;
        if (singleExe)
        {
            exe = Path.Combine(portDir, Path.GetFileName(archive));
        }
        else if (exeHint.Length > 0)
        {
            string hinted = Path.Combine(portDir, exeHint.Replace('\\', Path.DirectorySeparatorChar)
                .Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(hinted))
                exe = hinted;
            else
                job.Log($"清单指定的启动程序不存在：{exeHint}，改为自动搜索", "warn");
        }

        if (exe.Length == 0)
            exe = LauncherExe.Find(portDir) ?? string.Empty;
        if (exe.Length == 0 || !LauncherPaths.TryResolveFileInside(portDir, exe, out exe))
            return new DeployOutcome { Error = "部署完成，但目录内没有找到可执行文件；请在设置中手动指定启动程序" };

        string relative = LauncherExe.RelativeExe(portDir, exe).Replace('\\', '/');
        job.Log($"启动程序：{relative}");
        job.SetProgress(97, "登记安装信息");

        long sizeBytes = LauncherPaths.DirSize(portDir);
        var entry = new InstalledPort
        {
            Repo = repo,
            PortDir = portDir,
            Exe = relative,
            Version = tag,
            DeployedAt = DateTime.UtcNow.ToString("o"),
            SizeBytes = sizeBytes,
            AdapterId = adapter.Id,
            Source = asset.Url,
        };

        settings.MarkInstalled(entry);
        LauncherSettingsStore.Save(settings);
        job.SetProgress(100, "部署完成", $"{sizeBytes / 1048576.0:0} MB");
        job.Log($"部署完成：{relative}（{sizeBytes / 1048576.0:0} MB）");
        return new DeployOutcome { Port = entry };
    }

    /// <summary>Register a folder the user already extracted by hand.</summary>
    internal static DeployOutcome Adopt(string repo, string dir, string? exePath = null)
    {
        if (!Path.IsPathFullyQualified(dir) || !Directory.Exists(dir))
            return new DeployOutcome { Error = "目录不存在" };

        string exe = exePath is { Length: > 0 } && LauncherPaths.TryResolveFileInside(dir, exePath, out var selectedExe)
            ? selectedExe
            : LauncherExe.Find(dir) ?? string.Empty;
        if (exe.Length == 0 || !LauncherPaths.TryResolveFileInside(dir, exe, out exe))
            return new DeployOutcome { Error = "该目录内没有找到可执行文件" };

        var settings = LauncherSettingsStore.Current;
        var entry = new InstalledPort
        {
            Repo = repo,
            PortDir = dir,
            Exe = LauncherExe.RelativeExe(dir, exe).Replace('\\', '/'),
            Version = "local",
            DeployedAt = DateTime.UtcNow.ToString("o"),
            SizeBytes = LauncherPaths.DirSize(dir),
            AdapterId = settings.FindInstalled(repo)?.AdapterId ?? string.Empty,
            Source = "adopt",
        };
        settings.MarkInstalled(entry);
        LauncherSettingsStore.Save(settings);
        return new DeployOutcome { Port = entry };
    }

    /// <summary>Delete a deployed port and its install record.</summary>
    internal static bool Remove(string repo, bool deleteFiles)
    {
        var settings = LauncherSettingsStore.Current;
        var entry = settings.FindInstalled(repo);
        if (entry is null)
            return false;

        // Only delete a fully qualified folder, and never the data dir or one of its ancestors.
        if (deleteFiles && Path.IsPathFullyQualified(entry.PortDir) &&
            !LauncherPaths.IsInside(entry.PortDir, LauncherPaths.DataDir))
        {
            LauncherPaths.DeleteTree(entry.PortDir);
        }

        settings.UnmarkInstalled(repo);
        LauncherSettingsStore.Save(settings);
        return true;
    }
}
