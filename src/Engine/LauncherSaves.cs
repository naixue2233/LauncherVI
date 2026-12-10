using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

internal sealed class SaveSlot
{
    internal string Id { get; init; } = string.Empty;
    internal string Dir { get; init; } = string.Empty;
    internal string Version { get; init; } = string.Empty;
    internal string Title { get; init; } = string.Empty;
    internal long Size { get; init; }
    internal DateTime Modified { get; init; }
    internal string Provider { get; init; } = string.Empty;
    internal string User { get; init; } = string.Empty;
    internal List<string> Manifest { get; init; } = [];

    internal string ModifiedLabel => Modified == default
        ? string.Empty
        : Modified.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    internal string SizeLabel => LauncherPaths.FormatBytes(Size);

    private static readonly Regex SlotIndexPattern = new(@"^SARC(\d+)~", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex AutosavePrefixPattern = new(
        @"^\s*[\(\[（【]\s*(?:自动保存|自動保存|autosave|auto\s*save|オートセーブ)\s*[\)\]）】]\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal int? SlotNumber
    {
        get
        {
            var match = SlotIndexPattern.Match(Id);
            return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int num)
                ? num
                : null;
        }
    }

    internal bool IsAutosave => SlotNumber == 15 || AutosavePrefixPattern.IsMatch(Title);

    internal string CleanTitle
    {
        get
        {
            if (Title.Length == 0)
                return Id;
            string stripped = AutosavePrefixPattern.Replace(Title, string.Empty).Trim();
            return stripped.Length > 0 ? stripped : Title;
        }
    }
}

internal sealed class SaveRoot
{
    internal string Label { get; init; } = string.Empty;
    internal string Base { get; init; } = string.Empty;
    internal string Home { get; init; } = string.Empty;
    internal string TitleId { get; init; } = string.Empty;
    internal string SavesDir { get; init; } = string.Empty;
    internal int Slots { get; init; }
    internal DateTime Modified { get; init; }
    internal bool Missing { get; init; }
    internal bool Configured { get; init; }

    internal string ModifiedLabel => Modified == default
        ? "无记录"
        : Modified.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}

internal sealed class SaveOperationResult
{
    internal bool Ok { get; init; }
    internal string Error { get; init; } = string.Empty;
    internal string File { get; init; } = string.Empty;
    internal long Bytes { get; init; }
    internal int Imported { get; init; }
    internal int Replaced { get; init; }
    internal string SavesDir { get; init; } = string.Empty;
    internal List<SaveSlot> Slots { get; init; } = [];
    internal List<string> Removed { get; init; } = [];

    internal static SaveOperationResult Fail(string error) => new() { Ok = false, Error = error };
}

/// <summary>
/// Save-game management.
///
/// Every VIctory-family port keeps progress in the layout the engine writes:
///   &lt;home&gt;/data/&lt;titleId&gt;/saves/&lt;provider&gt;/&lt;user&gt;/&lt;slot&gt;~&lt;16hex&gt;/v&lt;N&gt;/{0,1,manifest}
/// <c>0</c> is the save blob, <c>1</c> the header (title at 0x24, UTF-16LE),
/// <c>manifest</c> is repeated [u32 LE length][UTF-8] strings.
/// This module only reads that layout and copies whole directories around; it
/// never parses or edits the save payload itself.
/// </summary>
internal static class LauncherSaves
{
    private static readonly Regex SlotPattern = new(@"^SARC.*~[0-9a-f]{16}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    /// <summary>玩家档案与首启设置（Player~* / SettingsProfileSettings~* / SARC*）均按此格式命名，导入/同步时需一并带上。</summary>
    private static readonly Regex ContainerPattern = new(@"^.+~[0-9a-f]{16}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex VersionPattern = new(@"^v(\d+)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ProviderPattern = new(@"^\d{6,}$", RegexOptions.Compiled);
    private static readonly Regex TitlePattern = new(@"^[0-9A-Fa-f]{6,16}$", RegexOptions.Compiled);

    private static readonly string[] KnownHomes = ["darner", "KLBF Lab", "victory", "ScarlettPort", "leonida", "ztrx", "larp", "jaxe", "foxhound"];

    private static readonly (Regex Pattern, string Home)[] PortHints =
    [
        (new Regex("(larp|delusion)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "larp"),
        (new Regex("(mandy|leonida)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "leonida"),
        (new Regex("jaxe", RegexOptions.IgnoreCase | RegexOptions.Compiled), "jaxe"),
        (new Regex("foxhound", RegexOptions.IgnoreCase | RegexOptions.Compiled), "victory"),
        (new Regex("darner", RegexOptions.IgnoreCase | RegexOptions.Compiled), "darner"),
        (new Regex("klbf", RegexOptions.IgnoreCase | RegexOptions.Compiled), "KLBF Lab"),
        (new Regex("scarlett", RegexOptions.IgnoreCase | RegexOptions.Compiled), "ScarlettPort"),
        (new Regex("ztrx", RegexOptions.IgnoreCase | RegexOptions.Compiled), "ztrx"),
        (new Regex("(victory|victoria|vice-?tay|yuk1|lnx|vi$|^vi)", RegexOptions.IgnoreCase | RegexOptions.Compiled), "victory"),
    ];

    /// <summary>
    /// 在线仓库契约里显式设置 <c>*_DATA_DIR={dataDir}</c> 的端口（larp 全系与 ProjectLeonida/mandy）
    /// 会把存档直接写在 <c>&lt;dataDir&gt;/&lt;titleId&gt;/saves</c>，中间不套 <c>data/</c>。
    /// </summary>
    internal static bool UsesDirectDataDir(string? repo) =>
        HomeHintFor(repo) is "larp" or "leonida";

    /// <summary>解析目录连接点 / 符号链接后的规范路径，避免如 victory → darner 的联接被当成两份重复存档。</summary>
    internal static string CanonicalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;
        try
        {
            string full = Path.GetFullPath(path);
            var current = new DirectoryInfo(full);
            var trailing = new Stack<string>();
            while (current is not null)
            {
                if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    var link = Directory.ResolveLinkTarget(current.FullName, returnFinalTarget: true);
                    if (link is not null)
                    {
                        string resolved = link.FullName;
                        while (trailing.Count > 0)
                            resolved = Path.Combine(resolved, trailing.Pop());
                        return Path.GetFullPath(resolved).TrimEnd('\\', '/');
                    }
                }
                trailing.Push(current.Name);
                current = current.Parent;
            }
            return full.TrimEnd('\\', '/');
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return path.TrimEnd('\\', '/');
        }
    }

    internal static string SavedGamesDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Saved Games");

    internal static string LocalAppDataDir =>
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    /// <summary>manifest = repeated [u32 little-endian length][UTF-8 bytes].</summary>
    internal static List<string> ReadManifest(string file)
    {
        var values = new List<string>();
        byte[] buffer;
        try
        {
            buffer = File.ReadAllBytes(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return values;
        }

        int at = 0;
        while (at + 4 <= buffer.Length && values.Count < 16)
        {
            uint length = BitConverter.ToUInt32(buffer, at);
            at += 4;
            if (length == 0 || length > 512 || at + length > buffer.Length)
                break;
            values.Add(Encoding.UTF8.GetString(buffer, at, (int)length));
            at += (int)length;
        }
        return values;
    }

    /// <summary>The slot title the game shows in its load menu.</summary>
    internal static string ReadTitle(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length <= 0x24)
                return string.Empty;
            stream.Seek(0x24, SeekOrigin.Begin);
            int want = (int)Math.Min(160, stream.Length - 0x24);
            byte[] buffer = new byte[want];
            int read = stream.Read(buffer, 0, want);
            string text = Encoding.Unicode.GetString(buffer, 0, read);
            int end = text.IndexOf('\0');
            return (end >= 0 ? text[..end] : text).Trim();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private static (string Name, int Number, string Dir)? HighestVersion(string slotDir)
    {
        (string Name, int Number, string Dir)? best = null;
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(slotDir))
            {
                var match = VersionPattern.Match(Path.GetFileName(dir));
                if (!match.Success || !int.TryParse(match.Groups[1].Value, out int number))
                    continue;
                if (best is null || number > best.Value.Number)
                    best = (Path.GetFileName(dir), number, dir);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
        return best;
    }

    private static SaveSlot? ReadSlot(string slotDir)
    {
        var version = HighestVersion(slotDir);
        if (version is null)
            return null;

        string blob = Path.Combine(version.Value.Dir, "0");
        var info = new FileInfo(blob);
        if (!info.Exists)
            return null;

        var manifest = ReadManifest(Path.Combine(version.Value.Dir, "manifest"));
        string title = ReadTitle(Path.Combine(version.Value.Dir, "1"));
        if (title.Length == 0)
            title = manifest.Count > 0 ? manifest[0] : Path.GetFileName(slotDir);

        return new SaveSlot
        {
            Id = Path.GetFileName(slotDir),
            Dir = slotDir,
            Version = version.Value.Name,
            Title = title,
            Size = info.Length,
            Modified = info.LastWriteTimeUtc,
            Manifest = manifest,
        };
    }

    /// <summary>Slots inside one saves directory, newest first.</summary>
    internal static List<SaveSlot> ListSlots(string savesDir)
    {
        var slots = new List<SaveSlot>();
        if (string.IsNullOrWhiteSpace(savesDir) || !Directory.Exists(savesDir))
            return slots;

        foreach (string providerDir in SafeDirectories(savesDir))
        {
            string provider = Path.GetFileName(providerDir);
            if (!ProviderPattern.IsMatch(provider))
                continue;
            foreach (string userDir in SafeDirectories(providerDir))
            {
                foreach (string slotDir in SafeDirectories(userDir))
                {
                    if (!SlotPattern.IsMatch(Path.GetFileName(slotDir)))
                        continue;
                    var slot = ReadSlot(slotDir);
                    if (slot is null)
                        continue;
                    slots.Add(new SaveSlot
                    {
                        Id = slot.Id,
                        Dir = slot.Dir,
                        Version = slot.Version,
                        Title = slot.Title,
                        Size = slot.Size,
                        Modified = slot.Modified,
                        Provider = provider,
                        User = Path.GetFileName(userDir),
                        Manifest = slot.Manifest,
                    });
                }
            }
        }
        return slots.OrderByDescending(slot => slot.Modified).ToList();
    }

    private static List<string> SafeDirectories(string path)
    {
        try
        {
            return Directory.EnumerateDirectories(path).ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static SaveRoot? DescribeRootIn(string containerDir, string baseDir, bool directLayout, bool configured)
    {
        foreach (string titleDir in SafeDirectories(containerDir))
        {
            if (!TitlePattern.IsMatch(Path.GetFileName(titleDir)))
                continue;
            string savesDir = Path.Combine(titleDir, "saves");
            if (!Directory.Exists(savesDir))
                continue;

            var slots = ListSlots(savesDir);
            DateTime modified = slots.Count == 0 ? default : slots.Max(slot => slot.Modified);
            string name = Path.GetFileName(baseDir);
            string parent = Path.GetFileName(Path.GetDirectoryName(baseDir) ?? string.Empty);
            string suffix = directLayout ? " (larp / mandy)" : string.Empty;

            return new SaveRoot
            {
                Label = (parent == "Saved Games" ? $"文档 / {name}" : $"本地 / {name}") + suffix,
                Base = baseDir,
                Home = directLayout ? "direct" : name,
                TitleId = Path.GetFileName(titleDir),
                SavesDir = savesDir,
                Slots = slots.Count,
                Modified = modified,
                Configured = configured,
            };
        }
        return null;
    }

    /// <summary>Traditional port layout: &lt;base&gt;/data/&lt;titleId&gt;/saves.</summary>
    internal static SaveRoot? DescribeDataRoot(string baseDir, bool configured = false) =>
        DescribeRootIn(Path.Combine(baseDir, "data"), baseDir, directLayout: false, configured);

    /// <summary>Direct LARP_DATA_DIR layout: &lt;base&gt;/&lt;titleId&gt;/saves.</summary>
    internal static SaveRoot? DescribeDirectRoot(string baseDir, bool configured = false) =>
        DescribeRootIn(baseDir, baseDir, directLayout: true, configured);

    /// <summary>A save root is &lt;base&gt;/data/&lt;titleId&gt;/saves, or &lt;base&gt;/&lt;titleId&gt;/saves for larp.</summary>
    internal static SaveRoot? DescribeRoot(string baseDir, bool configured = false) =>
        DescribeDataRoot(baseDir, configured) ?? DescribeDirectRoot(baseDir, configured);

    /// <summary>Every save root this machine has, newest activity first (junctions deduplicated).</summary>
    internal static List<SaveRoot> DiscoverRoots(LauncherSettings? settings = null)
    {
        var found = new List<SaveRoot>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var bases = new List<string> { LauncherPaths.DataDir };
        if (!string.IsNullOrWhiteSpace(settings?.GameDir))
            bases.Add(settings.GameDir);
        foreach (string home in KnownHomes)
        {
            bases.Add(Path.Combine(SavedGamesDir, home));
            bases.Add(Path.Combine(LocalAppDataDir, home));
        }
        foreach (string baseDir in bases)
        {
            if (!Directory.Exists(baseDir))
                continue;
            string canonicalBase = CanonicalPath(baseDir);
            string resolvedBase = canonicalBase.Length > 0 ? canonicalBase : baseDir;
            foreach (var root in new[] { DescribeDataRoot(resolvedBase), DescribeDirectRoot(resolvedBase) })
            {
                if (root is null || !seen.Add(CanonicalPath(root.SavesDir)))
                    continue;
                found.Add(root);
            }
        }

        // Forks that rename their home folder still use the same layout.
        foreach (string parent in new[] { SavedGamesDir, LocalAppDataDir })
        {
            foreach (string dir in SafeDirectories(parent))
            {
                string canonicalBase = CanonicalPath(dir);
                if (!Directory.Exists(Path.Combine(canonicalBase, "data")))
                    continue;
                var root = DescribeRoot(canonicalBase);
                if (root is null || !seen.Add(CanonicalPath(root.SavesDir)))
                    continue;
                found.Add(root);
            }
        }

        return found.OrderByDescending(root => root.Modified).ToList();
    }

    /// <summary>The saves directory in effect: configured, else LauncherVI active home, else freshest root.</summary>
    internal static string ResolveSavesDir(LauncherSettings? settings)
    {
        string configured = settings?.Saves.Dir ?? string.Empty;
        if (configured.Length > 0)
            return configured;
        // 启动器通过 *_HOME={dataDir} 让端口读写 LauncherPaths.DataDir 下的存档，
        // 即使这里暂时是空的也必须优先作为默认导入/激活目标。
        if (DescribeRoot(LauncherPaths.DataDir) is { } launcherRoot)
            return launcherRoot.SavesDir;
        var roots = DiscoverRoots(settings);
        return roots.Count > 0 ? roots[0].SavesDir : string.Empty;
    }

    internal static string HomeHintFor(string? repo)
    {
        string name = repo ?? string.Empty;
        if (name.Length == 0)
            return string.Empty;
        foreach (var (pattern, home) in PortHints)
        {
            if (pattern.IsMatch(name))
                return home;
        }
        return string.Empty;
    }

    /// <summary>The saves directory a given repo should use.</summary>
    internal static string ResolveSavesDirFor(LauncherSettings? settings, string? repo)
    {
        string configured = settings?.Saves.Dir ?? string.Empty;
        if (configured.Length > 0)
            return configured;

        if (UsesDirectDataDir(repo))
        {
            if (DescribeDirectRoot(LauncherPaths.DataDir) is { } directRoot)
                return directRoot.SavesDir;
            string titleId = DiscoverRoots(settings).Select(r => r.TitleId).FirstOrDefault(id => id.Length > 0) ?? "7952987A";
            return Path.Combine(LauncherPaths.DataDir, titleId, "saves");
        }

        if (DescribeDataRoot(LauncherPaths.DataDir) is { } launcherRoot)
            return launcherRoot.SavesDir;

        string home = HomeHintFor(repo);
        if (home.Length > 0)
        {
            foreach (var root in DiscoverRoots(settings))
            {
                if (string.Equals(root.Home, home, StringComparison.OrdinalIgnoreCase))
                    return root.SavesDir;
            }
        }
        return ResolveSavesDir(settings);
    }

    /// <summary>根据启动计划的 *_DATA_DIR / *_HOME 环境变量解析游戏进程实际读取的 saves 目录。</summary>
    internal static string ResolveRuntimeSavesDir(IReadOnlyDictionary<string, string> env, string defaultDataDir)
    {
        // 所有声明 *_DATA_DIR 的端口（larp / larp-amd / DelusionFix / CNF-Larp / mandy / ReVIctory / foxhound / jaxe）
        // 均直接在 <*_DATA_DIR>/<titleId>/saves 下读写存档（不再额外套一层 data/）。
        foreach ((string key, string value) in env)
        {
            if (!string.IsNullOrWhiteSpace(value)
                && key.EndsWith("_DATA_DIR", StringComparison.OrdinalIgnoreCase))
            {
                if (DescribeDirectRoot(value) is { } directRoot)
                    return directRoot.SavesDir;
                string directTitleId = DiscoverRoots().Select(r => r.TitleId).FirstOrDefault(id => id.Length > 0) ?? "7952987A";
                return Path.Combine(value, directTitleId, "saves");
            }
        }

        string homeDir = defaultDataDir;
        foreach ((string key, string value) in env)
        {
            if (!string.IsNullOrWhiteSpace(value)
                && key.EndsWith("_HOME", StringComparison.OrdinalIgnoreCase)
                && !key.Equals("XDG_CACHE_HOME", StringComparison.OrdinalIgnoreCase))
            {
                homeDir = value;
                break;
            }
        }

        if (DescribeDataRoot(homeDir) is { } root)
            return root.SavesDir;

        string titleId = DiscoverRoots().Select(r => r.TitleId).FirstOrDefault(id => id.Length > 0) ?? "7952987A";
        return Path.Combine(homeDir, "data", titleId, "saves");
    }

    internal static string DataRootOf(string savesDir) => Path.GetDirectoryName(savesDir) ?? string.Empty;

    internal static string BackupDirOf(LauncherSettings? settings)
    {
        string configured = settings?.Saves.BackupDir ?? string.Empty;
        return configured.Length > 0 ? configured : LauncherPaths.SaveBackupDir;
    }

    private static string Stamp(DateTime when) =>
        when.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

    /// <summary>毫秒 + 短随机后缀：同一秒内两次备份不会再撞到同一个文件名。</summary>
    private static string UniqueStamp(DateTime when) =>
        when.ToString("yyyyMMdd-HHmmssfff", CultureInfo.InvariantCulture)
        + "-" + Guid.NewGuid().ToString("N")[..4];

    /// <summary>Zip a whole directory (used for backups and exports).</summary>
    internal static SaveOperationResult ZipDirectory(string sourceDir, string file)
    {
        try
        {
            LauncherPaths.EnsureDir(Path.GetDirectoryName(file) ?? LauncherPaths.SaveBackupDir);
            if (File.Exists(file))
                File.Delete(file);
            ZipFile.CreateFromDirectory(sourceDir, file, CompressionLevel.Optimal, includeBaseDirectory: false);
            return new SaveOperationResult { Ok = true, File = file, Bytes = new FileInfo(file).Length };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return SaveOperationResult.Fail($"压缩失败：{error.Message}");
        }
    }

    /// <summary>Back up the current saves. Never fails for a missing folder.</summary>
    internal static SaveOperationResult Backup(LauncherSettings settings, string? savesDir = null, string label = "")
    {
        string source = savesDir ?? ResolveSavesDir(settings);
        if (source.Length == 0 || !Directory.Exists(source))
            return SaveOperationResult.Fail("没有找到存档目录，请先选择游戏存档位置");

        string dir = BackupDirOf(settings);
        string name = $"saves-{UniqueStamp(DateTime.Now)}{(label.Length > 0 ? $"-{label}" : string.Empty)}.zip";
        var result = ZipDirectory(source, Path.Combine(dir, name));
        if (!result.Ok)
            return result;

        var removed = PruneBackups(dir, settings.Saves.KeepBackups);
        return new SaveOperationResult
        {
            Ok = true,
            File = result.File,
            Bytes = result.Bytes,
            SavesDir = source,
            Removed = removed,
        };
    }

    internal static List<string> PruneBackups(string dir, int keep)
    {
        int limit = Math.Max(1, keep);
        var removed = new List<string>();
        List<FileInfo> files;
        try
        {
            if (!Directory.Exists(dir))
                return removed;
            files = new DirectoryInfo(dir).GetFiles("*.zip")
                .OrderByDescending(file => file.LastWriteTimeUtc).ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return removed;
        }

        foreach (var file in files.Skip(limit))
        {
            try
            {
                file.Delete();
                removed.Add(file.Name);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        return removed;
    }

    internal static List<(string File, string Name, long Bytes, DateTime At)> ListBackups(string dir)
    {
        try
        {
            if (!Directory.Exists(dir))
                return [];
            return new DirectoryInfo(dir).GetFiles("*.zip")
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .Select(file => (file.FullName, file.Name, file.Length, file.LastWriteTimeUtc))
                .ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Find the saves directory inside an extracted archive. Accepted shapes:
    /// saves/…, &lt;titleId&gt;/saves/…, data/&lt;titleId&gt;/saves/…, &lt;provider&gt;/…
    /// </summary>
    internal static string LocateSavesIn(string extractedDir)
    {
        string direct = Path.Combine(extractedDir, "saves");
        if (Directory.Exists(direct))
            return direct;

        string data = Path.Combine(extractedDir, "data");
        if (Directory.Exists(data))
        {
            foreach (string title in SafeDirectories(data))
            {
                string candidate = Path.Combine(title, "saves");
                if (Directory.Exists(candidate))
                    return candidate;
            }
        }

        foreach (string entry in SafeDirectories(extractedDir))
        {
            string nested = Path.Combine(entry, "saves");
            if (Directory.Exists(nested))
                return nested;
        }

        if (SafeDirectories(extractedDir).Any(dir => ProviderPattern.IsMatch(Path.GetFileName(dir))))
            return extractedDir;

        foreach (string entry in SafeDirectories(extractedDir))
        {
            if (SafeDirectories(entry).Any(dir => ProviderPattern.IsMatch(Path.GetFileName(dir))))
                return entry;
        }
        return string.Empty;
    }

    /// <summary>Import a save archive into the saves directory, backing up first.</summary>
    internal static async Task<SaveOperationResult> ImportArchiveAsync(LauncherSettings settings, string archive,
        string? savesDir, Action<string>? onProgress, CancellationToken cancellation)
    {
        if (!File.Exists(archive))
            return SaveOperationResult.Fail("存档包不存在");

        string target = savesDir ?? ResolveSavesDir(settings);
        if (target.Length == 0)
            return SaveOperationResult.Fail("还没有存档目录：请先选择游戏存档位置，或先启动一次游戏让端口生成存档");

        string work = Path.Combine(Path.GetTempPath(), "vi-launcher-saves", $"{Environment.ProcessId}-{DateTime.UtcNow.Ticks}");
        LauncherPaths.EnsureDir(work);
        try
        {
            onProgress?.Invoke("正在解压存档包…");
            try
            {
                await LauncherArchive.ExtractAsync(archive, work, null, cancellation).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException
                                              or NotSupportedException or OperationCanceledException)
            {
                return SaveOperationResult.Fail($"解压失败：{error.Message}");
            }

            string source = LocateSavesIn(work);
            if (source.Length == 0)
                return SaveOperationResult.Fail("这个压缩包里没有找到存档结构（saves/<provider>/…）");

            var slots = ListSlots(source);
            if (slots.Count == 0)
                return SaveOperationResult.Fail("压缩包里没有可识别的存档槽（SARC… 目录）");

            if (settings.Saves.AutoBackup && Directory.Exists(target) && ListSlots(target).Count > 0)
            {
                onProgress?.Invoke("正在备份当前存档…");
                var backup = Backup(settings, target, "before-import");
                if (!backup.Ok)
                    return backup;
            }

            onProgress?.Invoke($"正在导入 {slots.Count} 个存档…");
            int replaced = 0;
            foreach (string providerDir in SafeDirectories(source))
            {
                string provider = Path.GetFileName(providerDir);
                if (!ProviderPattern.IsMatch(provider))
                    continue;
                foreach (string userDir in SafeDirectories(providerDir))
                {
                    string destinationUser = Path.Combine(target, provider, Path.GetFileName(userDir));
                    foreach (string entryDir in SafeDirectories(userDir))
                    {
                        string entryName = Path.GetFileName(entryDir);
                        if (!ContainerPattern.IsMatch(entryName) || HighestVersion(entryDir) is null)
                            continue;
                        string destination = Path.Combine(destinationUser, entryName);
                        if (Directory.Exists(destination))
                        {
                            if (SlotPattern.IsMatch(entryName))
                                replaced += 1;
                        }
                        try
                        {
                            ReplaceSaveContainer(entryDir, destination);
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                          or NotSupportedException or ArgumentException)
                        {
                            // 复制失败时旧目录原样保留，导入整体中止并报出具体槽位。
                            return SaveOperationResult.Fail(
                                $"复制存档 {entryName} 失败，未做替换（原存档保持不动）：{error.Message}");
                        }
                    }
                }
            }

            return new SaveOperationResult
            {
                Ok = true,
                Imported = slots.Count,
                Replaced = replaced,
                SavesDir = target,
                Slots = ListSlots(target).Where(slot => slots.Any(imported =>
                    imported.Id == slot.Id && imported.Provider == slot.Provider && imported.User == slot.User)).ToList(),
            };
        }
        finally
        {
            LauncherPaths.DeleteTree(work);
        }
    }

    /// <summary>Export one slot set (or the whole saves folder) as a zip.</summary>
    internal static SaveOperationResult Export(LauncherSettings settings, string? savesDir, string destination,
        IReadOnlyCollection<string>? slotIds = null)
    {
        string target = savesDir ?? ResolveSavesDir(settings);
        if (target.Length == 0 || !Directory.Exists(target))
            return SaveOperationResult.Fail("没有找到存档目录");

        string file = destination.Length > 0
            ? destination
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads",
                $"VI-saves-{Stamp(DateTime.Now)}.zip");

        if (slotIds is null || slotIds.Count == 0)
        {
            int totalSlots = ListSlots(target).Count;
            var allResult = ZipDirectory(target, file);
            if (!allResult.Ok)
                return allResult;
            return new SaveOperationResult
            {
                Ok = true,
                File = allResult.File,
                Bytes = allResult.Bytes,
                Imported = totalSlots,
                SavesDir = target,
            };
        }

        string stage = Path.Combine(Path.GetTempPath(), "vi-launcher-saves", $"export-{Environment.ProcessId}-{DateTime.UtcNow.Ticks}");
        LauncherPaths.EnsureDir(stage);
        try
        {
            var wanted = new HashSet<string>(slotIds, StringComparer.OrdinalIgnoreCase);
            int exportedCount = 0;
            foreach (string providerDir in SafeDirectories(target))
            {
                string provider = Path.GetFileName(providerDir);
                if (!ProviderPattern.IsMatch(provider))
                    continue;
                foreach (string userDir in SafeDirectories(providerDir))
                {
                    string userName = Path.GetFileName(userDir);
                    bool matchedInUser = false;
                    foreach (string slotDir in SafeDirectories(userDir))
                    {
                        string name = Path.GetFileName(slotDir);
                        if (!SlotPattern.IsMatch(name) || !wanted.Contains(name))
                            continue;
                        try
                        {
                            CopyTree(slotDir, Path.Combine(stage, provider, userName, name));
                        }
                        catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                          or NotSupportedException or ArgumentException)
                        {
                            return SaveOperationResult.Fail($"导出存档 {name} 失败：{error.Message}");
                        }
                        exportedCount++;
                        matchedInUser = true;
                    }
                    if (matchedInUser)
                    {
                        foreach (string siblingDir in SafeDirectories(userDir))
                        {
                            string siblingName = Path.GetFileName(siblingDir);
                            if (SlotPattern.IsMatch(siblingName) || !ContainerPattern.IsMatch(siblingName))
                                continue;
                            try
                            {
                                CopyTree(siblingDir, Path.Combine(stage, provider, userName, siblingName));
                            }
                            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                              or NotSupportedException or ArgumentException)
                            {
                                return SaveOperationResult.Fail($"导出容器 {siblingName} 失败：{error.Message}");
                            }
                        }
                    }
                }
            }
            if (exportedCount == 0)
                return SaveOperationResult.Fail("没有找到选中的存档槽");
            var slotResult = ZipDirectory(stage, file);
            if (!slotResult.Ok)
                return slotResult;
            return new SaveOperationResult
            {
                Ok = true,
                File = slotResult.File,
                Bytes = slotResult.Bytes,
                Imported = exportedCount,
                SavesDir = target,
            };
        }
        finally
        {
            LauncherPaths.DeleteTree(stage);
        }
    }

    internal static SaveOperationResult? ApplyPendingSlot(LauncherSettings settings, string repo,
        string targetSavesDir, Func<bool> persist)
    {
        var saves = settings.Saves;
        bool hasRepoSlot = saves.ActiveSlots.TryGetValue(repo, out string? repoSlot) && !string.IsNullOrEmpty(repoSlot);
        string key = hasRepoSlot ? repo : string.Empty;
        string slot = hasRepoSlot ? repoSlot! : saves.ActiveSlot;
        if (!saves.PendingSlotSources.TryGetValue(key, out string? source))
            return null;
        if (string.IsNullOrWhiteSpace(source) || !SlotPattern.IsMatch(slot))
            return SaveOperationResult.Fail("待同步的存档路径或槽位无效，请重新选择存档。");

        if (!string.Equals(CanonicalPath(source), CanonicalPath(targetSavesDir), StringComparison.OrdinalIgnoreCase)
            && ListSlots(targetSavesDir).Any(candidate => string.Equals(candidate.Id, slot, StringComparison.OrdinalIgnoreCase)))
        {
            var backup = Backup(settings, targetSavesDir, "before-activate");
            if (!backup.Ok)
                return backup;
        }
        var result = EnsureSlotInSavesDir(source, targetSavesDir, slot);
        if (!result.Ok)
            return result;
        saves.PendingSlotSources.Remove(key);
        if (persist())
            return result;
        saves.PendingSlotSources[key] = source;
        return SaveOperationResult.Fail("未能保存存档同步状态，请检查启动器数据目录后重试。");
    }

    /// <summary>
    /// Make a slot the one the game offers first.
    /// The load menu sorts by the timestamp the ports write from the file mtime,
    /// so touching the newest version's files is what their own button does.
    /// </summary>
    internal static SaveOperationResult TouchSlot(string savesDir, string slotId)
    {
        if (savesDir.Length == 0 || slotId.Length == 0)
            return SaveOperationResult.Fail("没有指定存档");

        foreach (string providerDir in SafeDirectories(savesDir))
        {
            if (!ProviderPattern.IsMatch(Path.GetFileName(providerDir)))
                continue;
            foreach (string userDir in SafeDirectories(providerDir))
            {
                string slotDir = Path.Combine(userDir, slotId);
                if (!Directory.Exists(slotDir))
                    continue;
                var version = HighestVersion(slotDir);
                if (version is null)
                    return SaveOperationResult.Fail("该存档没有可用的版本目录");

                var now = DateTime.Now;
                foreach (string file in Directory.EnumerateFiles(version.Value.Dir))
                {
                    try { File.SetLastWriteTime(file, now); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
                return new SaveOperationResult { Ok = true, SavesDir = savesDir };
            }
        }
        return SaveOperationResult.Fail("没有找到这个存档槽");
    }

    internal static SaveOperationResult DeleteSlot(string savesDir, string slotId)
    {
        if (savesDir.Length == 0 || slotId.Length == 0)
            return SaveOperationResult.Fail("没有指定存档");

        foreach (string providerDir in SafeDirectories(savesDir))
        {
            if (!ProviderPattern.IsMatch(Path.GetFileName(providerDir)))
                continue;
            foreach (string userDir in SafeDirectories(providerDir))
            {
                string slotDir = Path.Combine(userDir, slotId);
                if (!Directory.Exists(slotDir))
                    continue;
                LauncherPaths.DeleteTree(slotDir);
                return new SaveOperationResult { Ok = true, SavesDir = savesDir };
            }
        }
        return SaveOperationResult.Fail("没有找到这个存档槽");
    }

    /// <summary>
    /// 把选中的存档槽（以及同用户下缺失的 Player / SettingsProfileSettings 语言配置目录）
    /// 同步到游戏实际运行使用的 <paramref name="targetSavesDir"/> 并刷新时间戳，保证进游戏直接识别并优先载入。
    /// </summary>
    internal static SaveOperationResult EnsureSlotInSavesDir(string sourceSavesDir, string targetSavesDir, string slotId)
    {
        if (string.IsNullOrWhiteSpace(targetSavesDir) || !SlotPattern.IsMatch(slotId) || Path.GetFileName(slotId) != slotId)
            return SaveOperationResult.Fail("没有指定存档");

        string canonicalSource = CanonicalPath(sourceSavesDir);
        string canonicalTarget = CanonicalPath(targetSavesDir);
        if (canonicalSource.Length > 0 && !string.Equals(canonicalSource, canonicalTarget, StringComparison.OrdinalIgnoreCase))
        {
            foreach (string providerDir in SafeDirectories(canonicalSource))
            {
                string provider = Path.GetFileName(providerDir);
                if (!ProviderPattern.IsMatch(provider))
                    continue;
                foreach (string userDir in SafeDirectories(providerDir))
                {
                    string sourceSlot = Path.Combine(userDir, slotId);
                    if (HighestVersion(sourceSlot) is null)
                        continue;

                    string targetUser = Path.Combine(canonicalTarget, provider, Path.GetFileName(userDir));
                    string targetSlot = Path.Combine(targetUser, slotId);
                    try
                    {
                        ReplaceSaveContainer(sourceSlot, targetSlot);
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                      or NotSupportedException or ArgumentException)
                    {
                        // 复制没成功就绝不能替换：宁可这一槽没同步，也不能让旧档消失。
                        return SaveOperationResult.Fail($"复制存档槽 {slotId} 失败，未做替换：{error.Message}");
                    }

                    // 同步缺失的玩家与首启设置容器，避免游戏回到选择语言/初始设定界面。
                    foreach (string siblingDir in SafeDirectories(userDir))
                    {
                        string name = Path.GetFileName(siblingDir);
                        if (SlotPattern.IsMatch(name) || !ContainerPattern.IsMatch(name) || HighestVersion(siblingDir) is null)
                            continue;
                        string targetSibling = Path.Combine(targetUser, name);
                        if (!Directory.Exists(targetSibling))
                        {
                            try
                            {
                                ReplaceSaveContainer(siblingDir, targetSibling);
                            }
                            catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                              or NotSupportedException or ArgumentException)
                            {
                                LauncherLog.Write("saves", $"同步容器 {name} 失败（已跳过）：{error.Message}");
                            }
                        }
                    }
                    return TouchSlot(canonicalTarget, slotId);
                }
            }
            return SaveOperationResult.Fail("在选中的来源目录找不到该存档槽。");
        }

        return TouchSlot(targetSavesDir, slotId);
    }

    /// <summary>
    /// 把 <paramref name="source"/> 整个复制成 <paramref name="destination"/>。
    /// 复制失败时抛出（不吞异常），并清掉半份副本 —— 旧存档在这之后才可能被替换。
    /// </summary>
    private static void ReplaceSaveContainer(string source, string destination)
    {
        string staged = destination + ".incoming-" + Guid.NewGuid().ToString("N");
        try
        {
            LauncherPaths.CopyTree(source, staged);
        }
        catch
        {
            LauncherPaths.DeleteTree(staged);
            throw;
        }

        try
        {
            LauncherPaths.ReplaceDirectory(staged, destination);
        }
        finally
        {
            LauncherPaths.DeleteTree(staged);
        }
    }

    /// <summary>Restore a backup zip over the current saves, backing the current ones up first.</summary>
    internal static async Task<SaveOperationResult> RestoreBackupAsync(LauncherSettings settings, string archive,
        string? savesDir, Action<string>? onProgress, CancellationToken cancellation)
    {
        if (!File.Exists(archive))
            return SaveOperationResult.Fail("备份文件不存在");

        string target = savesDir ?? ResolveSavesDir(settings);
        if (target.Length == 0)
            return SaveOperationResult.Fail("还没有存档目录");

        onProgress?.Invoke("正在备份当前存档…");
        if (Directory.Exists(target) && ListSlots(target).Count > 0)
        {
            // 这行自动备份是"覆盖当前存档"唯一的护栏：备份没成就不能往下走。
            var safety = Backup(settings, target, "before-restore");
            if (!safety.Ok)
                return SaveOperationResult.Fail($"恢复前自动备份失败，已中止（当前存档未改动）：{safety.Error}");
        }

        string workRoot = Path.Combine(Path.GetDirectoryName(target) ?? LauncherPaths.DataDir, ".vi-launcher-saves");
        string work = Path.Combine(workRoot, $"restore-{Environment.ProcessId}-{DateTime.UtcNow.Ticks}");
        LauncherPaths.EnsureDir(work);
        try
        {
            onProgress?.Invoke("正在解压备份…");
            try
            {
                await LauncherArchive.ExtractAsync(archive, work, null, cancellation).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or InvalidOperationException
                                              or NotSupportedException or OperationCanceledException)
            {
                return SaveOperationResult.Fail($"解压失败：{error.Message}");
            }

            string source = LocateSavesIn(work);
            if (source.Length == 0)
                return SaveOperationResult.Fail("备份里没有找到存档结构");

            var slots = ListSlots(source);
            if (slots.Count == 0)
                return SaveOperationResult.Fail("备份里没有可识别的存档槽");

            try
            {
                LauncherPaths.ReplaceDirectory(source, target);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return SaveOperationResult.Fail($"恢复存档失败：{error.Message}");
            }
            return new SaveOperationResult
            {
                Ok = true,
                Imported = slots.Count,
                SavesDir = target,
                Slots = ListSlots(target),
            };
        }
        finally
        {
            LauncherPaths.DeleteTree(work);
        }
    }

    /// <summary>复制整棵目录；失败直接抛给调用方（导出/导入都要能报出"哪一槽没拷成"）。</summary>
    private static void CopyTree(string source, string destination) =>
        LauncherPaths.CopyTree(source, destination);
}
