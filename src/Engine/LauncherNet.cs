using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>ETag / Last-Modified pair cached next to a downloaded document.</summary>
internal sealed class HttpCacheMeta
{
    public string ETag { get; set; } = string.Empty;
    public string LastModified { get; set; } = string.Empty;
    public string FetchedAt { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public bool Seed { get; set; }
}

/// <summary>
/// HTTP layer for the cloud archive, GitHub and release downloads.
/// Reuses the connection settings (direct / system / custom proxy) so a proxy
/// configured on the 连接 page also covers deploy and update traffic, and never
/// forwards ambient Windows credentials to a mirror.
/// </summary>
internal static class LauncherNet
{
    internal const string UserAgent = "VIAllInOneLauncher/1.0 (+https://vi.ramirinko.top)";
    internal static bool IsHttpsUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo);

    /// <summary>
    /// GET a document as text. <paramref name="etag"/> / <paramref name="lastModified"/>
    /// enable a conditional request; returns <see cref="NotModified"/> on 304.
    /// </summary>
    internal static async Task<HttpDocument> GetTextAsync(string url, HttpCacheMeta? meta, int maxBytes,
        CancellationToken cancellation, TimeSpan? timeout = null)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        attempt.CancelAfter(timeout ?? TimeSpan.FromSeconds(20));

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (meta is not null && !string.IsNullOrWhiteSpace(meta.ETag))
            request.Headers.TryAddWithoutValidation("If-None-Match", meta.ETag);
        if (meta is not null && string.IsNullOrWhiteSpace(meta.ETag) && !string.IsNullOrWhiteSpace(meta.LastModified))
            request.Headers.TryAddWithoutValidation("If-Modified-Since", meta.LastModified);

        using var response = await SendAsync(request, attempt.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotModified)
            return new HttpDocument(false, string.Empty, meta ?? new HttpCacheMeta());

        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}", null, response.StatusCode);

        byte[] bytes = await ReadCappedAsync(response, maxBytes, attempt.Token).ConfigureAwait(false);
        string text = DecodeText(bytes, response.Content.Headers.ContentType?.CharSet);
        return new HttpDocument(true, text, new HttpCacheMeta
        {
            ETag = response.Headers.ETag?.Tag ?? string.Empty,
            LastModified = response.Content.Headers.LastModified?.ToString("R") ?? string.Empty,
            FetchedAt = DateTime.UtcNow.ToString("o"),
            Url = url,
        });
    }

    internal static async Task<JsonNode?> GetJsonAsync(string url, int maxBytes, CancellationToken cancellation,
        TimeSpan? timeout = null)
    {
        var document = await GetTextAsync(url, null, maxBytes, cancellation, timeout).ConfigureAwait(false);
        if (!document.HasBody)
            return null;
        try
        {
            return JsonNode.Parse(document.Body, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"响应不是有效的 JSON：{error.Message}", error);
        }
    }

    /// <summary>
    /// Stream a download to disk with resume support and progress.
    /// Writes to <c>.part</c> first so an interrupted download never looks complete.
    /// </summary>
    internal static async Task<DownloadResult> DownloadAsync(string url, string destination, long maxBytes,
        IProgress<(long Received, long Total)>? progress, CancellationToken cancellation,
        string? expectedSha256 = null, TimeSpan? idleTimeout = null)
    {
        // 不传就按 30 秒读空闲算：以前默认 null = 永不超时，卡住的连接会让下载永久挂着。
        idleTimeout ??= TimeSpan.FromSeconds(30);
        LauncherPaths.EnsureDir(Path.GetDirectoryName(destination) ?? LauncherPaths.DownloadDir);
        string part = destination + ".part";
        long start = 0;
        try
        {
            if (File.Exists(part))
                start = new FileInfo(part).Length;
        }
        catch (IOException)
        {
            start = 0;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (start > 0)
            request.Headers.Range = new RangeHeaderValue(start, null);

        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        try
        {
            return await DownloadResponseAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && idleTimeout.HasValue)
        {
            throw new IOException("下载连接超时，可以从已保存的进度重试。");
        }

        async Task<DownloadResult> DownloadResponseAsync()
        {
            TimeSpan headerTimeout = idleTimeout ?? TimeSpan.FromMinutes(5);
            using var rangeResponse = await SendAsync(request, cancellation, headerTimeout).ConfigureAwait(false);
            bool rangeRejected = start > 0 && rangeResponse.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable;
            if (rangeRejected && (maxBytes <= 0 || start <= maxBytes) && !string.IsNullOrWhiteSpace(expectedSha256)
                && string.Equals(await Sha256Async(part, cancellation).ConfigureAwait(false),
                    expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                // A previous session may have finished receiving the file just before it was cancelled.
                progress?.Report((start, start));
                File.Move(part, destination, overwrite: true);
                return new DownloadResult(destination, start);
            }

            using var freshRequest = rangeRejected ? new HttpRequestMessage(HttpMethod.Get, url) : null;
            using var freshResponse = freshRequest is null ? null
                : await SendAsync(freshRequest, cancellation, headerTimeout).ConfigureAwait(false);
            var response = freshResponse ?? rangeResponse;
            if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
                throw new HttpRequestException($"下载失败 HTTP {(int)response.StatusCode}", null, response.StatusCode);

            long requestedOffset = rangeRejected ? 0 : start;
            long total = response.Content.Headers.ContentLength ?? 0;
            bool resuming = response.StatusCode == HttpStatusCode.PartialContent && requestedOffset > 0;
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                if (response.Content.Headers.ContentRange is not { From: { } offset, To: { } last, Length: { } size }
                    || offset != requestedOffset || last != size - 1)
                    throw new IOException("下载源返回的续传范围不正确。");
                total = size;
            }
            if (total > maxBytes && maxBytes > 0)
                throw new InvalidDataException($"发布包体积 {LauncherPaths.FormatBytes(total)} 超过上限 {LauncherPaths.FormatBytes(maxBytes)}");

            long received = resuming ? start : 0;
            long reported = -1;
            await using (var target = new FileStream(part, resuming ? FileMode.Append : FileMode.Create, FileAccess.Write,
                             FileShare.None, 81920, useAsync: true))
            {
                if (idleTimeout is { } wait)
                    idle.CancelAfter(wait);
                await using var source = await response.Content.ReadAsStreamAsync(idle.Token).ConfigureAwait(false);
                byte[] buffer = new byte[81920];
                int read;
                while ((read = await source.ReadAsync(buffer, idle.Token).ConfigureAwait(false)) > 0)
                {
                    if (idleTimeout is { } nextWait)
                        idle.CancelAfter(nextWait);
                    received += read;
                    if (maxBytes > 0 && received > maxBytes)
                        throw new InvalidDataException($"下载体积超过上限 {LauncherPaths.FormatBytes(maxBytes)}");
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);

                    // Report at most ~40 times a second; progress text is not worth a lock storm.
                    long percent = total > 0 ? received * 100 / total : 0;
                    if (total > 0 ? percent != reported : received - reported > 2 * 1024 * 1024)
                    {
                        reported = total > 0 ? percent : received;
                        progress?.Report((received, total));
                    }
                }
            }

            progress?.Report((received, total));
            if (total > 0 && received != total)
                throw new IOException("下载未完成，已保留可续传的数据。");

            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                string actual = await Sha256Async(part, cancellation).ConfigureAwait(false);
                if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(part); }
                    catch (IOException) { }
                    throw new InvalidDataException("下载内容校验失败：SHA-256 不匹配");
                }
            }

            File.Move(part, destination, overwrite: true);
            return new DownloadResult(destination, received);
        }
    }

    internal static async Task<string> Sha256Async(string file, CancellationToken cancellation)
    {
        await using var stream = File.OpenRead(file);
        byte[] hash = await System.Security.Cryptography.SHA256.HashDataAsync(stream, cancellation).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>Fetch just the headers (used to probe asset size / existence).</summary>
    internal static async Task<HttpResponseMessage> HeadAsync(string url, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, url);
        return await SendAsync(request, cancellation, TimeSpan.FromSeconds(15)).ConfigureAwait(false);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellation,
        TimeSpan? timeout = null)
    {
        var client = LauncherHttpAccess.Client;
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        attempt.CancelAfter(timeout ?? TimeSpan.FromSeconds(30));
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attempt.Token)
            .ConfigureAwait(false);
    }

    private static async Task<byte[]> ReadCappedAsync(HttpResponseMessage response, int maxBytes, CancellationToken cancellation)
    {
        if (response.Content.Headers.ContentLength is long length && length > maxBytes)
            throw new InvalidDataException($"响应体积超过上限 {LauncherPaths.FormatBytes(maxBytes)}");

        await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        using var memory = new MemoryStream();
        byte[] buffer = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
        {
            if (memory.Length + read > maxBytes)
                throw new InvalidDataException($"响应体积超过上限 {LauncherPaths.FormatBytes(maxBytes)}");
            memory.Write(buffer, 0, read);
        }
        return memory.ToArray();
    }

    private static string DecodeText(byte[] bytes, string? charset)
    {
        if (!string.IsNullOrWhiteSpace(charset))
        {
            try { return new StreamReader(new MemoryStream(bytes), Encoding.GetEncoding(charset.Trim('"'))).ReadToEnd(); }
            catch (ArgumentException) { }
        }
        return new UTF8Encoding(false).GetString(bytes).TrimStart('\uFEFF');
    }
}

internal readonly record struct HttpDocument(bool HasBody, string Body, HttpCacheMeta Meta)
{
    internal static HttpDocument NotModified => new(false, string.Empty, new HttpCacheMeta());
}

internal readonly record struct DownloadResult(string File, long Bytes);

/// <summary>Disk cache for the cloud archive document with conditional requests.</summary>
internal sealed class DashboardCache
{
    private readonly string _bodyFile;
    private readonly string _metaFile;

    internal DashboardCache(string? bodyFile = null, string? metaFile = null)
    {
        _bodyFile = bodyFile ?? LauncherPaths.DashboardCacheFile;
        _metaFile = metaFile ?? LauncherPaths.DashboardMetaFile;
    }

    internal HttpCacheMeta ReadMeta()
    {
        try
        {
            if (!File.Exists(_metaFile))
                return new HttpCacheMeta();
            return JsonSerializer.Deserialize<HttpCacheMeta>(File.ReadAllText(_metaFile),
                       new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new HttpCacheMeta();
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            return new HttpCacheMeta();
        }
    }

    internal string? ReadBody()
    {
        try
        {
            return File.Exists(_bodyFile) ? File.ReadAllText(_bodyFile) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal bool IsFresh(TimeSpan ttl)
    {
        var meta = ReadMeta();
        if (string.IsNullOrWhiteSpace(meta.FetchedAt) || !DateTime.TryParse(meta.FetchedAt, CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind, out var fetched))
            return false;
        return DateTime.UtcNow - fetched.ToUniversalTime() < ttl;
    }

    internal void Write(string body, HttpCacheMeta meta)
    {
        LauncherPaths.WriteAllTextAtomic(_bodyFile, body);
        LauncherPaths.WriteAllTextAtomic(_metaFile,
            JsonSerializer.Serialize(meta, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
    }
}

/// <summary>Minimal GitHub REST client (releases, repo metadata).</summary>
internal static class GithubApi
{
    private const int MaxJsonBytes = 4 * 1024 * 1024;
    private static readonly Regex RepoPattern = new(@"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?/[A-Za-z0-9_.-]{1,100}$",
        RegexOptions.Compiled);

    internal static bool IsValidRepo(string? repo) => repo is not null && RepoPattern.IsMatch(repo);

    internal static async Task<JsonNode?> GetAsync(string path, string token, CancellationToken cancellation)
    {
        string url = path.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? path
            : "https://api.github.com" + (path.StartsWith('/') ? path : "/" + path);

        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        attempt.CancelAfter(TimeSpan.FromSeconds(25));

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());

        var client = LauncherHttpAccess.Client;
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, attempt.Token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"GitHub 返回 HTTP {(int)response.StatusCode}", null, response.StatusCode);

        await using var stream = await response.Content.ReadAsStreamAsync(attempt.Token).ConfigureAwait(false);
        using var memory = new MemoryStream();
        byte[] buffer = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(buffer, attempt.Token).ConfigureAwait(false)) > 0)
        {
            if (memory.Length + read > MaxJsonBytes)
                throw new InvalidDataException("GitHub 响应过大");
            memory.Write(buffer, 0, read);
        }
        memory.Position = 0;
        return await JsonNode.ParseAsync(memory, cancellationToken: attempt.Token).ConfigureAwait(false);
    }

    internal static Task<JsonNode?> ReleasesAsync(string repo, string token, CancellationToken cancellation) =>
        GetAsync($"/repos/{repo}/releases?per_page=30", token, cancellation);

    internal static Task<JsonNode?> ReleaseByTagAsync(string repo, string tag, string token, CancellationToken cancellation) =>
        GetAsync($"/repos/{repo}/releases/tags/{Uri.EscapeDataString(tag)}", token, cancellation);

    internal static Task<JsonNode?> RepoAsync(string repo, string token, CancellationToken cancellation) =>
        GetAsync($"/repos/{repo}", token, cancellation);
}
