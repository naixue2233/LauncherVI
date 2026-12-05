using System.Globalization;
using System.IO;
using System.Text;

namespace LauncherVI.Engine;

/// <summary>日志面板要显示的一个会话：标题时间 + 尾部的行。</summary>
internal sealed record LauncherLogSession(DateTime At, string Path, IReadOnlyList<string> Lines, bool Truncated);

/// <summary>「上次会话 + 本次会话」，日志面板的唯一数据源。</summary>
internal sealed record LauncherLogSessions(LauncherLogSession Previous, LauncherLogSession Current);

/// <summary>
/// 启动器自己的运行日志：写盘策略（会话滚动 / 按日期清理）与限量读取。
/// <para>
/// 磁盘上就两个文件：
/// <list type="bullet">
/// <item><c>logs/launcher.log</c> —— 本次启动会话，单文件上限 2 MB。</item>
/// <item><c>logs/launcherlog_old.txt</c> —— 历史，按会话分段追加，每段开头是
/// <c>===== session yyyy-MM-dd HH:mm:ss =====</c>。这个分段头同时是「按日期清理」和
/// 「只取最后一段」两件事的唯一依据，所以格式写进文件后不要随便改。</item>
/// </list>
/// 为什么分段：日志面板只显示「上次 + 这次」，分段让读取端从文件尾部倒着扫，
/// 扫到上一个分段头就停 —— 不必把几 MB 历史读进内存。
/// </para>
/// </summary>
internal static class LauncherLog
{
    /// <summary>单次会话的文件上限。写超了就把这一段折进历史，launcher.log 从空文件继续。</summary>
    private const long MaxSessionBytes = 2 * 1024 * 1024;

    /// <summary>
    /// 历史保留天数（含今天）。按分段头里的日期判断，不看文件时间戳：
    /// 文件时间戳会被复制、解压、同步工具改掉，分段头里的时间是写日志那一刻的真实时间。
    /// </summary>
    private const int KeepDays = 7;

    /// <summary>历史文件大小上限。7 天里开几十次启动器也能攒出很大一坨，日期之外还得有条硬线。</summary>
    private const long MaxHistoryBytes = 4 * 1024 * 1024;

    /// <summary>历史分段条数上限（同样只是兜底，正常使用远达不到）。</summary>
    private const int MaxHistorySegments = 80;

    /// <summary>连续写失败多少次后彻底放弃写日志。</summary>
    private const int MaxConsecutiveFailures = 5;

    /// <summary>分段头前缀 / 后缀 / 时间格式：写入端与读取端共用，改一处两边一起变。</summary>
    private const string SegmentHeader = "===== session ";
    private const string SegmentHeaderSuffix = " =====";
    private const string SegmentTimeFormat = "yyyy-MM-dd HH:mm:ss";

    private static readonly object Gate = new();
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private static bool _unavailable;
    private static bool _prepared;
    private static int _failures;
    private static bool _selfCheckFailed;
    private static string _lastFailure = string.Empty;

    /// <summary>本次会话开始的时间；滚动时写进历史分段头，也给面板标「本次会话」。</summary>
    internal static DateTime SessionStartedAt { get; private set; } = DateTime.Now;

    /// <summary>
    /// 日志写不进去了吗（主动自检失败，或连续失败到彻底放弃）。
    /// <para>
    /// 这是 issue #43 里「日志完全没有新内容」那一半的补救：盘写不进去时，日志本身
    /// 没有任何地方能说出来，只能由界面主动问一句再提示用户。所以状态位留在这里，
    /// 让启动流程与主界面都能读到。
    /// </para>
    /// </summary>
    internal static bool WriteBroken => _unavailable || _selfCheckFailed;

    /// <summary>最近一次写失败的原因（给界面/日志面板显示用）；没失败过是空串。</summary>
    internal static string LastWriteFailure => _lastFailure;

    /// <summary>这次写失败的具体路径（写不进去的那个文件），供提示里说清"哪一份写不了"。</summary>
    internal static string LogFilePath => LauncherPaths.LogFile;

    internal static void Write(string area, string message) => TryWrite(area, message);

    /// <summary>
    /// 写一行日志并**告诉调用方成不成**。失败一定不会抛（日志绝不拖垮启动器），
    /// 但会记在 <see cref="WriteBroken"/> / <see cref="LastWriteFailure"/> 上。
    /// </summary>
    internal static bool TryWrite(string area, string message)
    {
        if (_unavailable)
            return false;
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{area}] {message}{Environment.NewLine}";
        lock (Gate)
        {
            try
            {
                EnsurePrepared();
                Directory.CreateDirectory(LauncherPaths.LogDir);
                var info = new FileInfo(LauncherPaths.LogFile);
                // 长跑会话（一次预编译能刷几十万行端口输出）中途也要封顶：写超了就把已经写下的
                // 这一段折进历史，launcher.log 从空文件继续，日志不断档。
                if (info.Exists && info.Length > MaxSessionBytes)
                    RollCurrentToHistory(SessionStartedAt);
                File.AppendAllText(LauncherPaths.LogFile, line, Utf8);
                _failures = 0;
                // 写进去了就说明日志现在是好的：之前那次自检失败（或临时占用）不再成立，
                // 免得界面一直挂着一句"日志无法写入"。
                _selfCheckFailed = false;
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                // 日志永远不能把启动器拖下水。但一次 IOException 往往只是别人正握着文件
                // （杀毒扫描、上一次进程还在收尾），立刻永久关掉会丢掉整个会话的诊断信息，
                // 所以连续失败几次才放弃。
                _lastFailure = $"{error.GetType().Name}: {error.Message}";
                if (++_failures >= MaxConsecutiveFailures)
                    _unavailable = true;
                return false;
            }
        }
    }

    /// <summary>
    /// 主动自检：真写一行进日志文件，成功就把一行「自检通过」留在日志里。
    /// 启动时调用一次，失败（权限 / 安装位置 / 盘写不了）就会被界面看见并提示。
    /// </summary>
    internal static bool VerifyWritable(string note)
    {
        bool ok = TryWrite("log", $"日志写入自检：{note}");
        _selfCheckFailed = !ok;
        return ok;
    }

    internal static void Write(string area, Exception error) => Write(area, error.ToString());

    /// <summary>会话开场：把上一次的 launcher.log 滚进历史、清掉过期历史。重复调用是空操作。</summary>
    internal static void BeginSession()
    {
        lock (Gate)
        {
            try
            {
                EnsurePrepared();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // 滚动失败不影响写日志：最坏情况是旧内容继续留在 launcher.log 里。
            }
        }
    }

    /// <summary>
    /// 日志面板的数据源：历史文件里的最后一段（上次会话）+ 本次会话，各自只取尾部
    /// <paramref name="maxLinesPerSession"/> 行、最多 <paramref name="maxBytesPerSession"/> 字节。
    /// 两个上限都必须给：行数决定 UI 树的规模，字节数挡住「一行几十 KB」的端口输出。
    /// </summary>
    internal static LauncherLogSessions ReadSessions(int maxLinesPerSession, int maxBytesPerSession)
    {
        var previous = ReadSession(LauncherPaths.LogHistoryFile, null, lastSegmentOnly: true,
            maxLinesPerSession, maxBytesPerSession);
        var current = ReadSession(LauncherPaths.LogFile, SessionStartedAt, lastSegmentOnly: false,
            maxLinesPerSession, maxBytesPerSession);
        return new LauncherLogSessions(previous, current);
    }

    private static LauncherLogSession ReadSession(string path, DateTime? knownAt, bool lastSegmentOnly,
        int maxLines, int maxBytes)
    {
        var (text, windowTruncated) = ReadTailText(path, maxBytes);

        var lines = new List<string>();
        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd('\r');
            if (line.Length > 0)
                lines.Add(line);
        }

        DateTime? at = knownAt;
        bool truncated = windowTruncated;
        if (lastSegmentOnly)
        {
            int header = -1;
            for (int index = lines.Count - 1; index >= 0; index--)
            {
                if (!TryParseSegmentHeader(lines[index], out DateTime found))
                    continue;
                header = index;
                at = found;
                break;
            }

            if (header >= 0)
            {
                // 分段头之前是更早的会话 —— 面板不显示历史，直接丢掉。
                lines.RemoveRange(0, header + 1);
                // 头在窗口里就说明本段是从头读起的，能不能读完只看行数上限。
                truncated = false;
            }
            else
            {
                // 窗口里连一个分段头都没有：要么整份文件就是一段（旧格式），
                // 要么这一段的开头被字节上限截掉了。
                truncated = windowTruncated;
            }
        }

        if (lines.Count > maxLines)
        {
            lines.RemoveRange(0, lines.Count - maxLines);
            truncated = true;
        }

        return new LauncherLogSession(at ?? DateTime.Now, path, lines, truncated);
    }

    /// <summary>只读文件尾部的一段 UTF-8 文本，返回是否把开头截掉了。</summary>
    private static (string Text, bool Truncated) ReadTailText(string path, int maxBytes)
    {
        try
        {
            if (!File.Exists(path) || maxBytes <= 0)
                return (string.Empty, false);

            using var stream = OpenRead(path);
            long length = stream.Length;
            if (length == 0)
                return (string.Empty, false);

            int take = (int)Math.Min(length, maxBytes);
            bool truncated = take < length;
            stream.Seek(length - take, SeekOrigin.Begin);

            var buffer = new byte[take];
            int read = 0;
            while (read < take)
            {
                int chunk = stream.Read(buffer, read, take - read);
                if (chunk <= 0)
                    break;
                read += chunk;
            }

            string text = Encoding.UTF8.GetString(buffer, 0, read);
            if (truncated)
            {
                // 从中间切开的第一个字符可能是半个 UTF-8 序列，丢掉这一行残片。
                int newline = text.IndexOf('\n');
                text = newline >= 0 ? text[(newline + 1)..] : string.Empty;
            }
            return (text, truncated);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (string.Empty, false);
        }
    }

    private static void EnsurePrepared()
    {
        if (_prepared)
            return;
        // 先立标志再干活：下面任何一步失败都不该让每一次写日志都重跑一遍滚动
        // （那样会把同一份内容反复追加进历史）。
        _prepared = true;
        SessionStartedAt = DateTime.Now;
        Directory.CreateDirectory(LauncherPaths.LogDir);
        RollCurrentToHistory(null);
        PruneHistory();
        DeleteStaleLegacyBackups();
    }

    /// <summary>
    /// 把当前会话文件整体追加成历史里的一个新分段，然后删掉它。
    /// 先追加再删除：中途崩溃最多让历史里多一段重复内容，绝不会丢日志。
    /// </summary>
    private static void RollCurrentToHistory(DateTime? label)
    {
        string current = LauncherPaths.LogFile;
        if (!File.Exists(current))
            return;

        var info = new FileInfo(current);
        if (info.Length == 0)
        {
            File.Delete(current);
            return;
        }

        // 启动时 caller 不知道上一次会话是什么时候开始的，用文件第一行的时间戳；
        // 读不出来（文件被写坏 / 只有一行半截）才退到文件时间。
        DateTime segmentAt = label ?? ReadFirstTimestamp(current) ?? info.LastWriteTime;

        bool endsWithNewline;
        using (var probe = OpenRead(current))
        {
            probe.Seek(-1, SeekOrigin.End);
            endsWithNewline = probe.ReadByte() == '\n';
        }

        using (var history = new FileStream(LauncherPaths.LogHistoryFile, FileMode.Append,
                   FileAccess.Write, FileShare.Read, 64 * 1024, FileOptions.SequentialScan))
        {
            byte[] header = Utf8.GetBytes(SegmentHeader +
                                           segmentAt.ToString(SegmentTimeFormat, CultureInfo.InvariantCulture) +
                                           SegmentHeaderSuffix + Environment.NewLine);
            history.Write(header, 0, header.Length);
            using (var source = OpenRead(current))
                source.CopyTo(history, 64 * 1024);
            // 上一次进程被强杀时文件末尾没有换行，补一个，
            // 否则下一段的头会和上一段的最后一行粘在同一行里，读取端就切不开了。
            if (!endsWithNewline)
                history.WriteByte((byte)'\n');
        }

        File.Delete(current);
    }

    /// <summary>按日期清理历史：只保留最近 <see cref="KeepDays"/> 天（含今天）的分段。</summary>
    private static void PruneHistory()
    {
        string path = LauncherPaths.LogHistoryFile;
        if (!File.Exists(path))
            return;

        var segments = ReadSegments(path);
        if (segments.Count == 0)
        {
            // 只剩空文件（或读不出内容）：删掉，免得每年留一个空壳。
            try
            {
                if (new FileInfo(path).Length == 0)
                    File.Delete(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
            return;
        }

        DateTime cutoff = DateTime.Today.AddDays(-(KeepDays - 1));
        var kept = segments.Where(segment => segment.At >= cutoff).ToList();

        // 日期之外还有两条硬上限，防止「一天开几十次」把文件撑到几十 MB。
        while (kept.Count > MaxHistorySegments)
            kept.RemoveAt(0);
        while (kept.Count > 1 && kept.Sum(segment => segment.Bytes) > MaxHistoryBytes)
            kept.RemoveAt(0);

        if (kept.Count == segments.Count)
            return;

        WriteSegmentsAtomic(path, kept);
    }

    /// <summary>
    /// 旧方案（按大小轮转）留下的 launcher.log.1 / .2 … 不在「上次 + 本次」模型里，
    /// 留着只会让 7 天策略失效；最近的一份不动，方便回退到旧版本时还能看。
    /// </summary>
    private static void DeleteStaleLegacyBackups()
    {
        DateTime cutoff = DateTime.Today.AddDays(-(KeepDays - 1));
        try
        {
            foreach (string file in Directory.EnumerateFiles(LauncherPaths.LogDir, "launcher.log.*"))
            {
                if (new FileInfo(file).LastWriteTime < cutoff)
                    File.Delete(file);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class HistorySegment
    {
        internal HistorySegment(DateTime at) => At = at;

        internal DateTime At { get; }
        internal List<string> Lines { get; } = [];
        /// <summary>估算字节数（行字符数 × 2），只用来判断要不要按大小丢最老的段。</summary>
        internal long Bytes { get; set; }
    }

    private static List<HistorySegment> ReadSegments(string path)
    {
        var segments = new List<HistorySegment>();
        DateTime fallback;
        try
        {
            fallback = new FileInfo(path).LastWriteTime;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            fallback = DateTime.Now;
        }

        HistorySegment? current = null;
        try
        {
            using var stream = OpenRead(path);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            while (reader.ReadLine() is { } line)
            {
                if (TryParseSegmentHeader(line, out DateTime at))
                {
                    current = new HistorySegment(at);
                    segments.Add(current);
                    continue;
                }

                if (current is null)
                {
                    // 旧格式（整份文件就是一段，没有分段头）：整份当一段处理，
                    // 用文件时间标注，这样它也会被 7 天策略正常处理掉。
                    current = new HistorySegment(fallback);
                    segments.Add(current);
                }

                current.Lines.Add(line);
                current.Bytes += line.Length * 2L + 2;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return segments;
        }

        // 只有分段头、没有内容的段没有价值。
        segments.RemoveAll(segment => segment.Lines.Count == 0);
        return segments;
    }

    private static bool TryParseSegmentHeader(string line, out DateTime at)
    {
        at = default;
        if (!line.StartsWith(SegmentHeader, StringComparison.Ordinal))
            return false;

        string body = line[SegmentHeader.Length..];
        if (body.EndsWith(SegmentHeaderSuffix, StringComparison.Ordinal))
            body = body[..^SegmentHeaderSuffix.Length];

        return DateTime.TryParseExact(body.Trim(), SegmentTimeFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out at);
    }

    private static void WriteSegmentsAtomic(string path, List<HistorySegment> segments)
    {
        string directory = Path.GetDirectoryName(path) ?? LauncherPaths.LogDir;
        string temporary = Path.Combine(directory, Path.GetFileName(path) + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                foreach (var segment in segments)
                {
                    byte[] header = Utf8.GetBytes(SegmentHeader +
                                                   segment.At.ToString(SegmentTimeFormat, CultureInfo.InvariantCulture) +
                                                   SegmentHeaderSuffix + Environment.NewLine);
                    stream.Write(header, 0, header.Length);
                    foreach (string line in segment.Lines)
                    {
                        byte[] bytes = Utf8.GetBytes(line + Environment.NewLine);
                        stream.Write(bytes, 0, bytes.Length);
                    }
                }
            }
            // 整份替换：读取端要么看到旧的、要么看到新的，不会看到被删一半的文件。
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 清理失败不是致命问题：下次启动再试，期间只是多留几天历史。
        }
        finally
        {
            try
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>取会话文件第一行的时间戳，当作这段历史的标注时间。读不出来返回 null。</summary>
    private static DateTime? ReadFirstTimestamp(string path)
    {
        try
        {
            using var stream = OpenRead(path);
            var buffer = new byte[256];
            int read = stream.Read(buffer, 0, buffer.Length);
            string head = Encoding.UTF8.GetString(buffer, 0, read);
            int newline = head.IndexOf('\n');
            if (newline > 0)
                head = head[..newline];
            // 日志行是 "时间戳 [区域] 内容"：只取开头那 23 个字符（yyyy-MM-dd HH:mm:ss.fff），
            // 整行拿去解析必然失败（后面还有 [区域] 和正文）。
            string stamp = head.Trim();
            if (stamp.Length > 23)
                stamp = stamp[..23].TrimEnd();
            return DateTime.TryParseExact(stamp, "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out DateTime at) ? at : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>共享读：日志随时被别的线程追加，也可能正在被滚动（删/改名），所以连删除共享都要开。</summary>
    private static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
            FileOptions.SequentialScan);
}
