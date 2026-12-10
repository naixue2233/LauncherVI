using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>
/// Data directory and port path helpers.
/// Mirrors the Electron launcher's lib/paths.js: one data root, one folder name
/// per repository, and slug rules that never produce an empty or unsafe segment.
/// </summary>
internal static class LauncherPaths
{
    private static readonly Regex UnsafeSegment = new(@"[\\/:*?""<>|]", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex SlugNoise = new(@"[^a-z0-9._-]+", RegexOptions.Compiled);
    private static readonly Regex SlugTrim = new(@"^-+|-+$", RegexOptions.Compiled);

    /// <summary>数据目录是从哪儿来的：环境变量 &gt; 锚点文件 &gt; 默认目录，逐级回落。</summary>
    internal enum DataDirOrigin
    {
        Default = 0,
        AnchorFile = 1,
        Environment = 2,
    }

    /// <summary>
    /// 数据根目录：启动器自己管理的一切文件都在这里。可在「设置 → 通用 → 数据目录」改到别的盘，
    /// 改完把指针写进固定位置的 data-root.txt，下次启动按指针解析。
    /// </summary>
    private static string? _dataDir;
    private static string? _configuredDataDir;
    private static DataDirOrigin _origin = DataDirOrigin.Default;

    internal static string DataDir
    {
        get
        {
            EnsureResolved();
            return _dataDir!;
        }
        private set => _dataDir = value;
    }

    /// <summary>用户选过（或环境变量指定）的路径；没设过是空串。它可能已经不在了。</summary>
    internal static string ConfiguredDataDir
    {
        get
        {
            EnsureResolved();
            return _configuredDataDir ?? string.Empty;
        }
    }

    /// <summary>这次会话的数据目录是谁定的（界面据此说明"为什么改了不生效"）。</summary>
    internal static DataDirOrigin Origin
    {
        get
        {
            EnsureResolved();
            return _origin;
        }
    }

    /// <summary>
    /// 配置过但在磁盘上找不到、于是回落到默认目录时的说明；正常是 null。
    /// 不抛、不崩，只留一句话给界面与日志。
    /// </summary>
    internal static string? DataDirWarning { get; private set; }

    /// <summary>免管理员的默认数据目录（%LOCALAPPDATA%\LauncherVI）。</summary>
    internal static string DefaultDataDir { get; } = ResolveDefaultDataDir();

    /// <summary>指向自定义数据目录的固定指针文件；它永远留在默认目录里。</summary>
    internal static string DataRootAnchorFile => Path.Combine(DefaultDataDir, "data-root.txt");

    internal static string LogDir => Path.Combine(DataDir, "logs");
    internal static string CacheDir => Path.Combine(DataDir, "cache");
    internal static string IconCacheDir => Path.Combine(CacheDir, "icons");
    internal static string DownloadDir => Path.Combine(DataDir, "downloads");

    /// <summary>
    /// 端口可选文件（extras）归档的内容缓存：<c>&lt;sha256&gt;.zip</c> + <c>&lt;sha256&gt;.json</c>。
    /// 为什么不在 <see cref="CacheDir"/> 底下：那份 cache 是"随时可以整个删掉"的派生数据，
    /// 而这里存的是下载成本很高（larp 一套 18 MB、网络差的机器还会失败）的原始归档，
    /// 换版本、换端口都要接着用，被一次"清缓存"顺手带走就等于每次都重下。
    /// </summary>
    internal static string ExtrasCacheDir => Path.Combine(DataDir, "extras-cache");

    internal static string SaveBackupDir => Path.Combine(DataDir, "save-backups");
    internal static string DefaultPortsDir => Path.Combine(DataDir, "ports");
    internal static string SettingsFile => Path.Combine(DataDir, "settings.json");
    internal static string DashboardCacheFile => Path.Combine(CacheDir, "dashboard.json");
    internal static string DashboardMetaFile => Path.Combine(CacheDir, "dashboard.meta.json");
    internal static string RemoteAdaptersFile => Path.Combine(CacheDir, "adapters.remote.json");
    /// <summary>本次会话（这次启动）的日志。启动时把上一次的这份折进历史。</summary>
    internal static string LogFile => Path.Combine(LogDir, "launcher.log");

    /// <summary>
    /// 历史日志：按会话分段追加，每段以「===== session 时间 =====」开头。
    /// 文件名是用户要的 launcherlog_old.txt，别改 —— 群友按这个名字发文件。
    /// </summary>
    internal static string LogHistoryFile => Path.Combine(LogDir, "launcherlog_old.txt");

    private static string ResolveDefaultDataDir()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(local) || !Path.IsPathFullyQualified(local))
            local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "Local");
        return Path.Combine(local, "LauncherVI");
    }

    /// <summary>
    /// 解析一次就记下来（含"配置了但目录没了"这条 warning）。
    /// <para>
    /// 写日志在这之后：<see cref="LauncherLog"/> 自己也要算 <c>DataDir</c> 下的路径，
    /// 先赋值再写日志，日志才不会反过来触发解析形成递归。
    /// </para>
    /// </summary>
    private static void EnsureResolved()
    {
        if (_dataDir is not null)
            return;
        var (dir, configured, origin, warning) = ResolveDataDir();
        _dataDir = dir;
        _configuredDataDir = configured;
        _origin = origin;
        DataDirWarning = warning.Length > 0 ? warning : null;
        if (DataDirWarning is { } note)
            LauncherLog.Write("paths", note);
    }

    private static (string Dir, string Configured, DataDirOrigin Origin, string Warning) ResolveDataDir()
    {
        // 环境变量是压过一切的开关（测试机、多个数据目录并行验证都靠它）。
        string? overridden = Environment.GetEnvironmentVariable("LAUNCHER_VI_DATA");
        if (!string.IsNullOrWhiteSpace(overridden) && Path.IsPathFullyQualified(overridden.Trim()))
        {
            string env = Path.GetFullPath(overridden.Trim());
            return (env, env, DataDirOrigin.Environment, string.Empty);
        }

        string saved = string.Empty;
        try
        {
            if (File.Exists(DataRootAnchorFile))
                saved = File.ReadAllText(DataRootAnchorFile).Trim();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // 指针坏了就回落到默认目录，不让启动失败。
            saved = string.Empty;
        }

        if (saved.Length > 0 && Path.IsPathFullyQualified(saved))
        {
            string anchor = Path.GetFullPath(saved);
            if (Directory.Exists(anchor))
                return (anchor, anchor, DataDirOrigin.AnchorFile, string.Empty);

            // 设过之后又被手动删了：回落默认目录 + 一条 warning，绝不因为"目录没了"起不来。
            return (DefaultDataDir, anchor, DataDirOrigin.Default,
                $"数据目录已配置为 {anchor}，但这个目录不存在（可能被手动删除了）；"
                + $"本次回落到默认目录 {DefaultDataDir}。把目录建回来、或在设置里重新选择位置即可恢复。");
        }

        return (DefaultDataDir, string.Empty, DataDirOrigin.Default, string.Empty);
    }

    /// <summary>
    /// 把当前数据目录整棵树复制到 <paramref name="target"/>，然后写指针（旧入口，保留给「目录」页）。
    /// 新代码请直接用 <see cref="SetDataDir"/> 并显式决定要不要复制。
    /// </summary>
    internal static int MigrateData(string target) => SetDataDir(target, copyExisting: true);

    /// <summary>
    /// 把数据目录指向 <paramref name="target"/>，只写锚点文件（<c>%LOCALAPPDATA%\LauncherVI\data-root.txt</c>），
    /// <b>默认不动历史数据</b>；<paramref name="copyExisting"/> 为真时先整棵树复制过去。
    /// <para>
    /// 旧目录一律保留：调用方负责告诉用户"旧目录仍在 X，确认没问题后可自行删除"。
    /// 缓存与设置仍按旧路径加载着，所以改完必须重启才全生效。
    /// </para>
    /// <para>
    /// 保护：必须是绝对路径、不能是盘符根、不能在安装目录里、不能与仓库/游戏目录互相嵌套、
    /// 不能在默认或当前数据目录里面，并且当场建目录 + 试写一个文件确认可写。
    /// </para>
    /// </summary>
    /// <param name="forbiddenRoots">额外禁止的目录（安装位置 deployRoot、游戏目录等）。</param>
    /// <returns>复制的文件数（不复制时是 0）。</returns>
    internal static int SetDataDir(string target, bool copyExisting, IEnumerable<string>? forbiddenRoots = null)
    {
        if (string.IsNullOrWhiteSpace(target))
            throw new ArgumentException("数据目录不能为空", nameof(target));

        string text = target.Trim();
        if (!Path.IsPathFullyQualified(text))
            throw new InvalidOperationException("请填绝对路径，例如 D:\\LauncherVI（不能是相对路径）。");

        string root = Path.GetFullPath(text);
        if (string.Equals(root, Path.GetPathRoot(root), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不能把数据目录设成盘符根目录（例如 D:\\），请选一个文件夹。");

        EnsureDataOutsideInstallation(root);

        string current = DataDir;
        if (string.Equals(root.TrimEnd(Path.DirectorySeparatorChar), current.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
            return 0;

        // 选中的就是默认目录：等于"恢复默认位置"，把指针撤掉而不是报错 —— 用户从别的盘搬回来
        // 走的正是这一条，不能因为"目标是默认目录"就把人挡在门外。
        if (string.Equals(root.TrimEnd(Path.DirectorySeparatorChar),
                DefaultDataDir.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
        {
            RestoreDefaultDataDir();
            return 0;
        }

        if (IsInside(DefaultDataDir, root))
            throw new InvalidOperationException("不能设在默认数据目录里面：默认目录只放指向自定义位置的指针文件。");
        if (IsInside(current, root))
            throw new InvalidOperationException("不能设在当前数据目录里面（换位置要选另一个目录）。");

        foreach (string raw in forbiddenRoots ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            string forbidden = Path.GetFullPath(raw.Trim());
            if (IsInside(forbidden, root))
                throw new InvalidOperationException($"不能设在 {forbidden} 里面（那是安装/仓库目录），请另选一个目录。");
            if (IsInside(root, forbidden))
                throw new InvalidOperationException(
                    $"不能把数据目录设在包含 {forbidden} 的上级目录里，请另选一个目录。");
        }

        EnsureWritable(root);

        int copied = 0;
        if (copyExisting)
            copied = CopyDataTree(current, root);

        Directory.CreateDirectory(DefaultDataDir);
        File.WriteAllText(DataRootAnchorFile, root);
        DataDir = root;
        _configuredDataDir = root;
        _origin = DataDirOrigin.AnchorFile;
        DataDirWarning = null;
        LauncherLog.Write("paths",
            $"数据目录改为 {root}（{(copied > 0 ? $"已复制 {copied} 个文件" : "未复制历史数据")}）；旧目录 {current} 保留未删。"
            + "缓存与设置仍按旧路径加载，重启启动器后才完全生效。");
        return copied;
    }

    /// <summary>
    /// 撤掉锚点文件，回到免管理员的默认目录 <c>%LOCALAPPDATA%\LauncherVI</c>。
    /// 返回是否删掉了指针（本来就在默认目录时是 false）。同样要重启才全生效。
    /// </summary>
    internal static bool RestoreDefaultDataDir()
    {
        bool removed = false;
        try
        {
            if (File.Exists(DataRootAnchorFile))
            {
                File.Delete(DataRootAnchorFile);
                removed = true;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("paths", $"删除数据目录指针失败：{error.Message}");
        }

        string previous = DataDir;
        DataDir = DefaultDataDir;
        _configuredDataDir = string.Empty;
        _origin = DataDirOrigin.Default;
        DataDirWarning = null;
        LauncherLog.Write("paths",
            $"数据目录恢复默认 {DefaultDataDir}（原来 {previous}）；重启启动器后才完全生效。");
        return removed;
    }

    /// <summary>建目录 + 真写一个文件再删掉：权限不足要在选目录那一刻就说清楚，而不是启动后才炸。</summary>
    private static void EnsureWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception error) when (IsProbeFailure(error))
        {
            throw new InvalidOperationException($"目标目录无法创建：{error.Message}", error);
        }

        string probe = Path.Combine(dir, $".launchervi-data-probe-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.WriteByte(0x56);
                stream.Flush(true);
            }
        }
        catch (Exception error) when (IsProbeFailure(error))
        {
            string hint = LauncherIntegrity.IsLow
                ? "当前启动器以低完整性运行，请从普通用户目录重新启动后再选择目标目录。"
                : "请确认当前用户拥有该目录的写入权限。";
            throw new InvalidOperationException($"目标目录不可写：{error.Message} {hint}", error);
        }
        finally
        {
            try
            {
                if (File.Exists(probe))
                    File.Delete(probe);
            }
            catch (Exception error) when (IsProbeFailure(error))
            {
                // 试写文件删不掉只是留一个 0 字节垃圾，不影响"能不能用"这个结论。
            }
        }
    }

    private static bool IsProbeFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
            or PathTooLongException or System.Security.SecurityException;

    /// <summary>整棵树复制；被占用的单个文件跳过并计数，不让整次迁移失败。</summary>
    private static int CopyDataTree(string source, string destination)
    {
        int copied = 0;
        if (!Directory.Exists(source))
            return copied;

        string[] sources;
        try
        {
            sources = Directory.GetFileSystemEntries(source, "*", SearchOption.AllDirectories);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            sources = [];
        }

        foreach (string entry in sources)
        {
            string target = Path.Combine(destination, Path.GetRelativePath(source, entry));
            try
            {
                if (Directory.Exists(entry))
                {
                    Directory.CreateDirectory(target);
                    continue;
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target) ?? destination);
                File.Copy(entry, target, overwrite: true);
                copied++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // 正在写的日志、被占用的缓存：跳过，用户重启后仍可用旧目录里的那份。
            }
        }
        return copied;
    }

    internal static void EnsureDataOutsideInstallation(string dataDirectory)
    {
        // Resolve existing parent junctions too. A migration target may not exist yet.
        static string ResolveDirectory(DirectoryInfo directory)
        {
            if (directory.Parent is null) return directory.FullName;
            var path = new DirectoryInfo(Path.Combine(ResolveDirectory(directory.Parent), directory.Name));
            return path.Exists && path.ResolveLinkTarget(true) is { } target ? target.FullName : path.FullName;
        }

        string installation = ResolveDirectory(new DirectoryInfo(AppContext.BaseDirectory));
        string target = ResolveDirectory(new DirectoryInfo(dataDirectory));

        // Debug builds are launched from a nested bin folder. Treat both that
        // folder and its containing project/install directory as installation
        // space, so selecting the launcher folder itself cannot become the data
        // root and later be replaced by an update.
        if (IsInside(target, installation) || IsInside(installation, target))
            throw new InvalidOperationException("数据目录不能位于启动器安装目录内或包含安装目录，请选择独立文件夹。\n"
                + $"当前安装目录：{installation}");

        string relative = Path.GetRelativePath(installation, target);
        if (!Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException("更新会替换安装目录。请在设置的目录页选择安装目录以外的数据目录，再重启启动器。");
    }

    internal static string EnsureDir(string dir)
    {
        Directory.CreateDirectory(dir);
        return dir;
    }

    /// <summary>"owner/name" -> folder-safe segment, never empty.</summary>
    internal static string RepoSegment(string? repo)
    {
        string text = UnsafeSegment.Replace((repo ?? "unknown").Trim(), "_");
        text = Whitespace.Replace(text, "_");
        if (text.Length > 96)
            text = text[..96];
        return string.IsNullOrWhiteSpace(text) ? "unknown" : text;
    }

    /// <summary>
    /// 单级目录名：在 <see cref="RepoSegment"/> 的基础上再挡掉 "." / ".." / 结尾点或空格，
    /// 用于来自远端目录响应的版本号、构建号和相对路径段。
    /// </summary>
    internal static string SafeSegment(string? value)
    {
        string text = RepoSegment(value).TrimEnd('.', ' ');
        return text.Length == 0 || text == "." || text == ".." ? "_" : text;
    }

    /// <summary>Lowercase file-name safe slug, used for icon cache and port ids.</summary>
    internal static string Slugify(string? value)
    {
        string text = SlugNoise.Replace((value ?? string.Empty).Trim().ToLowerInvariant(), "-");
        text = SlugTrim.Replace(text, "");
        if (text.Length > 64)
            text = text[..64];
        return string.IsNullOrWhiteSpace(text) ? "port" : text;
    }

    /// <summary>Absolute path inside <paramref name="root"/>; rejects traversal and rooted escapes.</summary>
    internal static bool TryResolveInside(string root, string candidate, out string resolved)
    {
        resolved = string.Empty;
        if (string.IsNullOrWhiteSpace(root) || string.IsNullOrWhiteSpace(candidate))
            return false;

        string fullRoot;
        string fullPath;
        try
        {
            fullRoot = Path.GetFullPath(root);
            fullPath = Path.GetFullPath(Path.Combine(fullRoot, candidate));
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (!IsInside(fullRoot, fullPath))
            return false;
        resolved = fullPath;
        return true;
    }

    /// <summary>Resolve an existing regular file contained by <paramref name="root"/>.</summary>
    internal static bool TryResolveFileInside(string root, string candidate, out string resolved)
    {
        resolved = string.Empty;
        if (!TryResolveInside(root, candidate, out string fullPath))
            return false;

        string parent = Path.GetDirectoryName(fullPath) ?? string.Empty;
        if (parent.Length == 0 || HasReparsePoint(root, parent))
            return false;

        try
        {
            if (!File.Exists(fullPath) || (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0)
                return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }

        resolved = fullPath;
        return true;
    }

    /// <summary>True when <paramref name="child"/> is <paramref name="parent"/> or below it.</summary>
    internal static bool IsInside(string parent, string child)
    {
        if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(child))
            return false;
        string a = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string b = Path.GetFullPath(child).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
            return true;
        return b.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Rejects reparse points (symlink / junction) on any segment below <paramref name="root"/>.</summary>
    internal static bool HasReparsePoint(string root, string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string current = Path.GetFullPath(root);
            if (!IsInside(current, full))
                return true;

            var rootInfo = new DirectoryInfo(current);
            if (rootInfo.Exists && rootInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return true;

            while (current.Length < full.Length)
            {
                int next = full.IndexOf(Path.DirectorySeparatorChar, current.Length + 1);
                if (next < 0)
                    next = full.Length;
                current = full[..next];
                var info = new DirectoryInfo(current);
                if (info.Exists && info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return true;
            }
            return false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true;
        }
    }

    /// <summary>Human readable size used by settings rows.</summary>
    internal static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
            return "0 B";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit += 1;
        }
        return string.Create(CultureInfo.InvariantCulture, $"{value:0.#} {units[unit]}");
    }

    /// <summary>Directory size with a hard entry cap so a runaway tree cannot hang the UI.</summary>
    internal static long DirSize(string dir, int maxEntries = 200_000)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return 0;

        long total = 0;
        int seen = 0;
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0 && seen < maxEntries)
        {
            string current = stack.Pop();
            try
            {
                var info = new DirectoryInfo(current);
                foreach (var file in info.EnumerateFiles())
                {
                    seen += 1;
                    if (seen >= maxEntries)
                        break;
                    try { total += file.Length; }
                    catch (IOException) { }
                }
                foreach (var child in info.EnumerateDirectories())
                {
                    if (child.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        continue;
                    stack.Push(child.FullName);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // A protected subfolder simply does not contribute to the total.
            }
        }
        return total;
    }

    /// <summary>Best-effort delete; reparse points are unlinked, never followed.</summary>
    internal static void DeleteTree(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
            return;
        try
        {
            var info = new DirectoryInfo(dir);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                Directory.Delete(dir);
                return;
            }
            Directory.Delete(dir, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Leaving a partially deleted folder is safer than throwing into a job.
        }
    }

    /// <summary>Replace a directory by renaming the old copy aside and rolling it back on failure.</summary>
    internal static void ReplaceDirectory(string stagedDirectory, string destination)
    {
        if (!Directory.Exists(stagedDirectory))
            throw new DirectoryNotFoundException($"替换暂存目录不存在：{stagedDirectory}");

        string backup = destination + $".rollback-{Guid.NewGuid():N}";
        bool hadDestination = Directory.Exists(destination);
        if (hadDestination)
            Directory.Move(destination, backup);

        try
        {
            Directory.Move(stagedDirectory, destination);
        }
        catch
        {
            if (hadDestination && Directory.Exists(backup) && !Directory.Exists(destination))
                Directory.Move(backup, destination);
            throw;
        }

        if (hadDestination)
            DeleteTree(backup);
    }

    internal static void CopyTree(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (string file in Directory.EnumerateFiles(source))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        foreach (string dir in Directory.EnumerateDirectories(source))
        {
            var info = new DirectoryInfo(dir);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                continue;
            CopyTree(dir, Path.Combine(destination, info.Name));
        }
    }

    /// <summary>Atomically replace a text file (write temp, then rename).</summary>
    internal static void WriteAllTextAtomic(string path, string content)
    {
        string directory = Path.GetDirectoryName(path) ?? DataDir;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(temporary, content, new UTF8Encoding(false));
        try
        {
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); }
            catch (IOException) { }
        }
    }

    /// <summary>
    /// Open a folder or URL with the shell; never throws into the UI.
    /// 远程内容（仓库契约里的 dashboard.url 之类）只允许 http/https：UseShellExecute 会把
    /// 任意 scheme 交给系统注册的处理器（file://、ms-*、search-ms: 都能被拿来做诱导执行）。
    /// </summary>
    internal static void OpenExternal(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
            return;
        if (!IsAllowedShellTarget(target))
        {
            LauncherLog.Write("paths", $"拒绝打开非 http(s) 目标：{target}");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            // No handler registered: the caller already showed the path.
        }
    }

    /// <summary>URL 只放 http/https；本地路径（绝对路径）仍允许——那是"打开文件夹"那一档。</summary>
    private static bool IsAllowedShellTarget(string target)
    {
        if (target.Length >= 2 && target[1] == ':')
            return true;   // 盘符路径，交给 shell 打开 / 浏览
        if (!target.Contains("://", StringComparison.Ordinal))
            return true;   // 相对/裸路径：沿用原行为（调用方都是本地文件）
        return Uri.TryCreate(target, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    internal static void RevealInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            string fullPath = Path.GetFullPath(path.Trim());
            if (File.Exists(fullPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{fullPath}\"",
                    UseShellExecute = true,
                });
            }
            else if (Directory.Exists(fullPath))
            {
                // Let the shell broker open directories. Starting explorer.exe
                // directly from a low-integrity launcher can create a second
                // low-integrity Explorer process, which then exits with
                // 0xC0000142 instead of opening the folder.
                Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
            }
            else
                return;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException
                                          or IOException or ArgumentException)
        {
            // The shell is best effort. The settings page keeps the path
            // visible so the user can still copy it if the shell is unavailable.
        }
    }
}
