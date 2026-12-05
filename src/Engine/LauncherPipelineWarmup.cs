using System.Globalization;
using System.IO;

namespace LauncherVI.Engine;

/// <summary>
/// 管线预热的两条判据，纯逻辑（tests/repository-builds 直接编这个文件，能真跑）。
/// <para>
/// 一、「端口到底产出没产出」：白名单，只认 <c>warm-done.txt</c> 有内容，
/// 或者 <c>host-pipelines.bin</c> 的写入时间晚于本次预编译的开始时间。
/// 以前这里是黑名单 —— <c>pipelines</c> 目录里除了三本台账，非空的文件全算产物；
/// 而 Darner 那个目录里剩下的全是索引（<c>known-pipelines.bin</c> 53 MB、<c>adapters</c> 1 B……），
/// 于是玩家玩过一局、端口刚写下清单，启动器就把这一版永久打上 warm 标，管线一条都没热过。
/// </para>
/// <para>
/// 二、「上次的记录还算不算数」：记录里存着当时的索引指纹（<c>known-pipelines.bin</c> 的大小 +
/// 最后写入时间）。又玩了一局、索引变了，说明有新的管线可以热，这一版就该再补一次。
/// </para>
/// </summary>
internal static class LauncherPipelineWarmup
{
    /// <summary>
    /// 端口预热阶段的成果台账：每预热成功一条管线写一行 <c>&lt;host key&gt; &lt;pipeline hash&gt;</c>，
    /// 中断后再跑会接着它往下做。真机确认过：它不是「一次跑完了」的一次性标记 —— 我中止在一趟
    /// 预热的开头，它就停在了 111 行 / 5,550 字节，而 <c>host-pipelines.bin</c> 根本没写出来。
    /// <para>
    /// 但它仍然只有**预热**阶段会写（玩一局不会碰它，只有索引 <c>known-*.bin</c> 会被写），
    /// 所以「有内容」能证明管线那一半真的跑过、并且落下了成果，这跟索引是两码事。
    /// </para>
    /// </summary>
    internal const string DoneFile = "warm-done.txt";

    /// <summary>端口预热出来的管线库：它的写入时间能证明「这一轮真的做出了东西」。</summary>
    internal const string LibraryFile = "host-pipelines.bin";

    /// <summary>端口记「我知道哪些管线」的清单。这是输入不是产物，但它变了就该再热一次。</summary>
    internal const string IndexFile = "known-pipelines.bin";

    /// <summary>索引指纹：大小 + 最后写入时间（UTC ticks）。</summary>
    internal readonly record struct IndexStamp(long Size, long WriteTicks)
    {
        /// <summary>旧记录里根本没有指纹：不知道当时索引长什么样，不能拿它当「已经预热过」。</summary>
        internal static readonly IndexStamp Unknown = new(-1, -1);

        /// <summary>记录时目录里没有索引：端口读不到清单，那时预热必然 0 条。</summary>
        internal static readonly IndexStamp Missing = new(-1, 0);

        /// <summary>索引在不在（0 字节的索引算不在：端口从它里面读不出任何管线）。</summary>
        internal bool Exists => Size >= 0;

        /// <summary>读一次索引指纹。<paramref name="pipelinesDir"/> 是端口的 <c>pipelines</c> 目录。</summary>
        internal static IndexStamp Read(string pipelinesDir)
        {
            if (string.IsNullOrEmpty(pipelinesDir))
                return Missing;
            try
            {
                var file = new FileInfo(Path.Combine(pipelinesDir, IndexFile));
                return file.Exists && file.Length > 0
                    ? new IndexStamp(file.Length, file.LastWriteTimeUtc.Ticks)
                    : Missing;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException or PathTooLongException)
            {
                return Missing;
            }
        }

        internal static bool TryParse(string? size, string? ticks, out IndexStamp stamp)
        {
            stamp = Unknown;
            if (!long.TryParse(size, NumberStyles.Integer, CultureInfo.InvariantCulture, out long bytes)
                || !long.TryParse(ticks, NumberStyles.Integer, CultureInfo.InvariantCulture, out long written))
                return false;
            stamp = new IndexStamp(bytes, written);
            return true;
        }
    }

    /// <summary>端口管线目录里到底有没有产出，以及证据是哪个文件。</summary>
    internal readonly record struct WarmOutput(bool Produced, string Evidence, string Dir)
    {
        internal static WarmOutput None(string dir) => new(false, string.Empty, dir);
    }

    /// <summary>
    /// 这个 <c>pipelines</c> 目录里的产物判据（白名单）。
    /// <para>
    /// <paramref name="sinceUtc"/> 是本次预编译的开始时间；给 <c>null</c> 表示「没有本次运行」，
    /// 这时只有 <c>warm-done.txt</c> 有内容才算 —— 旧库文件是上一轮的，不能替这一轮作证。
    /// </para>
    /// 索引（<c>known-*.bin</c>）、锁（<c>host-pipelines.lock</c>）、<c>adapters</c>、
    /// <c>hardware-*</c>、<c>early-/slow-pipelines.txt</c>、<c>static-samplers.txt</c>、
    /// <c>warm-bad.txt</c> 一律不算：它们是输入、锁或副作用。
    /// <para>
    /// 已知的保守之处：<c>warm-done.txt</c> 是增量台账，所以「预热跑了一部分就被中止」也会留下内容、
    /// 于是被记成已预热。要把它区开只能拿台账行数去比端口报的管线总数，那是下一轮的事；
    /// 这一版至少堵住了「玩过一局就永久打 warm 标」这条彻底不预热的路径。
    /// </para>
    /// </summary>
    internal static WarmOutput Output(string pipelinesDir, DateTime? sinceUtc)
    {
        if (string.IsNullOrEmpty(pipelinesDir) || !Directory.Exists(pipelinesDir))
            return WarmOutput.None(pipelinesDir);

        if (NonEmpty(Path.Combine(pipelinesDir, DoneFile)))
            return new WarmOutput(true, DoneFile, pipelinesDir);

        if (sinceUtc is { } since)
        {
            try
            {
                var library = new FileInfo(Path.Combine(pipelinesDir, LibraryFile));
                if (library.Exists && library.Length > 0 && library.LastWriteTimeUtc > since)
                    return new WarmOutput(true, LibraryFile, pipelinesDir);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                              or NotSupportedException or PathTooLongException)
            {
                // 读不到就当没有：宁可多跑一次预热，也别凭一个读不出来的时间打 warm 标。
            }
        }

        return WarmOutput.None(pipelinesDir);
    }

    /// <summary>端口可能把东西留在好几个候选目录里：谁先产出就算谁的。</summary>
    internal static WarmOutput Output(IEnumerable<string> pipelinesDirs, DateTime? sinceUtc)
    {
        var candidates = pipelinesDirs as IReadOnlyCollection<string> ?? pipelinesDirs.ToList();
        foreach (string dir in candidates)
        {
            var output = Output(dir, sinceUtc);
            if (output.Produced)
                return output;
        }
        return WarmOutput.None(candidates.Count > 0 ? candidates.First() : string.Empty);
    }

    private static bool NonEmpty(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists && file.Length > 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// 一条预热记录：<c>版本|次数|UTC|索引大小|索引写入ticks[|warm]</c>。
    /// <para>
    /// 老格式是 <c>版本|次数|UTC[|warm]</c>，解出来索引指纹是 <see cref="IndexStamp.Unknown"/>：
    /// 那时打 warm 标用的就是「目录里有非空文件」这条坏判据，所以这种记录一律当没预热过，
    /// 要按磁盘重新记账一次。真预热过的机器上 <c>warm-done.txt</c> 有内容，那一趟立即按证据
    /// 重新打标，不会真去重跑几小时。
    /// </para>
    /// </summary>
    internal readonly record struct WarmRecord(string Version, int Attempts, bool Warmed, IndexStamp Index)
    {
        // 坏串一律当没记过：宁可多试一次，也不要因为一串手改坏的字符把管线预热永久关掉。
        internal static bool TryParse(string? raw, out WarmRecord record)
        {
            record = default;
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            string[] parts = raw.Split('|');
            if (parts.Length < 2)
                return false;

            string version = parts[0].Trim();
            if (version.Length == 0
                || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int attempts))
                return false;

            bool warmed = false;
            var index = IndexStamp.Unknown;
            if (parts.Length >= 5)
            {
                // 新格式：3、4 段是索引指纹，5 段才是 warm。
                IndexStamp.TryParse(parts[3], parts[4], out index);
                warmed = parts.Length >= 6 && string.Equals(parts[5], "warm", StringComparison.OrdinalIgnoreCase);
            }
            else if (parts.Length == 4)
            {
                // 老格式：第 4 段只有 warm。
                warmed = string.Equals(parts[3], "warm", StringComparison.OrdinalIgnoreCase);
            }

            record = new WarmRecord(version, Math.Clamp(attempts, 0, 99), warmed, index);
            return true;
        }

        internal string Encode() => string.Format(CultureInfo.InvariantCulture, "{0}|{1}|{2:o}|{3}|{4}{5}",
            Version, Attempts, DateTime.UtcNow, Index.Size, Index.WriteTicks,
            Warmed ? "|warm" : string.Empty);

        /// <summary>
        /// 「这一版、这本索引」还算预热过吗。索引一变（又玩了一局、解锁了新管线）就得补一次；
        /// 指纹是 <see cref="IndexStamp.Unknown"/>（老格式）时一律不算。
        /// </summary>
        internal bool IsWarmFor(string version, IndexStamp index) =>
            Warmed
            && string.Equals(Version, version, StringComparison.OrdinalIgnoreCase)
            && Index != IndexStamp.Unknown
            && Index == index;
    }
}
