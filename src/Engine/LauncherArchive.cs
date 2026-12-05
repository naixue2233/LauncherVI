using System.IO;
using System.IO.Compression;
using System.Diagnostics;
using System.Text;

namespace LauncherVI.Engine;

/// <summary>
/// Archive extraction for release assets and save archives.
/// Zip is handled in managed code with explicit limits (entry count, expanded
/// size, path traversal, reparse points); other mainstream archive formats
/// (.7z, .rar, .tar.*, .cab, .iso, etc.) use the bundled Windows <c>tar.exe</c>
/// (libarchive) with optional fallback to locally installed 7-Zip / WinRAR tools.
/// </summary>
internal static class LauncherArchive
{
    internal const int MaxEntries = 60_000;
    internal const long MaxExpandedBytes = 24L * 1024 * 1024 * 1024;

    internal static string KindOf(string? name)
    {
        string lower = (name ?? string.Empty).Trim().ToLowerInvariant();
        if (lower.EndsWith(".tar.gz", StringComparison.Ordinal) || lower.EndsWith(".tgz", StringComparison.Ordinal)) return "tar.gz";
        if (lower.EndsWith(".tar.bz2", StringComparison.Ordinal) || lower.EndsWith(".tbz2", StringComparison.Ordinal)
            || lower.EndsWith(".tbz", StringComparison.Ordinal)) return "tar.bz2";
        if (lower.EndsWith(".tar.xz", StringComparison.Ordinal) || lower.EndsWith(".txz", StringComparison.Ordinal)) return "tar.xz";
        if (lower.EndsWith(".tar.zst", StringComparison.Ordinal) || lower.EndsWith(".tzst", StringComparison.Ordinal)) return "tar.zst";
        if (lower.EndsWith(".tar.lzma", StringComparison.Ordinal) || lower.EndsWith(".tlz", StringComparison.Ordinal)) return "tar.lzma";
        if (lower.EndsWith(".zip", StringComparison.Ordinal)) return "zip";
        if (lower.EndsWith(".7z", StringComparison.Ordinal)) return "7z";
        if (lower.EndsWith(".rar", StringComparison.Ordinal)) return "rar";
        if (lower.EndsWith(".tar", StringComparison.Ordinal)) return "tar";
        if (lower.EndsWith(".gz", StringComparison.Ordinal)) return "gz";
        if (lower.EndsWith(".bz2", StringComparison.Ordinal)) return "bz2";
        if (lower.EndsWith(".xz", StringComparison.Ordinal)) return "xz";
        if (lower.EndsWith(".zst", StringComparison.Ordinal)) return "zst";
        if (lower.EndsWith(".lzma", StringComparison.Ordinal)) return "lzma";
        if (lower.EndsWith(".cab", StringComparison.Ordinal)) return "cab";
        if (lower.EndsWith(".iso", StringComparison.Ordinal)) return "iso";
        if (lower.EndsWith(".lzh", StringComparison.Ordinal) || lower.EndsWith(".lha", StringComparison.Ordinal)) return "lzh";
        if (lower.EndsWith(".cpio", StringComparison.Ordinal)) return "cpio";
        if (lower.EndsWith(".exe", StringComparison.Ordinal) || lower.EndsWith(".msi", StringComparison.Ordinal)) return "installer";
        return "other";
    }

    internal static bool IsExtractable(string? name) => KindOf(name) is not ("installer" or "other");

    /// <summary>
    /// Extract <paramref name="archive"/> into <paramref name="destination"/>.
    /// Returns the list of files written, relative to the destination.
    /// </summary>
    internal static async Task<IReadOnlyList<string>> ExtractAsync(string archive, string destination,
        Action<string>? log, CancellationToken cancellation)
    {
        LauncherPaths.EnsureDir(destination);
        string kind = KindOf(archive);
        if (kind == "zip")
        {
            try
            {
                return await ExtractZipAsync(archive, destination, log, cancellation).ConfigureAwait(false);
            }
            catch (NotSupportedException)
            {
                // 托管 ZipArchive 不支持的压缩算法（如 Deflate64 / LZMA / Zstd）回落到系统 libarchive / 7-Zip。
                ResetDirectory(destination);
                return await ExtractWithExternalToolsAsync(archive, destination, kind, log, cancellation)
                    .ConfigureAwait(false);
            }
        }

        if (kind is "installer" or "other")
            throw new NotSupportedException($"不支持的压缩格式：{Path.GetExtension(archive)}");

        return await ExtractWithExternalToolsAsync(archive, destination, kind, log, cancellation).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<string>> ExtractZipAsync(string archive, string destination,
        Action<string>? log, CancellationToken cancellation)
    {
        var written = new List<string>();
        long total = 0;
        int entries = 0;

        using var zip = ZipFile.OpenRead(archive);
        string root = Path.GetFullPath(destination);
        foreach (var entry in zip.Entries)
        {
            cancellation.ThrowIfCancellationRequested();
            entries += 1;
            if (entries > MaxEntries)
                throw new InvalidDataException($"压缩包条目超过上限（{MaxEntries}）");

            string relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            if (string.IsNullOrWhiteSpace(relative))
                continue;

            string target;
            try
            {
                target = Path.GetFullPath(Path.Combine(root, relative));
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new InvalidDataException($"压缩包内路径无效：{entry.FullName}", error);
            }

            if (!LauncherPaths.IsInside(root, target))
                throw new InvalidDataException($"压缩包包含越界路径：{entry.FullName}");

            if (relative.EndsWith(Path.DirectorySeparatorChar) || entry.FullName.EndsWith('/'))
            {
                Directory.CreateDirectory(target);
                continue;
            }

            total += entry.Length;
            if (total > MaxExpandedBytes)
                throw new InvalidDataException($"解压后体积超过上限（{LauncherPaths.FormatBytes(MaxExpandedBytes)}）");

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using (var input = entry.Open())
            await using (var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                await input.CopyToAsync(output, cancellation).ConfigureAwait(false);
            }

            // Clear the read-only / hidden attributes some publishers set on their assets.
            try
            {
                var info = new FileInfo(target);
                if (info.Attributes.HasFlag(FileAttributes.ReadOnly))
                    info.Attributes &= ~FileAttributes.ReadOnly;
            }
            catch (IOException) { }

            written.Add(Path.GetRelativePath(root, target));
        }

        log?.Invoke($"解压完成：{written.Count} 个文件");
        return written;
    }

    private static void ResetDirectory(string destination)
    {
        LauncherPaths.DeleteTree(destination);
        LauncherPaths.EnsureDir(destination);
    }

    private static async Task<IReadOnlyList<string>> ExtractWithExternalToolsAsync(string archive, string destination,
        string kind, Action<string>? log, CancellationToken cancellation)
    {
        string tar = LauncherProcess.SystemTool("tar.exe") ?? "tar";
        var result = await RunBoundedExtractorAsync(tar, ["-xf", archive, "-C", destination],
            destination, log, cancellation).ConfigureAwait(false);
        if (!result.Ok)
        {
            ResetDirectory(destination);
            var retry = await RunBoundedExtractorAsync(tar, ["-xf", archive, "-C", destination, "--force-local"],
                destination, log, cancellation).ConfigureAwait(false);
            result = retry;
        }

        if (!result.Ok && FindSevenZip() is { } sevenZip)
        {
            ResetDirectory(destination);
            result = await RunBoundedExtractorAsync(sevenZip, ["x", "-y", "-p-", $"-o{destination}", archive],
                destination, log, cancellation).ConfigureAwait(false);
        }

        if (!result.Ok && kind == "rar" && FindUnrar() is { } unrar)
        {
            ResetDirectory(destination);
            string destArg = destination.EndsWith(Path.DirectorySeparatorChar)
                ? destination
                : destination + Path.DirectorySeparatorChar;
            result = await RunBoundedExtractorAsync(unrar, ["x", "-y", "-o+", "-p-", archive, destArg],
                destination, log, cancellation).ConfigureAwait(false);
        }

        if (!result.Ok)
        {
            string reason = LauncherProcess.FirstLine(result.Combined);
            if (kind == "rar" && FindSevenZip() is null && FindUnrar() is null && reason.Length == 0)
                reason = "当前系统内置解压工具不支持此 RAR 格式，请安装 7-Zip 或 WinRAR 后重试";
            throw new InvalidOperationException($"解压失败：{reason}");
        }

        var written = CollectWrittenFiles(destination);
        log?.Invoke($"解压完成：{written.Count} 个文件");
        return written;
    }

    private static string? FindSevenZip() =>
        FindInstalledTool("7z.exe",
            @"7-Zip\7z.exe",
            @"7-Zip\7za.exe");

    private static string? FindUnrar() =>
        FindInstalledTool("UnRAR.exe",
            @"WinRAR\UnRAR.exe",
            @"WinRAR\WinRAR.exe")
        ?? FindOnPath("WinRAR.exe");

    private static string? FindInstalledTool(string pathCommand, params string[] programFilesRelativePaths)
    {
        if (FindOnPath(pathCommand) is { } onPath)
            return onPath;

        foreach (var folder in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                 })
        {
            if (string.IsNullOrWhiteSpace(folder))
                continue;
            foreach (string relative in programFilesRelativePaths)
            {
                string candidate = Path.Combine(folder, relative);
                if (File.Exists(candidate))
                    return candidate;
            }
        }
        return null;
    }

    private static string? FindOnPath(string fileName)
    {
        string? pathVariable = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathVariable))
            return null;

        foreach (string raw in pathVariable.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string directory = raw.Trim().Trim('"');
            if (directory.Length == 0)
                continue;
            try
            {
                string candidate = Path.Combine(directory, fileName);
                if (File.Exists(candidate))
                    return candidate;
            }
            catch (ArgumentException)
            {
            }
        }
        return null;
    }

    private static List<string> CollectWrittenFiles(string destination)
    {
        var written = new List<string>();
        string root = Path.GetFullPath(destination);
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            string current = stack.Pop();
            try
            {
                foreach (string file in Directory.EnumerateFiles(current))
                {
                    written.Add(Path.GetRelativePath(root, file));
                    if (written.Count >= MaxEntries)
                        return written;
                }
                foreach (string dir in Directory.EnumerateDirectories(current))
                {
                    var info = new DirectoryInfo(dir);
                    if (!info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        stack.Push(dir);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        return written;
    }

    private static async Task<ProcessResult> RunBoundedExtractorAsync(string executable, IEnumerable<string> arguments,
        string destination, Action<string>? log, CancellationToken cancellation)
    {
        using var process = new Process
        {
            StartInfo = LauncherProcess.StartInfo(executable, arguments, destination),
            EnableRaisingEvents = true,
        };
        var output = new StringBuilder();
        var error = new StringBuilder();
        void Capture(StringBuilder target, string? line)
        {
            if (line is null)
                return;
            target.AppendLine(line);
            log?.Invoke(line);
        }

        process.OutputDataReceived += (_, args) => Capture(output, args.Data);
        process.ErrorDataReceived += (_, args) => Capture(error, args.Data);
        try
        {
            if (!process.Start())
                return new ProcessResult(-1, string.Empty, "无法启动解压程序");
            if (process.StartInfo.RedirectStandardInput)
            {
                try { process.StandardInput.Close(); }
                catch (IOException) { }
            }
        }
        catch (Exception startError) when (startError is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new ProcessResult(-1, string.Empty, startError.Message);
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        attempt.CancelAfter(TimeSpan.FromMinutes(10));
        var wait = process.WaitForExitAsync(attempt.Token);
        try
        {
            while (!wait.IsCompleted)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(500), attempt.Token).ConfigureAwait(false);
                if (!wait.IsCompleted)
                    EnsureExtractedTreeWithinLimits(destination);
            }
            await wait.ConfigureAwait(false);
            EnsureExtractedTreeWithinLimits(destination);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            LauncherJob.KillTree(process);
            throw new InvalidOperationException("解压超过 10 分钟，已停止");
        }
        catch
        {
            LauncherJob.KillTree(process);
            throw;
        }
        finally
        {
            if (!process.HasExited)
                LauncherJob.KillTree(process);
        }

        process.WaitForExit();
        return new ProcessResult(process.ExitCode, output.ToString(), error.ToString());
    }

    private static void EnsureExtractedTreeWithinLimits(string root)
    {
        var (entries, bytes) = MeasureExtractedTree(root);
        if (entries > MaxEntries)
            throw new InvalidDataException($"压缩包条目超过上限（{MaxEntries}）");
        if (bytes > MaxExpandedBytes)
            throw new InvalidDataException($"解压后体积超过上限（{LauncherPaths.FormatBytes(MaxExpandedBytes)}）");
    }

    private static (int Entries, long Bytes) MeasureExtractedTree(string root)
    {
        int entries = 0;
        long bytes = 0;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            string current = pending.Pop();
            foreach (string file in Directory.EnumerateFiles(current))
            {
                entries += 1;
                var info = new FileInfo(file);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException($"压缩包包含重解析文件：{file}");
                if (info.Length > MaxExpandedBytes - bytes)
                    return (entries, MaxExpandedBytes + 1);
                bytes += info.Length;
                if (entries > MaxEntries || bytes > MaxExpandedBytes)
                    return (entries, bytes);
            }

            foreach (string directory in Directory.EnumerateDirectories(current))
            {
                entries += 1;
                var info = new DirectoryInfo(directory);
                if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException($"压缩包包含重解析目录：{directory}");
                if (entries > MaxEntries)
                    return (entries, bytes);
                pending.Push(directory);
            }
        }
        return (entries, bytes);
    }

    /// <summary>
    /// When an archive wraps everything in one folder, treat that folder as the root.
    /// Returns the directory the caller should treat as the port root.
    /// </summary>
    internal static string ResolvePortRoot(string extractedDir, IReadOnlyList<string> files)
    {
        if (files.Count == 0)
            return extractedDir;

        var firstSegments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in files)
        {
            int index = file.IndexOf(Path.DirectorySeparatorChar);
            if (index <= 0)
                return extractedDir;
            firstSegments.Add(file[..index]);
            if (firstSegments.Count > 1)
                return extractedDir;
        }

        if (firstSegments.Count != 1)
            return extractedDir;

        string only = Path.Combine(extractedDir, firstSegments.First());
        return Directory.Exists(only) ? only : extractedDir;
    }
}
