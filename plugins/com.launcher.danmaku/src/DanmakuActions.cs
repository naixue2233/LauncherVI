using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LauncherVI.Plugins;

namespace LauncherV.Danmaku;

/// <summary>
/// 弹幕的<b>动作层</b>：点赞 / 发送 / 历史 / @ 补全 / 哦鲸鲸。
///
/// 这里只做「网络 + 命令」，一行渲染代码都没有 —— 画布拿到的是结果对象，爱怎么画怎么画。
/// 五条硬性行为：
/// <list type="number">
/// <item>所有请求都走宿主的 <see cref="IHttpAccess"/>（跟着玩家的代理设置走），不自己 new HttpClient；</item>
/// <item>点赞的 <c>clientId</c> 是 32 位十六进制，生成一次写进插件设置，跨会话不变；</item>
/// <item>点赞本地节流：1000ms 内最多 30 次（站点自己也是这个窗口），超出就排队等，等不到才报「本地节流」；</item>
/// <item>发送默认关闭（<c>allowSend=false</c>），关着时这条路直接返回「未启用」，一个请求都不发；
///       发送前只记 host / 长度 / 有没有 @，<b>不记正文</b>；</item>
/// <item>任何网络或解析错误都在这里吃掉、变成结果对象里的一个枚举值，绝不往上抛。</item>
/// </list>
///
/// 失败一律给可分辨的结果（已过期 / 已点过 / 限流 / 被禁言 / nonce 失效 / 游客配额用完），
/// 不是一句「失败」。
/// </summary>
internal sealed class DanmakuActions : IDisposable
{
    /// <summary>哦鲸鲸的固定 uid（站点 <c>_danmaku-inspection.js</c> 写死的 0）。</summary>
    internal const int BotUid = 0;

    /// <summary>设置项：允许发送。默认 false —— 没显式打开就不发。</summary>
    internal const string SendSettingKey = "allowSend";

    /// <summary>设置项：点赞用的客户端标识（32 位十六进制）。</summary>
    internal const string ClientIdSettingKey = "reactionClientId";

    /// <summary>历史接口的硬上限（站点 <c>MAX_ARCHIVE = 50</c>，没有分页参数）。</summary>
    internal const int MaxHistory = 50;

    /// <summary>最近接口的硬上限（站点 <c>MAX_HISTORY = 640</c>）。</summary>
    internal const int MaxRecent = 640;

    private const int LikeWindowMs = 1000;
    private const int LikeWindowLimit = 30;
    private const int LikeMaxWaitMs = 3000;
    private const int MentionDebounceMs = 250;
    private const int MentionQueryLimit = 48;
    private const int MentionCacheEntries = 32;
    private const int MaxTextCodepoints = 60;
    private const int MaxResponseBytes = 512 * 1024;

    /// <summary>流地址坏掉时的兜底（与 <see cref="DanmakuSettings.DefaultStreamUrl"/> 同一个 host）。</summary>
    private const string FallbackBaseUrl = "https://vi.ramirinko.top/api/danmaku";

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MentionCacheLifetime = TimeSpan.FromSeconds(60);

    private readonly IPluginLog _log;
    private readonly IHttpAccess _http;
    private readonly IPluginSettings _store;
    private readonly Func<string> _streamUrl;
    private readonly object _gate = new();
    private readonly Queue<long> _likeStamps = new();
    private readonly HashSet<string> _likedIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MentionCacheEntry> _mentionCache = new(StringComparer.Ordinal);

    private string? _clientId;
    private int _mentionGeneration;
    private volatile bool _disposed;

    internal DanmakuActions(IPluginLog log, IHttpAccess http, IPluginSettings store, Func<string> streamUrl)
    {
        _log = log;
        _http = http;
        _store = store;
        _streamUrl = streamUrl;
    }

    /// <summary>
    /// 点赞用的客户端标识：32 位小写十六进制。第一次用的时候随机生成（加密 RNG）并立刻落盘，
    /// 之后一直读同一个值 —— 变了就等于换了一个人，服务端会当成重复点赞重新计数。
    /// </summary>
    internal string ClientId
    {
        get
        {
            lock (_gate)
            {
                return _clientId ??= LoadOrCreateClientId();
            }
        }
    }

    /// <summary>发送开关。每次现读设置，玩家在菜单里一开就生效，不用重启插件。</summary>
    internal bool SendEnabled => _store.GetFlag(SendSettingKey, false);

    /// <summary>动作接口的根地址，由弹幕流地址推出来（换镜像就跟着换）。</summary>
    internal string BaseUrl => ResolveBaseUrl(_streamUrl());

    // ---------------------------------------------------------------- 点赞

    /// <summary>
    /// 给一条弹幕点赞。站点对同一个 clientId 是幂等的（重复点返回当前计数），
    /// 所以「已点过」只能靠本地记账区分，这里用 <see cref="_likedIds"/> 记这一次会话点过的 id。
    /// </summary>
    internal async Task<DanmakuLikeResult> LikeAsync(string messageId, CancellationToken cancel = default)
    {
        if (!Guid.TryParseExact(messageId, "D", out _))
            return new DanmakuLikeResult(DanmakuLikeOutcome.Invalid, 0, 0, "弹幕编号不是 UUID");

        bool seen;
        lock (_gate)
            seen = _likedIds.Contains(messageId);

        if (!await WaitForLikeSlotAsync(cancel).ConfigureAwait(false))
            return new DanmakuLikeResult(DanmakuLikeOutcome.ThrottledLocally, 0, 1,
                $"本地节流：{LikeWindowMs}ms 内已点 {LikeWindowLimit} 次");

        string payload = WriteJson(writer =>
        {
            writer.WriteString("id", messageId);
            writer.WriteString("clientId", ClientId);
        });

        HttpReply reply = await CallAsync(HttpMethod.Post, BaseUrl + "/like", payload, cancel)
            .ConfigureAwait(false);
        if (!reply.Reached)
            return new DanmakuLikeResult(DanmakuLikeOutcome.Offline, 0, 0, reply.Failure);

        switch (reply.Status)
        {
            case 200:
            {
                int count = ReadInt(reply.Body, "count", 0);
                lock (_gate)
                {
                    // 只用来区分「这次点上的」和「本机点过的」，别让它无限长。
                    if (_likedIds.Count > 2000)
                        _likedIds.Clear();
                    _likedIds.Add(messageId);
                }
                return seen
                    ? new DanmakuLikeResult(DanmakuLikeOutcome.AlreadyLiked, count, 0, "本机已经点过（服务端幂等）")
                    : new DanmakuLikeResult(DanmakuLikeOutcome.Liked, count, 0, "已点赞");
            }
            case 404:
                return new DanmakuLikeResult(DanmakuLikeOutcome.Expired, 0, 0,
                    ErrorText(reply.Body, "这条弹幕已过期或已下架"));
            case 403:
                return new DanmakuLikeResult(DanmakuLikeOutcome.Blocked, 0, 0,
                    ErrorText(reply.Body, "这条弹幕不能点赞（系统消息）"));
            case 400:
                return new DanmakuLikeResult(DanmakuLikeOutcome.Invalid, 0, 0,
                    ErrorText(reply.Body, "点赞请求格式有误"));
            case 429:
                return new DanmakuLikeResult(DanmakuLikeOutcome.RateLimited, 0,
                    reply.RetryAfterSeconds > 0 ? reply.RetryAfterSeconds : 1,
                    ErrorText(reply.Body, "点赞太快，稍后再试"));
            default:
                return new DanmakuLikeResult(DanmakuLikeOutcome.Unavailable, 0, 0,
                    $"{ErrorText(reply.Body, "点赞暂时不可用")}（HTTP {reply.Status}）");
        }
    }

    /// <summary>
    /// 滑动窗口：窗口内不到 30 次就拿一个名额；满了就等到最早那次滑出去（最多等 3 秒）。
    /// 排队而不是直接失败 —— 连点一串不该表现成"出错"。
    /// </summary>
    private async Task<bool> WaitForLikeSlotAsync(CancellationToken cancel)
    {
        long deadline = Environment.TickCount64 + LikeMaxWaitMs;
        while (true)
        {
            int waitMs;
            lock (_gate)
            {
                long now = Environment.TickCount64;
                while (_likeStamps.Count > 0 && now - _likeStamps.Peek() >= LikeWindowMs)
                    _likeStamps.Dequeue();

                if (_likeStamps.Count < LikeWindowLimit)
                {
                    _likeStamps.Enqueue(now);
                    return true;
                }

                waitMs = (int)Math.Clamp(LikeWindowMs - (now - _likeStamps.Peek()), 1, LikeWindowMs);
            }

            if (Environment.TickCount64 + waitMs > deadline)
                return false;

            try
            {
                await Task.Delay(waitMs, cancel).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }
    }

    // ---------------------------------------------------------------- 发送

    /// <summary>
    /// 发一条弹幕：<c>GET /nonce</c> → <c>POST /api/danmaku</c>。
    ///
    /// <para><b>默认关闭</b>：<see cref="SendEnabled"/> 为 false（设置里没开 <c>allowSend</c>）时
    /// 直接返回 <see cref="DanmakuSendOutcome.Disabled"/>，一个字节都不发出去。</para>
    ///
    /// <para>409 <c>stale_request</c> 会重新取 nonce 再试<b>一次</b>（nonce 是一次性的，重放必失败）；
    /// 其它 409（@ 对象不可用 / 引用的弹幕没了）不重试，各自给结果。</para>
    ///
    /// <para>202 表示含链接要人工/模型复核：把 <see cref="DanmakuSendResult.ReviewToken"/> 交给
    /// <see cref="GetReviewAsync"/> 轮询，超时由调用方定。</para>
    /// </summary>
    internal async Task<DanmakuSendResult> SendAsync(
        string text,
        IReadOnlyList<int>? mentions = null,
        string? replyTo = null,
        CancellationToken cancel = default)
    {
        if (!SendEnabled)
        {
            _log.Warn($"发送弹幕被拦下：设置里 {SendSettingKey} 没有打开（默认关闭）");
            return Failure(DanmakuSendOutcome.Disabled, "发送未启用（设置 → 插件 → 弹幕 → 允许发送）");
        }

        string body = (text ?? string.Empty).Trim();
        int length = body.EnumerateRunes().Count();
        if (length == 0)
            return Failure(DanmakuSendOutcome.Rejected, "正文为空", "empty_text");
        if (length > MaxTextCodepoints)
            return Failure(DanmakuSendOutcome.Rejected, $"正文最多 {MaxTextCodepoints} 个码位（当前 {length}）", "text_too_long");
        if (replyTo is { Length: > 0 } quote && !Guid.TryParseExact(quote, "D", out _))
            return Failure(DanmakuSendOutcome.Rejected, "引用的弹幕编号不是 UUID", "reply_invalid");

        string baseUrl = BaseUrl;
        // 只记"发到哪、多长、带没带 @"，正文永远不进日志。
        _log.Info(string.Format(CultureInfo.InvariantCulture,
            "准备发送弹幕：{0} · 长度 {1} 字{2}{3} · 路由={4}",
            HostOf(baseUrl), length,
            mentions is { Count: > 0 } ? $" · @{mentions.Count} 人" : string.Empty,
            replyTo is { Length: > 0 } ? " · 引用 1 条" : string.Empty,
            _http.DescribeRoute()));

        bool retried = false;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            HttpReply nonceReply = await CallAsync(HttpMethod.Get, baseUrl + "/nonce", null, cancel)
                .ConfigureAwait(false);
            if (!nonceReply.Reached)
                return Failure(DanmakuSendOutcome.Offline, nonceReply.Failure) with { Retried = retried };
            if (nonceReply.Status != 200)
                return Failure(DanmakuSendOutcome.Unavailable, $"取 nonce 失败：HTTP {nonceReply.Status}", "nonce_failed")
                    with { Retried = retried };

            string nonce = ReadString(nonceReply.Body, "nonce");
            if (!IsLowerHex(nonce, 48))
                return Failure(DanmakuSendOutcome.Unavailable, "nonce 结构不认识（不是 48 位十六进制）", "nonce_invalid")
                    with { Retried = retried };

            string payload = WriteJson(writer =>
            {
                writer.WriteString("text", body);
                writer.WriteString("nonce", nonce);
                if (mentions is { Count: > 0 })
                {
                    writer.WriteStartArray("mentions");
                    foreach (int uid in mentions)
                        writer.WriteNumberValue(uid);
                    writer.WriteEndArray();
                }
                if (replyTo is { Length: > 0 })
                    writer.WriteString("replyTo", replyTo);
            });

            HttpReply reply = await CallAsync(HttpMethod.Post, baseUrl, payload, cancel).ConfigureAwait(false);
            if (!reply.Reached)
                return Failure(DanmakuSendOutcome.Offline, reply.Failure) with { Retried = retried };

            if (reply.Status == 409 && ReadString(reply.Body, "code") == "stale_request" && attempt == 0)
            {
                retried = true;
                _log.Info("发送被判定为 stale_request：重新取 nonce 再试一次");
                continue;
            }

            return InterpretSend(reply) with { Retried = retried };
        }

        return Failure(DanmakuSendOutcome.StaleRequest, "nonce 连续失效（重试一次仍然失败）", "stale_request")
            with { Retried = true };
    }

    /// <summary>
    /// 问哦鲸鲸：就是带 <c>mentions:[0]</c> 的发送（站点也接受正文里手打 <c>@哦鲸鲸</c>）。
    /// 回复不占这条消息，而是另来一条 <c>kind:"ai"</c> 的弹幕，用 <see cref="DanmakuMessage.IsAiReply"/> 认。
    /// 游客每天只有 1 次：配额用完返回 <see cref="DanmakuSendOutcome.GuestBotUsed"/>。
    /// </summary>
    internal Task<DanmakuSendResult> AskBotAsync(string question, string? replyTo = null,
        CancellationToken cancel = default) =>
        SendAsync(question, [BotUid], replyTo, cancel);

    /// <summary>轮询链接复核（<c>POST /api/danmaku/review {token}</c>）。202 之后调它。</summary>
    internal async Task<DanmakuReviewResult> GetReviewAsync(string reviewToken, CancellationToken cancel = default)
    {
        if (!IsLowerHex(reviewToken, 48))
            return new DanmakuReviewResult(false, string.Empty, null, "token_invalid", 0,
                "复核编号不是 48 位十六进制");

        string payload = WriteJson(writer => writer.WriteString("token", reviewToken));
        HttpReply reply = await CallAsync(HttpMethod.Post, BaseUrl + "/review", payload, cancel)
            .ConfigureAwait(false);
        if (!reply.Reached)
            return new DanmakuReviewResult(false, string.Empty, null, string.Empty, 0, reply.Failure);
        if (reply.Status != 200)
            return new DanmakuReviewResult(false, string.Empty, null, string.Empty, 0, $"HTTP {reply.Status}");

        string state = ReadString(reply.Body, "state");
        string code = ReadString(reply.Body, "code");
        int retryAfter = ReadInt(reply.Body, "retryAfter", 0);
        DanmakuMessage? message = TryReadMessage(reply.Body, "message");
        return new DanmakuReviewResult(state.Length > 0, state, message, code, retryAfter, string.Empty);
    }

    private DanmakuSendResult InterpretSend(HttpReply reply)
    {
        string code = ReadString(reply.Body, "code");
        switch (reply.Status)
        {
            case 201:
            {
                DanmakuMessage? message = TryReadMessage(reply.Body, string.Empty);
                if (message is null)
                    return Failure(DanmakuSendOutcome.Rejected, "服务端说发布成功，但消息结构不认识", "unknown_message");

                string botStatus = ReadString(reply.Body, "botReply", "status");
                if (botStatus.Length > 0)
                    _log.Info($"哦鲸鲸：{botStatus}" + (botStatus == "cooldown"
                        ? $"（{ReadInt(reply.Body, "botReply", "retryAfter", 0)} 秒后可再问）"
                        : string.Empty));

                return new DanmakuSendResult(DanmakuSendOutcome.Sent, "已发布")
                {
                    Message = message,
                    CooldownSeconds = reply.CooldownSeconds,
                    BotReplyStatus = botStatus,
                };
            }
            case 202:
                return new DanmakuSendResult(DanmakuSendOutcome.PendingReview, "正文含链接，正在复核")
                {
                    ReviewToken = ReadString(reply.Body, "token"),
                    CooldownSeconds = reply.CooldownSeconds,
                };
            case 400:
                return Failure(DanmakuSendOutcome.Rejected, ErrorText(reply.Body, "发送请求有误"),
                    code.Length > 0 ? code : "invalid_request");
            case 403:
                return code == "muted"
                    ? Failure(DanmakuSendOutcome.Muted, ErrorText(reply.Body, "已被禁言"), code)
                    : Failure(DanmakuSendOutcome.Rejected, ErrorText(reply.Body, "这条弹幕不让发"), code);
            case 409:
                return code switch
                {
                    "stale_request" => Failure(DanmakuSendOutcome.StaleRequest,
                        ErrorText(reply.Body, "弹幕请求已失效"), code),
                    "mention_unavailable" => Failure(DanmakuSendOutcome.MentionUnavailable,
                        ErrorText(reply.Body, "@ 的对象已不可用"), code),
                    "reply_unavailable" => Failure(DanmakuSendOutcome.ReplyUnavailable,
                        ErrorText(reply.Body, "引用的弹幕已不可用"), code),
                    _ => Failure(DanmakuSendOutcome.Rejected, ErrorText(reply.Body, "发送被拒绝"), code),
                };
            case 422:
                return Failure(DanmakuSendOutcome.Rejected, ErrorText(reply.Body, "内容被拦下（屏蔽词或离线镜像）"),
                    code.Length > 0 ? code : "blocked");
            case 429:
                return code == "guest_bot_daily_limit"
                    ? Failure(DanmakuSendOutcome.GuestBotUsed,
                        ErrorText(reply.Body, "游客每天只能 @ 哦鲸鲸 一次"), code, reply.RetryAfterSeconds)
                    : Failure(DanmakuSendOutcome.RateLimited,
                        ErrorText(reply.Body, "发得太快（站点限 2 条/分钟）"), code, reply.RetryAfterSeconds);
            case 503:
                return Failure(DanmakuSendOutcome.Unavailable, ErrorText(reply.Body, "服务暂时不可用"), code);
            default:
                return Failure(DanmakuSendOutcome.Rejected,
                    $"{ErrorText(reply.Body, "发送失败")}（HTTP {reply.Status}）", code);
        }
    }

    // ---------------------------------------------------------------- 历史

    /// <summary>
    /// 归档历史：站点最近 50 条、按时间倒序、没有分页。返回的也是倒序（新的在前），
    /// <paramref name="limit"/> 只用来少要一点，夹在 1–50。
    /// </summary>
    internal Task<DanmakuHistoryResult> GetHistoryAsync(int limit = MaxHistory, CancellationToken cancel = default) =>
        FetchHistoryAsync("history", limit, MaxHistory, newestFirstAlready: true, cancel);

    /// <summary>
    /// 最近 5 分钟的实时区（站点上限 640 条，按时间正序返回）。这里统一翻成<b>新的在前</b>，
    /// 免得 UI 两处各排一遍。
    /// </summary>
    internal Task<DanmakuHistoryResult> GetRecentAsync(int limit = 120, CancellationToken cancel = default) =>
        FetchHistoryAsync("recent", limit, MaxRecent, newestFirstAlready: false, cancel);

    private async Task<DanmakuHistoryResult> FetchHistoryAsync(string endpoint, int limit, int cap,
        bool newestFirstAlready, CancellationToken cancel)
    {
        int take = limit <= 0 ? cap : Math.Min(limit, cap);
        HttpReply reply = await CallAsync(HttpMethod.Get, $"{BaseUrl}/{endpoint}", null, cancel)
            .ConfigureAwait(false);
        if (!reply.Reached)
            return new DanmakuHistoryResult(false, [], false, reply.Failure);
        if (reply.Status != 200)
            return new DanmakuHistoryResult(false, [], false,
                $"{ErrorText(reply.Body, "取历史失败")}（HTTP {reply.Status}）");

        if (!TryReadMessages(reply.Body, take, out List<DanmakuMessage> messages, out bool partial))
            return new DanmakuHistoryResult(false, [], false, "响应结构不认识（没有 messages 数组）");

        if (!newestFirstAlready)
            messages.Reverse();

        _log.Info($"{endpoint}：{messages.Count} 条（partial={partial.ToString().ToLowerInvariant()}）");
        return new DanmakuHistoryResult(true, messages, partial, string.Empty);
    }

    private static bool TryReadMessages(string json, int take, out List<DanmakuMessage> messages, out bool partial)
    {
        messages = [];
        partial = false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;
            if (!root.TryGetProperty("messages", out JsonElement array) || array.ValueKind != JsonValueKind.Array)
                return false;

            partial = root.TryGetProperty("partial", out JsonElement flag) && flag.ValueKind == JsonValueKind.True;

            foreach (JsonElement entry in array.EnumerateArray())
            {
                if (messages.Count >= take)
                    break;
                if (DanmakuMessage.TryParse(entry.GetRawText(), out DanmakuMessage? message) && message is not null)
                    messages.Add(message);
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- @ 补全

    /// <summary>
    /// @ 补全：<c>GET /api/danmaku/mentions?q=</c>。
    ///
    /// <para>250ms 去抖 + 60 秒结果缓存：每敲一个字母都调它没问题，只有最后一次会真的发请求；
    /// 被后一次顶掉的那次返回 <see cref="DanmakuMentionsOutcome.Superseded"/>（UI 直接忽略即可）。</para>
    ///
    /// <para>返回里 <see cref="DanmakuMention.IsBot"/> 为真的那条就是哦鲸鲸（uid 0），
    /// 选中它 = 发送时带 <see cref="BotUid"/>。空输入不发请求。</para>
    /// </summary>
    internal async Task<DanmakuMentionsResult> SearchMentionsAsync(string query, CancellationToken cancel = default)
    {
        string q = (query ?? string.Empty).Trim();
        if (q.Length == 0)
            return new DanmakuMentionsResult(DanmakuMentionsOutcome.Ok, [], string.Empty);
        if (q.Length > MentionQueryLimit)
            return new DanmakuMentionsResult(DanmakuMentionsOutcome.Ok, [],
                $"查询超过 {MentionQueryLimit} 字，站点只会返回空");

        if (TryGetCachedMentions(q, out DanmakuMentionsResult? cached) && cached is not null)
            return cached;

        int generation = Interlocked.Increment(ref _mentionGeneration);
        try
        {
            await Task.Delay(MentionDebounceMs, cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new DanmakuMentionsResult(DanmakuMentionsOutcome.Superseded, [], "已取消");
        }

        if (Volatile.Read(ref _mentionGeneration) != generation)
            return new DanmakuMentionsResult(DanmakuMentionsOutcome.Superseded, [], "被更新的一次输入取代");

        HttpReply reply = await CallAsync(HttpMethod.Get,
                $"{BaseUrl}/mentions?q={Uri.EscapeDataString(q)}", null, cancel)
            .ConfigureAwait(false);
        if (!reply.Reached)
            return new DanmakuMentionsResult(DanmakuMentionsOutcome.Offline, [], reply.Failure);
        if (reply.Status != 200)
            return new DanmakuMentionsResult(DanmakuMentionsOutcome.Unavailable, [],
                $"{ErrorText(reply.Body, "提及候选暂时不可用")}（HTTP {reply.Status}）");
        if (!TryReadMentions(reply.Body, out List<DanmakuMention> entries))
            return new DanmakuMentionsResult(DanmakuMentionsOutcome.Unavailable, [], "响应结构不认识（没有 entries 数组）");

        var result = new DanmakuMentionsResult(DanmakuMentionsOutcome.Ok, entries, string.Empty);
        StoreCachedMentions(q, result);
        return result;
    }

    private static bool TryReadMentions(string json, out List<DanmakuMention> entries)
    {
        entries = [];
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            if (!document.RootElement.TryGetProperty("entries", out JsonElement array) ||
                array.ValueKind != JsonValueKind.Array)
                return false;

            foreach (JsonElement entry in array.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    continue;
                int uid = ReadInt(entry, "uid", -1);
                string nickname = ReadString(entry, "nickname");
                if (uid < 0 || nickname.Length == 0)
                    continue;
                entries.Add(new DanmakuMention(
                    uid,
                    nickname,
                    ReadString(entry, "type"),
                    entry.TryGetProperty("online", out JsonElement online) && online.ValueKind == JsonValueKind.True,
                    ReadString(entry, "unavailableReason")));
            }
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private bool TryGetCachedMentions(string query, out DanmakuMentionsResult? result)
    {
        lock (_gate)
        {
            if (_mentionCache.TryGetValue(query, out MentionCacheEntry entry))
            {
                if (Environment.TickCount64 < entry.ExpiresAt)
                {
                    result = entry.Result;
                    return true;
                }
                _mentionCache.Remove(query);
            }
        }
        result = null;
        return false;
    }

    private void StoreCachedMentions(string query, DanmakuMentionsResult result)
    {
        lock (_gate)
        {
            if (_mentionCache.Count >= MentionCacheEntries)
                _mentionCache.Clear();
            _mentionCache[query] = new MentionCacheEntry(result,
                Environment.TickCount64 + (long)MentionCacheLifetime.TotalMilliseconds);
        }
    }

    // ---------------------------------------------------------------- HTTP

    private async Task<HttpReply> CallAsync(HttpMethod method, string url, string? json, CancellationToken cancel)
    {
        if (_disposed)
            return new HttpReply(0, string.Empty, 0, 0, "动作层已关闭");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(RequestTimeout);

        try
        {
            using HttpClient client = _http.CreateClient();
            using var request = new HttpRequestMessage(method, url);
            if (json is not null)
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");

            using HttpResponseMessage response = await client
                .SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token)
                .ConfigureAwait(false);

            long? declared = response.Content.Headers.ContentLength;
            if (declared is > MaxResponseBytes)
                return new HttpReply((int)response.StatusCode, string.Empty, 0, 0, "响应过大，已丢弃");

            string body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (body.Length > MaxResponseBytes)
                return new HttpReply((int)response.StatusCode, string.Empty, 0, 0, "响应过大，已丢弃");

            return new HttpReply((int)response.StatusCode, body,
                ReadRetryAfter(response), ReadCooldown(response), string.Empty);
        }
        catch (OperationCanceledException)
        {
            return new HttpReply(0, string.Empty, 0, 0,
                cancel.IsCancellationRequested ? "已取消" : $"请求超时（{RequestTimeout.TotalSeconds:0} 秒）");
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidOperationException
                                          or UriFormatException or NotSupportedException)
        {
            return new HttpReply(0, string.Empty, 0, 0, $"{error.GetType().Name}：{error.Message}");
        }
    }

    private static int ReadRetryAfter(HttpResponseMessage response)
    {
        RetryConditionHeaderValue? hint = response.Headers.RetryAfter;
        if (hint?.Delta is { } delta)
            return (int)Math.Clamp(delta.TotalSeconds, 0, 3600);
        if (hint?.Date is { } date)
            return (int)Math.Clamp((date - DateTimeOffset.UtcNow).TotalSeconds, 0, 3600);
        return 0;
    }

    private static int ReadCooldown(HttpResponseMessage response) =>
        response.Headers.TryGetValues("X-Danmaku-Cooldown", out IEnumerable<string>? values)
            ? int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
                ? Math.Clamp(value, 0, 300)
                : 0
            : 0;

    // ---------------------------------------------------------------- 小工具

    private string LoadOrCreateClientId()
    {
        string stored = _store.Get(ClientIdSettingKey, string.Empty).Trim().ToLowerInvariant();
        if (IsLowerHex(stored, 32))
            return stored;

        string created = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _store.Set(ClientIdSettingKey, created);
        _store.Save();   // 立刻落盘：下个会话还是同一个身份，别让点赞数每次重新开始
        _log.Info("已生成点赞用的 clientId（32 位十六进制，已写进插件设置）");
        return created;
    }

    /// <summary>弹幕流地址 → 接口根地址：<c>https://host/api/danmaku/events</c> → <c>https://host/api/danmaku</c>。</summary>
    private static string ResolveBaseUrl(string streamUrl)
    {
        if (!Uri.TryCreate(streamUrl, UriKind.Absolute, out Uri? parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttps && parsed.Scheme != Uri.UriSchemeHttp))
            return FallbackBaseUrl;

        string path = parsed.AbsolutePath;
        int cut = path.IndexOf("/events", StringComparison.OrdinalIgnoreCase);
        if (cut > 0)
            path = path[..cut];
        else
        {
            cut = path.IndexOf("/api/danmaku", StringComparison.OrdinalIgnoreCase);
            path = cut >= 0 ? path[..(cut + "/api/danmaku".Length)] : "/api/danmaku";
        }

        string trimmed = path.TrimEnd('/');
        return parsed.GetLeftPart(UriPartial.Authority) + (trimmed.Length > 0 ? trimmed : "/api/danmaku");
    }

    private static string HostOf(string baseUrl) =>
        Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? parsed) ? parsed.Host : baseUrl;

    private static bool IsLowerHex(string value, int length)
    {
        if (value.Length != length)
            return false;
        foreach (char c in value)
        {
            if (c is (>= '0' and <= '9') or (>= 'a' and <= 'f'))
                continue;
            return false;
        }
        return true;
    }

    private static string WriteJson(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static string ReadString(string json, string name)
    {
        string? value = TryReadProperty(json, name, out JsonElement element) && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;
        return value ?? string.Empty;
    }

    private static string ReadString(string json, string parent, string name)
    {
        if (!TryReadProperty(json, parent, out JsonElement root) || root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.String)
            return string.Empty;
        return value.GetString() ?? string.Empty;
    }

    private static int ReadInt(string json, string name, int fallback) =>
        TryReadProperty(json, name, out JsonElement element) && element.ValueKind == JsonValueKind.Number &&
        element.TryGetInt32(out int value)
            ? value
            : fallback;

    private static int ReadInt(string json, string parent, string name, int fallback)
    {
        if (!TryReadProperty(json, parent, out JsonElement root) || root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty(name, out JsonElement element) || element.ValueKind != JsonValueKind.Number ||
            !element.TryGetInt32(out int value))
            return fallback;
        return value;
    }

    private static int ReadInt(JsonElement root, string name, int fallback) =>
        root.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.Number &&
        element.TryGetInt32(out int value)
            ? value
            : fallback;

    private static string ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.String
            ? element.GetString() ?? string.Empty
            : string.Empty;

    private static bool TryReadProperty(string json, string name, out JsonElement element)
    {
        element = default;
        if (json.Length == 0)
            return false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;
            if (!document.RootElement.TryGetProperty(name, out JsonElement found))
                return false;
            element = found.Clone();
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static DanmakuMessage? TryReadMessage(string json, string name)
    {
        if (name.Length > 0)
        {
            if (!TryReadProperty(json, name, out JsonElement nested))
                return null;
            return DanmakuMessage.TryParse(nested.GetRawText(), out DanmakuMessage? inner) ? inner : null;
        }
        return DanmakuMessage.TryParse(json, out DanmakuMessage? message) ? message : null;
    }

    private static string ErrorText(string json, string fallback)
    {
        string error = ReadString(json, "error");
        return error.Length > 0 ? error : fallback;
    }

    private static DanmakuSendResult Failure(DanmakuSendOutcome outcome, string detail, string code = "",
        int retryAfter = 0) =>
        new(outcome, detail) { Code = code, RetryAfterSeconds = retryAfter };

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        lock (_gate)
        {
            _likeStamps.Clear();
            _likedIds.Clear();
            _mentionCache.Clear();
        }
    }

    private readonly record struct HttpReply(int Status, string Body, int RetryAfterSeconds, int CooldownSeconds,
        string Failure)
    {
        internal bool Reached => Failure.Length == 0;
    }

    private readonly record struct MentionCacheEntry(DanmakuMentionsResult Result, long ExpiresAt);
}

/// <summary>点赞的结果。<see cref="DanmakuLikeOutcome.Liked"/> 和 <see cref="DanmakuLikeOutcome.AlreadyLiked"/> 都算成功。</summary>
internal enum DanmakuLikeOutcome
{
    /// <summary>这次点上了。</summary>
    Liked,

    /// <summary>服务端说本机已经点过（幂等返回当前计数）。</summary>
    AlreadyLiked,

    /// <summary>404：这条已经过期或下架。</summary>
    Expired,

    /// <summary>403：系统消息 / AI 以外的带身份消息不能点。</summary>
    Blocked,

    /// <summary>429：服务端限流（1000ms 内 30 次）。</summary>
    RateLimited,

    /// <summary>本地节流窗口排不进队（连点太多）。</summary>
    ThrottledLocally,

    /// <summary>503：实时区关了或镜像离线。</summary>
    Unavailable,

    /// <summary>400：编号或 clientId 不合规。</summary>
    Invalid,

    /// <summary>没连上（超时 / 代理断 / DNS）。</summary>
    Offline,
}

/// <summary>一次点赞的结果。失败时 <see cref="Detail"/> 是给人看的中文原因。</summary>
internal sealed record DanmakuLikeResult(
    DanmakuLikeOutcome Outcome,
    int Count,
    int RetryAfterSeconds,
    string Detail)
{
    internal bool Ok => Outcome is DanmakuLikeOutcome.Liked or DanmakuLikeOutcome.AlreadyLiked;
}

/// <summary>发送的结果分类。每一种 UI 都能给一句不同的话，而不是统一「发送失败」。</summary>
internal enum DanmakuSendOutcome
{
    /// <summary><c>allowSend</c> 没开：一个请求都没发。</summary>
    Disabled,

    /// <summary>201：发出去了。</summary>
    Sent,

    /// <summary>202：正文含链接，等复核（拿 <see cref="DanmakuSendResult.ReviewToken"/> 去轮询）。</summary>
    PendingReview,

    /// <summary>429：发得太快（站点 2 条/分钟、间隔 5 秒）。</summary>
    RateLimited,

    /// <summary>429 + <c>guest_bot_daily_limit</c>：游客今天的 @哦鲸鲸 用完了。</summary>
    GuestBotUsed,

    /// <summary>409 <c>stale_request</c>：nonce 失效，已自动重试一次仍失败。</summary>
    StaleRequest,

    /// <summary>409 <c>mention_unavailable</c>：@ 的人已经不在线 / uid 对不上。</summary>
    MentionUnavailable,

    /// <summary>409 <c>reply_unavailable</c>：引用的那条没了。</summary>
    ReplyUnavailable,

    /// <summary>403 <c>muted</c>：被禁言到某个时间。</summary>
    Muted,

    /// <summary>其它 4xx：屏蔽词、正文不合规、站点的拒绝。</summary>
    Rejected,

    /// <summary>503：实时区关闭 / 镜像离线 / 复核不可用。</summary>
    Unavailable,

    /// <summary>没连上（超时 / 代理断 / DNS）。</summary>
    Offline,
}

/// <summary>一次发送的结果。</summary>
internal sealed record DanmakuSendResult(DanmakuSendOutcome Outcome, string Detail)
{
    /// <summary>201 时真正的消息（带 id，可以拿去点赞 / 引用）。</summary>
    internal DanmakuMessage? Message { get; init; }

    /// <summary>202 时拿它去 <see cref="DanmakuActions.GetReviewAsync"/> 轮询。</summary>
    internal string ReviewToken { get; init; } = string.Empty;

    /// <summary>站点给的错误码（<c>stale_request</c> / <c>muted</c> / <c>guest_bot_daily_limit</c> …）。</summary>
    internal string Code { get; init; } = string.Empty;

    /// <summary>服务端建议等几秒（429 的 Retry-After）。</summary>
    internal int RetryAfterSeconds { get; init; }

    /// <summary>站点发间隔限制（<c>X-Danmaku-Cooldown</c> 头，秒）。</summary>
    internal int CooldownSeconds { get; init; }

    /// <summary>201 里 <c>botReply.status</c>：<c>busy</c> / <c>unavailable</c> / <c>cooldown</c>，空 = 没提哦鲸鲸。</summary>
    internal string BotReplyStatus { get; init; } = string.Empty;

    /// <summary>是不是因为 409 重新取过 nonce。</summary>
    internal bool Retried { get; init; }

    internal bool Ok => Outcome == DanmakuSendOutcome.Sent;
}

/// <summary>链接复核的一次查询结果（202 之后轮询用）。</summary>
internal sealed record DanmakuReviewResult(
    bool Ok,
    string State,
    DanmakuMessage? Message,
    string Code,
    int RetryAfterSeconds,
    string Detail)
{
    internal bool IsPending => string.Equals(State, "pending", StringComparison.Ordinal);
    internal bool IsApproved => string.Equals(State, "approved", StringComparison.Ordinal);
    internal bool IsRejected => string.Equals(State, "rejected", StringComparison.Ordinal);
}

/// <summary>历史 / 最近。<see cref="Messages"/> 一律新的在前。</summary>
internal sealed record DanmakuHistoryResult(
    bool Ok,
    IReadOnlyList<DanmakuMessage> Messages,
    bool Partial,
    string Detail);

/// <summary>一个 @ 候选。<see cref="IsBot"/> 为真的就是哦鲸鲸（uid 0）。</summary>
internal sealed record DanmakuMention(
    int Uid,
    string Nickname,
    string Type,
    bool Online,
    string UnavailableReason)
{
    /// <summary>哦鲸鲸：站点给的 <c>type:"bot"</c> 或 uid 0。</summary>
    internal bool IsBot => Uid == DanmakuActions.BotUid ||
                           string.Equals(Type, "bot", StringComparison.OrdinalIgnoreCase);

    /// <summary>能不能 @（在线的账号 / 就绪的机器人）。</summary>
    internal bool Available => Online && UnavailableReason.Length == 0;
}

/// <summary>@ 补全的结果分类。</summary>
internal enum DanmakuMentionsOutcome
{
    /// <summary>拿到了（可能是空列表）。</summary>
    Ok,

    /// <summary>被后一次输入顶掉了：UI 忽略即可，不是错误。</summary>
    Superseded,

    /// <summary>503 / 结构不认识。</summary>
    Unavailable,

    /// <summary>没连上（超时 / 代理断 / DNS）。</summary>
    Offline,
}

/// <summary>一次 @ 补全的结果。</summary>
internal sealed record DanmakuMentionsResult(
    DanmakuMentionsOutcome Outcome,
    IReadOnlyList<DanmakuMention> Entries,
    string Detail);
