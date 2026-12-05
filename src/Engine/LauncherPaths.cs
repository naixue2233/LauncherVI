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

    /// <summary>
    /// 数据根目录：启动器自己管理的一切文件都在这里。可在「目录」页改到别的盘，
    /// 改完把指针写进固定位置的 data-root.txt，下次启动按指针解析。
    /// </summary>
    private static string? _dataDir;
    internal static string DataDir
    {
        get => _dataDir ??= ResolveDataDir();
        private set => _dataDir = value;
    }

    /// <summary>免管理员的默认数据目录（%LOCALAPPDATA%\LauncherVI）。</summary>
    internal static string DefaultDataDir { get; } = ResolveDefaultDataDir();

    /// <summary>指向自定义数据目录的固定指针文件；它永远留在默认目录里。</summary>
    internal static string DataRootAnchorFile => Path.Combine(DefaultDataDir, "data-root.txt");

    internal static string LogDir => Path.Combine(DataDir, "logs");
    internal static string CacheDir => Path.Combine(DataDir, "cache");
    internal static string IconCacheDir => Path.Combine(CacheDir, "icons");
    internal static string DownloadDir => Path.Combine(DataDir, "downloads");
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

    private static string ResolveDataDir()
    {
        string? overridden = Environment.GetEnvironmentVariable("LAUNCHER_VI_DATA");
        if (!string.IsNullOrWhiteSpace(overridden) && Path.IsPathFullyQualified(overridden.Trim()))
            return Path.GetFullPath(overridden.Trim());

        try
        {
            if (File.Exists(DataRootAnchorFile))
            {
                string saved = File.ReadAllText(DataRootAnchorFile).Trim();
                if (saved.Length > 0 && Path.IsPathFullyQualified(saved))
                    return Path.GetFullPath(saved);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // 指针坏了就回落到默认目录，不让启动失败。
        }
        return DefaultDataDir;
    }

    /// <summary>
    /// 把当前数据目录整棵树复制到 <paramref name="target"/>，然后写指针。
    /// 被占用的单个文件跳过并计数，不让整次迁移失败；旧目录保留作备份。
    /// 返回复制的文件数。多数缓存已按旧路径加载，界面上要提示重启才生效。
    /// </summary>
    internal static int MigrateData(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
            throw new ArgumentException("数据目录不能为空", nameof(target));
        string root = Path.GetFullPath(target.Trim());
        EnsureDataOutsideInstallation(root);
        string current = DataDir;
        if (string.Equals(root.TrimEnd(Path.DirectorySeparatorChar), current.TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
            return 0;
        if (root.StartsWith(current + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不能迁移到当前数据目录的子目录");
        if (root.StartsWith(DefaultDataDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) &&
            current != DefaultDataDir)
            throw new InvalidOperationException("不能迁移到默认数据目录的子目录");

        Directory.CreateDirectory(root);
        int copied = 0;
        if (Directory.Exists(current))
        {
            string[] sources;
            try
            {
                sources = Directory.GetFileSystemEntries(current, "*", SearchOption.AllDirectories);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                sources = [];
            }
            foreach (string source in sources)
            {
                string destination = Path.Combine(root, Path.GetRelativePath(current, source));
                try
                {
                    if (Directory.Exists(source))
                    {
                        Directory.CreateDirectory(destination);
                        continue;
                    }
                    Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? root);
                    File.Copy(source, destination, overwrite: true);
                    copied++;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    // 正在写的日志、被占用的缓存：跳过，用户重启后仍可用旧目录里的那份。
                }
            }
        }

        Directory.CreateDirectory(DefaultDataDir);
        File.WriteAllText(DataRootAnchorFile, root);
        DataDir = root;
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

        string relative = Path.GetRelativePath(ResolveDirectory(new DirectoryInfo(AppContext.BaseDirectory)),
            ResolveDirectory(new DirectoryInfo(dataDirectory)));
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

    /// <summary>Open a folder or URL with the shell; never throws into the UI.</summary>
    internal static void OpenExternal(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
            return;
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            // No handler registered: the caller already showed the path.
        }
    }

    internal static void RevealInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            if (File.Exists(path))
                Process.Start("explorer.exe", $"/select,\"{path}\"");
            else if (Directory.Exists(path))
                Process.Start("explorer.exe", $"\"{path}\"");
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
        }
    }
}
