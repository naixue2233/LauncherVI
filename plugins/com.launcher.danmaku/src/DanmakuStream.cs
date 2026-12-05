using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LauncherVI.Plugins;

namespace LauncherV.Danmaku;

/// <summary>
/// 站点弹幕流（SSE）客户端。
///
/// 协议就是站点 <c>/api/danmaku/events</c> 说的那套：<c>id:</c> / <c>event:</c> / <c>data:</c>
/// 行，空行分帧，<c>:</c> 开头是心跳注释。匿名可用（服务端发设备 Cookie），这里不碰身份。
///
/// 三条硬性行为：
/// <list type="number">
/// <item>断流按 2/4/8/16/30 秒退避重连，收到过数据就把退避打回最短；</item>
/// <item>重连带上 <c>Last-Event-ID</c>，站点会给 15 秒的重放窗口，断一次不丢弹幕；</item>
/// <item>窗口最小化时<b>继续读流</b>（这样 TCP 不会僵死、心跳照收），只是不解析成消息 ——
/// 对应网页那边的 <c>document.hidden</c>。</item>
/// </list>
///
/// 任何网络 / 解析错误都在这里吃掉并记日志，绝不往上抛：弹幕挂了顶多没弹幕，
/// 不能把启动器带崩。
/// </summary>
internal sealed class DanmakuStream : IDisposable
{
    private static readonly TimeSpan[] Backoff =
    [
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(4),
        TimeSpan.FromSeconds(8),
        TimeSpan.FromSeconds(16),
        TimeSpan.FromSeconds(30),
    ];

    private readonly IPluginLog _log;
    private readonly IHttpAccess _http;
    private readonly Func<string> _url;
    private readonly CancellationTokenSource _cts = new();

    private Task _loop = Task.CompletedTask;
    private volatile bool _paused;
    private int _received;
    private int _skippedWhilePaused;
    private string? _lastEventId;
    private string _availability = string.Empty;
    private bool _retryHintLogged;
    private bool _disposed;

    internal DanmakuStream(IPluginLog log, IHttpAccess http, Func<string> url)
    {
        _log = log;
        _http = http;
        _url = url;
    }

    /// <summary>一条公开弹幕。在后台线程上触发，订阅方自己投递到 UI 线程。</summary>
    internal event Action<DanmakuMessage>? Received;

    /// <summary>
    /// 一条 <c>event: like</c> 帧（别人点了赞 / 自己的点赞被广播回来）。
    /// 同样在后台线程上触发，字段只有「哪条、现在几个赞」。
    /// </summary>
    internal event Action<DanmakuLikeCount>? LikeReceived;

    internal int ReceivedCount => Volatile.Read(ref _received);

    internal void Start()
    {
        if (_disposed || !_loop.IsCompleted)
            return;
        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    /// <summary>最小化 / 恢复。只影响「要不要解析」，连接不动。</summary>
    internal void SetPaused(bool paused)
    {
        if (_paused == paused)
            return;
        _paused = paused;
        _log.Info(paused
            ? "窗口最小化：暂停解析弹幕，连接保持"
            : $"窗口恢复：继续解析弹幕（期间跳过 {Volatile.Read(ref _skippedWhilePaused)} 条）");
    }

    private async Task RunAsync(CancellationToken token)
    {
        int attempt = 0;
        while (!token.IsCancellationRequested)
        {
            bool gotData = false;
            try
            {
                gotData = await ReadOnceAsync(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                // HttpRequestException / IOException / UriFormatException … 全是「这一轮没成」。
                _log.Warn($"弹幕流中断：{error.GetType().Name} — {error.Message}");
            }

            if (token.IsCancellationRequested)
                break;

            TimeSpan delay = Backoff[Math.Min(attempt, Backoff.Length - 1)];
            attempt = gotData ? 1 : Math.Min(attempt + 1, Backoff.Length - 1);
            _log.Info($"{delay.TotalSeconds:0} 秒后重连弹幕流（第 {attempt} 次）");
            try
            {
                await Task.Delay(delay, token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
        _log.Info($"已断开弹幕流（本次累计收到 {ReceivedCount} 条）");
    }

    /// <summary>连一次、读到断为止。返回值表示这轮有没有真的接到数据。</summary>
    private async Task<bool> ReadOnceAsync(CancellationToken token)
    {
        string url = _url();
        using HttpClient client = _http.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        if (_lastEventId is { Length: > 0 } lastId)
            request.Headers.TryAddWithoutValidation("Last-Event-ID", lastId);

        using HttpResponseMessage response =
            await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);

        if (!response.IsSuccessStatusCode)
        {
            _log.Warn($"弹幕流握手失败：HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
            return false;
        }
        _log.Info($"已连接弹幕流：{url} · HTTP {(int)response.StatusCode} · " +
                  $"{response.Content.Headers.ContentType} · 路由={_http.DescribeRoute()}");

        using Stream body = await response.Content.ReadAsStreamAsync(token);
        using var reader = new StreamReader(body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false,
            bufferSize: 4096, leaveOpen: false);

        var data = new StringBuilder();
        string? eventName = null;
        bool gotData = false;

        while (!token.IsCancellationRequested)
        {
            string? line = await reader.ReadLineAsync(token);
            if (line is null)
            {
                _log.Warn("弹幕流被服务端关闭");
                break;
            }

            if (line.Length == 0)
            {
                if (Dispatch(eventName, data.ToString()))
                    gotData = true;
                eventName = null;
                data.Clear();
                continue;
            }

            // ": keepalive" 心跳，整行忽略。
            if (line[0] == ':')
                continue;

            int colon = line.IndexOf(':');
            string field = colon < 0 ? line : line[..colon];
            string value = colon < 0 ? string.Empty : line[(colon + 1)..];
            if (value.StartsWith(' '))
                value = value[1..];

            switch (field)
            {
                case "event":
                    eventName = value;
                    break;
                case "data":
                    if (data.Length > 0)
                        data.Append('\n');
                    data.Append(value);
                    break;
                case "id":
                    // 断线重放靠它：站点在 Last-Event-ID 上开 15 秒窗口。
                    if (value.Length > 0)
                        _lastEventId = value;
                    break;
                case "retry":
                    // 站点建议 5000ms；本插件用自己的退避表，这里只把建议值记一次，方便对账。
                    if (!_retryHintLogged)
                    {
                        _retryHintLogged = true;
                        _log.Info($"服务端建议重连间隔 {value}ms（插件按 2/4/8/16/30 秒退避）");
                    }
                    break;
            }
        }
        return gotData;
    }

    /// <summary>处理一帧。返回 true 表示这是一条真弹幕（用于判断「这轮接到过数据」）。</summary>
    private bool Dispatch(string? eventName, string payload)
    {
        if (payload.Length == 0)
            return false;

        if (eventName is not null)
        {
            // availability 是实时区总开关，like 交给动作层刷新计数；其余命名事件（mute / remove /
            // community-vote / ai-thinking / word-review）不做：插件不负责管理台那套东西。
            if (eventName == "availability" && payload != _availability)
            {
                _availability = payload;
                _log.Info($"实时区状态：{payload}");
            }
            else if (eventName == "like")
            {
                RaiseLike(payload);
            }
            return false;
        }

        if (_paused)
        {
            Interlocked.Increment(ref _skippedWhilePaused);
            return false;
        }

        if (!DanmakuMessage.TryParse(payload, out DanmakuMessage? message) || message is null)
        {
            _log.Warn("弹幕解析失败，已跳过（字段不认识或不是 JSON）");
            return false;
        }

        int count = Interlocked.Increment(ref _received);
        if (count == 1 || count % 10 == 0)
            _log.Info($"收到 {count} 条弹幕");

        try
        {
            Received?.Invoke(message);
        }
        catch (Exception error)
        {
            // 渲染侧的异常不能顺着读流线程抛，否则连接会被当成"网络错误"重连。
            _log.Error("弹幕投递失败", error);
        }
        return true;
    }

    /// <summary>处理一帧 <c>event: like</c>：站点推的是 <c>{ id, count }</c>。</summary>
    private void RaiseLike(string payload)
    {
        Action<DanmakuLikeCount>? handler = LikeReceived;
        if (handler is null)
            return;

        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;

            string id = root.TryGetProperty("id", out JsonElement idValue) &&
                        idValue.ValueKind == JsonValueKind.String
                ? idValue.GetString() ?? string.Empty
                : string.Empty;
            if (id.Length == 0)
                return;

            int count = root.TryGetProperty("count", out JsonElement countValue) &&
                        countValue.ValueKind == JsonValueKind.Number &&
                        countValue.TryGetInt32(out int parsed)
                ? parsed
                : 0;

            handler(new DanmakuLikeCount(id, Math.Max(0, count)));
        }
        catch (JsonException)
        {
            _log.Warn("点赞帧解析失败，已跳过");
        }
        catch (Exception error)
        {
            // 订阅方抛异常不能顺着读流线程走，否则会被当成网络错误触发重连。
            _log.Error("点赞帧投递失败", error);
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already torn down.
        }
        _cts.Dispose();
    }
}

/// <summary>
/// 一条公开弹幕（SSE 帧、<c>/recent</c>、<c>/history</c>、发送回执都是同一个结构）。
///
/// 画得出来的字段放主构造参数：Id / Text / Nickname / Color / IsGuest。
/// 其余原样收下、不解读，交给动作层和 UI 自己决定要不要用：
/// <list type="bullet">
/// <item><see cref="Kind"/>：空 = 普通弹幕，<c>ai</c> = 哦鲸鲸的回复，<c>moderation</c> = 管理公告；</item>
/// <item><see cref="ReplyTo"/>：这条回复的是哪条（AI 回复靠它挂到你的问题上）；</item>
/// <item><see cref="Admin"/> / <see cref="Staff"/> / <see cref="Member"/> / <see cref="Sponsor"/>：身份标记；</item>
/// <item><see cref="Uid"/>：站点账号 id（哦鲸鲸固定 0，游客没有这个字段）；</item>
/// <item><see cref="Mentions"/> / <see cref="Likes"/> / <see cref="CreatedAt"/>：@ 关系、赞数、时间戳。</item>
/// </list>
///
/// <b>为什么保留而不是丢弃</b>：站点改一个字段我们最多少画一点装饰，但如果连"这是 AI 回复"
/// 都解析不出来，UI 就永远分不出它和普通弹幕。
/// </summary>
internal sealed record DanmakuMessage(
    string Id,
    string Text,
    string Nickname,
    string Color,
    bool IsGuest)
{
    private const int MaxTextLength = 200;
    private const int MaxNicknameLength = 24;
    private const int MaxMentions = 5;

    private const string AiKind = "ai";
    private const string ModerationKind = "moderation";
    private const string AiColor = "ai-blue";

    /// <summary>站点消息类型：空 = 普通弹幕，<c>ai</c> = 哦鲸鲸，<c>moderation</c> = 管理公告。</summary>
    internal string Kind { get; init; } = string.Empty;

    /// <summary>被回复那条的 id（<c>kind:"ai"</c> 的消息一定带它）。</summary>
    internal string ReplyTo { get; init; } = string.Empty;

    /// <summary>站点账号 id；没这个字段时是 -1（游客）。哦鲸鲸固定 0。</summary>
    internal int Uid { get; init; } = -1;

    internal bool Admin { get; init; }

    /// <summary>staff 的值（<c>owner</c> / <c>admin</c> / <c>moderator</c>），不是标记时为空。</summary>
    internal string Staff { get; init; } = string.Empty;

    internal bool Member { get; init; }

    internal bool Sponsor { get; init; }

    /// <summary>服务器给的赞数；没有这个字段就是 0。</summary>
    internal int Likes { get; init; }

    /// <summary>被 @ 的人的 uid（站点在消息里放的是 <c>{uid,name}</c> 对象，这里只留 uid）。</summary>
    internal IReadOnlyList<int> Mentions { get; init; } = [];

    /// <summary>发布时间（ISO 8601 字符串，站点原样给的）。</summary>
    internal string CreatedAt { get; init; } = string.Empty;

    /// <summary>这是一条 AI 回复吗（宽松）：站点用 <c>kind:"ai"</c> 记号鲸鲸。</summary>
    internal bool IsAi => string.Equals(Kind, AiKind, StringComparison.Ordinal);

    /// <summary>这是一条管理公告吗。</summary>
    internal bool IsModeration => string.Equals(Kind, ModerationKind, StringComparison.Ordinal);

    /// <summary>
    /// 「这是哦鲸鲸在回复某条弹幕」的判定，逐条对照站点 <c>isBotReply()</c>：
    /// <c>kind === 'ai'</c> 且 <c>uid === 0</c> 且昵称是哦鲸鲸（简繁两体）且颜色 <c>ai-blue</c>
    /// 且 <c>replyTo</c> 是字符串。比只认 <see cref="IsAi"/> 严一格 —— 只认 kind 会把
    /// 「管理员伪造一个 kind:ai」也当成机器人，认全五个字段不会。
    /// </summary>
    internal bool IsAiReply =>
        IsAi && Uid == 0 && ReplyTo.Length > 0 &&
        string.Equals(Color, AiColor, StringComparison.Ordinal) &&
        (Nickname == "哦鲸鲸" || Nickname == "哦鯨鯨");

    /// <summary>
    /// 宽容解析：只认字符串 / 数字两种形态，正文缺失就整条丢掉（记日志由调用方做）。
    /// 身份与类型字段只做「认得出来就留」，认不出来就是默认值，绝不因此丢消息。
    /// </summary>
    internal static bool TryParse(string json, out DanmakuMessage? message)
    {
        message = null;
        if (json.Length is 0 or > 8192)
            return false;

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            JsonElement root = document.RootElement;

            string text = ReadString(root, "text").Trim();
            if (text.Length == 0)
                return false;
            if (text.Length > MaxTextLength)
                text = text[..MaxTextLength];

            string nickname = ReadString(root, "nickname").Trim();
            if (nickname.Length > MaxNicknameLength)
                nickname = nickname[..MaxNicknameLength];

            string id = ReadId(root);
            if (id.Length == 0)
                id = Guid.NewGuid().ToString("N");

            string kind = ReadString(root, "kind");
            bool member = ReadFlag(root, "member");
            bool admin = ReadFlag(root, "admin");
            // 站点的 staff 是**字符串角色**（owner / admin / moderator），不是布尔。
            // 以前先按布尔读，读成功就把角色吞成占位串 "staff"，颜色只能靠兜底。
            string staff = ReadString(root, "staff");
            if (staff.Length == 0 && ReadFlag(root, "staff"))
                staff = "staff";
            bool sponsor = ReadFlag(root, "sponsor");

            // AI 回复和系统公告不是"游客"：把游客显示关掉时，它们不该跟着消失。
            bool guest = !member && !admin && staff.Length == 0 && !sponsor && kind.Length == 0;

            message = new DanmakuMessage(id, text, nickname, ReadString(root, "color"), IsGuest: guest)
            {
                Kind = kind,
                ReplyTo = ReadString(root, "replyTo"),
                Uid = ReadInt(root, "uid", -1),
                Admin = admin,
                Staff = staff,
                Member = member,
                Sponsor = sponsor,
                Likes = ReadInt(root, "likes", 0),
                Mentions = ReadMentions(root),
                CreatedAt = ReadString(root, "createdAt"),
            };
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static string ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static int ReadInt(JsonElement root, string name, int fallback)
    {
        if (!root.TryGetProperty(name, out JsonElement value))
            return fallback;
        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out int number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out int parsed) => parsed,
            _ => fallback,
        };
    }

    /// <summary>@ 关系：站点发 <c>[{uid,name}]</c>，发送请求收 <c>[uid]</c>，两种都认。</summary>
    private static IReadOnlyList<int> ReadMentions(JsonElement root)
    {
        if (!root.TryGetProperty("mentions", out JsonElement value) || value.ValueKind != JsonValueKind.Array)
            return [];

        var uids = new List<int>();
        foreach (JsonElement entry in value.EnumerateArray())
        {
            if (entry.ValueKind == JsonValueKind.Number && entry.TryGetInt32(out int plain))
                uids.Add(plain);
            else if (entry.ValueKind == JsonValueKind.Object &&
                     entry.TryGetProperty("uid", out JsonElement nested) &&
                     nested.ValueKind == JsonValueKind.Number && nested.TryGetInt32(out int uid))
                uids.Add(uid);

            if (uids.Count >= MaxMentions)
                break;
        }
        return uids;
    }

    private static bool ReadFlag(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement value))
            return false;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.String => value.GetString() is { Length: > 0 } text
                                    && !string.Equals(text, "false", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    private static string ReadId(JsonElement root)
    {
        if (!root.TryGetProperty("id", out JsonElement value))
            return string.Empty;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Number => value.GetRawText(),
            _ => string.Empty,
        };
    }

    public override string ToString() =>
        string.Format(CultureInfo.InvariantCulture, "{0}（{1}）", Text,
            IsAiReply ? "AI 回复" : IsGuest ? "游客" : "成员");
}

/// <summary>
/// 一帧 <c>event: like</c>：哪条弹幕、当前赞数。站点只广播"变大了的那个值"，
/// 调用方自己决定要不要接受（站点前端的规则是：比本地大才接受）。
/// </summary>
internal sealed record DanmakuLikeCount(string MessageId, int Count);


