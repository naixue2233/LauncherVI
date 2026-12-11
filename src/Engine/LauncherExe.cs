using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>
/// Executable discovery and PE inspection.
/// The deploy engine must never "invent" a launch target: it scores the .exe
/// files it finds, and the subsystem check keeps a GUI program out of the
/// silent-launch probe (a GUI program never answers on a pipe).
/// </summary>
internal static class LauncherExe
{
    private static readonly Regex SkipName = new(
        "^(unins|setup|install|vc_?redist|dxsetup|dotnet|crashpad|elevate|notification|squirrel)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex BoostName = new(
        "(victory|scarlett|gta|larp|leonida|americas|launcher|port|runtime|xenia|emulator|play)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex DemoteName = new(
        "(crash|report|updater|helper|service|benchmark|test|probe|sample)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SkipDirectory = new(
        "^(node_modules|\\.git|docs?|src|target|crates|assets|shaders?|sdk)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Dictionary<string, string> SubsystemCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object CacheGate = new();

    /// <summary>Most plausible launch target under <paramref name="dir"/>, or null.</summary>
    internal static string? Find(string dir, string? hintedExe = null)
    {
        if (!string.IsNullOrWhiteSpace(hintedExe))
        {
            string direct = Path.Combine(dir, hintedExe.Replace('/', Path.DirectorySeparatorChar));
            if (!IsXboxTitle(direct) && File.Exists(direct))
                return direct;
        }

        var candidates = new List<(string Path, double Score)>();
        Walk(dir, 0, candidates);
        if (candidates.Count == 0)
            return null;

        return candidates.OrderByDescending(candidate => candidate.Score).First().Path;
    }

    private static void Walk(string dir, int depth, List<(string Path, double Score)> into)
    {
        if (depth > 4)
            return;
        IEnumerable<string> files;
        IEnumerable<string> directories;
        try
        {
            // 必须在 try 里就物化：EnumerateFiles/EnumerateDirectories 是延迟求值，
            // 真正的 IO（权限错误、目录被删）发生在 foreach 那一行，不在赋值这一行。
            files = Directory.EnumerateFiles(dir, "*.exe").ToList();
            directories = Directory.EnumerateDirectories(dir).ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (string file in files)
        {
            string name = Path.GetFileName(file);
            if (IsXboxTitle(name) || SkipName.IsMatch(name))
                continue;
            long size = 0;
            try { size = new FileInfo(file).Length; }
            catch (IOException) { }

            double score = Math.Log10(Math.Max(1, size)) * 4;
            if (BoostName.IsMatch(name)) score += 20;
            if (DemoteName.IsMatch(name)) score -= 25;
            if (depth == 0) score += 6;
            into.Add((file, score));
        }

        foreach (string child in directories)
        {
            string name = Path.GetFileName(child);
            if (SkipDirectory.IsMatch(name))
                continue;
            var info = new DirectoryInfo(child);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                continue;
            Walk(child, depth + 1, into);
        }
    }

    internal static bool IsXboxTitle(string path) => string.Equals(Path.GetFileName(path),
        LauncherGameAssets.ScarlettExecutable, StringComparison.OrdinalIgnoreCase);

    internal static string RelativeExe(string portDir, string exe)
    {
        try
        {
            string relative = Path.GetRelativePath(portDir, exe);
            return relative.StartsWith("..", StringComparison.Ordinal) ? exe : relative;
        }
        catch (ArgumentException)
        {
            return exe;
        }
    }

    private static readonly Dictionary<ushort, string> Subsystems = new()
    {
        [0] = "unknown",
        [1] = "native",
        [2] = "gui",
        [3] = "console",
        [5] = "os2",
        [7] = "posix",
        [9] = "windows-ce",
        [10] = "efi",
    };

    /// <summary>Read the PE subsystem without loading the binary.</summary>
    internal static string ReadSubsystem(string path)
    {
        lock (CacheGate)
        {
            if (SubsystemCache.TryGetValue(path, out var cached))
                return cached;
        }

        string result = "unknown";
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new BinaryReader(stream);
            if (stream.Length > 0x200)
            {
                stream.Position = 0x3C;
                int peOffset = reader.ReadInt32();
                if (peOffset > 0 && peOffset + 24 < stream.Length)
                {
                    stream.Position = peOffset;
                    if (reader.ReadUInt32() == 0x00004550) // "PE\0\0"
                    {
                        // PE32 和 PE32+ 的 Subsystem 相对 OptionalHeader 起点都是 +0x44：
                        // 多出来的 8 字节（ImageBase 8 / BaseOfData 4）全在 +0x44 之前，
                        // 写成 +0x48 会读到 Win32VersionValue，把 x86 通配成 unknown。
                        int subsystemOffset = peOffset + 24 + 0x44;
                        if (subsystemOffset + 2 <= stream.Length)
                        {
                            stream.Position = subsystemOffset;
                            ushort value = reader.ReadUInt16();
                            result = Subsystems.GetValueOrDefault(value, "unknown");
                        }
                    }
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or EndOfStreamException)
        {
            result = "unknown";
        }

        lock (CacheGate)
        {
            if (SubsystemCache.Count > 400)
                SubsystemCache.Clear();
            SubsystemCache[path] = result;
        }
        return result;
    }

    internal static bool IsGuiExecutable(string path) => ReadSubsystem(path) == "gui";

    internal static bool IsScriptWrapper(string path)
    {
        string extension = Path.GetExtension(path).ToLowerInvariant();
        return extension is ".cmd" or ".bat" or ".ps1";
    }

    /// <summary>Start a detached process (the game) with an explicit working directory.</summary>
    internal static Process StartDetached(string fileName, IEnumerable<string> arguments, string workdir,
        IReadOnlyDictionary<string, string>? environment = null, bool showConsole = false)
    {
        // redirect: false keeps the game attached to the desktop handles it expects and
        // stops the launcher from buffering its output. The encoding fields are omitted by
        // StartInfo in that mode because Process.Start rejects an encoding without redirection.
        // 这条路径不解析输出，所以日志模式直接给它一个原生控制台窗口就够了。
        var info = LauncherProcess.StartInfo(fileName, arguments, workdir, environment, redirect: false,
            nativeConsole: showConsole);
        var process = new Process { StartInfo = info };
        process.Start();
        // redirect:false 时 StandardInput 不存在（访问即抛 InvalidOperationException），
        // 所以"关掉 stdin 让端口不再等交互输入"只能靠重定向来做 —— 见 StartTracked。
        return process;
    }

    /// <summary>
    /// Start the game with its stdout/stderr pumped into <paramref name="sink"/>.
    /// Ports such as victory.exe print why they refuse to start (an unsupported switch,
    /// a missing DLL) and then exit; without this that text goes nowhere and the failure
    /// looks like "the game just does not start".
    /// </summary>
    internal static Process StartTracked(string fileName, IEnumerable<string> arguments, string workdir,
        IReadOnlyDictionary<string, string>? environment, Action<string> sink, bool showConsole = false,
        System.Text.Encoding? outputEncoding = null)
    {
        var info = LauncherProcess.StartInfo(fileName, arguments, workdir, environment, redirect: true,
            encoding: outputEncoding);
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };

        // 日志模式：输出照旧重定向（进度解析靠它），同时每行再转发一份到镜像控制台窗口，
        // 这样窗口里能实时看到，启动器里的进度也不会断。
        LauncherConsoleMirror? mirror = showConsole ? LauncherConsoleMirror.Start(Path.GetFileName(fileName)) : null;

        void Relay(string? line)
        {
            if (string.IsNullOrWhiteSpace(line))
                return;
            mirror?.Write(line);
            sink(line);
        }

        process.OutputDataReceived += (_, args) => Relay(args.Data);
        process.ErrorDataReceived += (_, args) => Relay(args.Data);
        if (mirror is not null)
        {
            mirror.Write($"── {Path.GetFileName(fileName)} ──");
            // 控制台只是观察窗口，不是游戏的生命线（P1-4）：窗口被关、宿主退出、管道断开
            // 都只停镜像（LauncherConsoleMirror 已经记了「控制台已关闭，日志继续写入文件」），
            // 游戏继续跑。结束游戏只走用户点「强行停止」或关闭启动器主窗口。
            mirror.ConsoleClosed += () =>
                LauncherLog.Write("launch", "控制台已关闭，游戏进程继续运行（输出仍写入日志文件）");
            process.Exited += (_, _) => mirror.Dispose();
        }
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        // 重定向模式下我们不留可写的 stdin：立刻关掉，端口读到 EOF 就走非交互分支，
        // 不会卡在"请输入 y/n"这种提问上（redirect:false 的路径根本没这个机会）。
        try
        {
            process.StandardInput.Close();
        }
        catch (Exception error) when (error is InvalidOperationException or IOException)
        {
            LauncherLog.Write("launch", $"关闭子进程 stdin 失败：{error.Message}");
        }
        return process;
    }
}
