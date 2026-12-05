using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LauncherVI.Engine;

/// <summary>关于页上的一位贡献者。<paramref name="Name"/> 取 GitHub 的资料名，没有就退回登录名。</summary>
internal sealed record LauncherContributor(
    string Login,
    string Name,
    string AvatarUrl,
    int Contributions,
    [property: JsonIgnore] bool IsCreator)
{
    internal string DisplayName => string.IsNullOrWhiteSpace(Name) ? Login : Name;
}

/// <summary>
/// 创作者与贡献者名单：取 GitHub 仓库的 contributors，再补每个账号的资料名与头像。
/// <para>
/// 缓存一天：当天第一次打开「关于」页时拉一次，之后直接用 <c>%LOCALAPPDATA%\LauncherVI\cache\contributors.json</c>；
/// 头像单独缓存成 PNG。请求走 <see cref="LauncherHttpAccess.Client"/>，因此跟随「连接」页的代理设置；
/// 如果当前生效的是 gh 镜像源，额外试一次「镜像前缀 + api.github.com」。
/// </para>
/// </summary>
internal static class LauncherContributors
{
    /// <summary>仓库坐标。</summary>
    private const string Owner = "YunxiRamito";
    private const string Repository = "LauncherVI";

    /// <summary>
    /// 创作者：仓库的建立者与主要作者，永远排在最前，不重复出现在贡献者里。
    /// 目前是这五位（前三位建仓，后两位是自定义仓库与运行库/存档那几轮的主作者）；
    /// 其余从 GitHub 拉到的账号一律算贡献者。
    /// </summary>
    internal static readonly IReadOnlyList<string> CreatorLogins = Array.AsReadOnly(new[]
    {
        "YunxiRamito", "Taffy-yffaT", "fruvianmakesbetter",
        "naixue2233", "xyb20060212-sudo",
    });

    /// <summary>贡献者最多显示这么多，防止仓库热起来之后一屏刷不完。</summary>
    // 「关于」页只展示 5 个人：再多就变成一屏头像墙，前面几位反而看不清。
    private const int ContributorLimit = 5;

    private static readonly TimeSpan Ttl = TimeSpan.FromDays(1);

    /// <summary>
    /// 抓不到时用这份名单兜底。
    ///
    /// GitHub 未登录限额是 60 次/小时，按 IP 算 —— 启动器还要拉图标、查更新，
    /// 很容易把它用光（实测就是这个 403），于是「关于」页只剩上一次的旧缓存，
    /// 后面加入的贡献者一直不出现。这份名单保证最差情况下五个人也在。
    /// 抓到实时数据后会被覆盖，不会一直用。
    /// </summary>
    private static readonly IReadOnlyList<LauncherContributor> Fallback = Array.AsReadOnly(new[]
    {
        new LauncherContributor("YunxiRamito", string.Empty, string.Empty, 0, true),
        new LauncherContributor("Taffy-yffaT", string.Empty, string.Empty, 0, true),
        new LauncherContributor("fruvianmakesbetter", string.Empty, string.Empty, 0, true),
        new LauncherContributor("naixue2233", string.Empty, string.Empty, 0, true),
        new LauncherContributor("xyb20060212-sudo", string.Empty, string.Empty, 0, true),
    });

    private static string CacheFile => Path.Combine(LauncherPaths.CacheDir, "contributors.json");

    private static string AvatarDirectory => Path.Combine(LauncherPaths.CacheDir, "avatars");

    private sealed class CacheDocument
    {
        [JsonPropertyName("fetchedAt")] public string FetchedAt { get; set; } = string.Empty;
        [JsonPropertyName("people")] public List<LauncherContributor> People { get; set; } = [];
    }

    /// <summary>
    /// 取名单：缓存新鲜就直接用，否则拉一次并写回。
    /// 失败时退回缓存（哪怕过期），没有缓存就返回空列表，界面自己给空态。
    /// </summary>
    internal static async Task<(IReadOnlyList<LauncherContributor> People, bool Fresh)> LoadAsync(
        HttpClient http, CancellationToken cancellation)
    {
        var cached = ReadCache(out DateTimeOffset fetchedAt);
        if (cached is { Count: > 0 } && DateTimeOffset.UtcNow - fetchedAt < Ttl)
            return (cached, true);

        try
        {
            var people = await FetchAsync(http, cancellation).ConfigureAwait(false);
            if (people.Count > 0)
            {
                WriteCache(people);
                return (people, true);
            }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException
                                          or InvalidOperationException or TaskCanceledException
                                          or UriFormatException)
        {
            LauncherLog.Write("about", $"贡献者名单获取失败：{error.Message}");
        }

        // 缓存什么都没有（首次运行 / 被清过）时至少给五个人，别让页面空着。
        return (cached ?? Fallback, false);
    }

    private static async Task<List<LauncherContributor>> FetchAsync(HttpClient http, CancellationToken cancellation)
    {
        var people = new List<LauncherContributor>();
        using var document = await GetJsonAsync(http,
            $"https://api.github.com/repos/{Owner}/{Repository}/contributors?per_page=100", cancellation)
            .ConfigureAwait(false);

        foreach (var entry in document.RootElement.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object)
                continue;
            if (!entry.TryGetProperty("login", out var loginValue) || loginValue.GetString() is not { Length: > 0 } login)
                continue;
            if (login.Equals("github-actions[bot]", StringComparison.OrdinalIgnoreCase))
                continue;

            int contributions = entry.TryGetProperty("contributions", out var count) && count.TryGetInt32(out int parsed)
                ? parsed
                : 0;
            bool creator = CreatorLogins.Contains(login, StringComparer.OrdinalIgnoreCase);
            people.Add(new LauncherContributor(login, string.Empty, string.Empty, contributions, creator));
        }

        // 创作者排前面（固定顺序），其余按提交数从多到少。
        var ordered = people
            .OrderBy(person => creatorIndex(person.Login))
            .ThenByDescending(person => person.Contributions)
            .ToList();

        int detailBudget = Math.Min(ordered.Count, CreatorLogins.Count + ContributorLimit);
        for (int index = 0; index < detailBudget; index++)
        {
            var person = ordered[index];
            try
            {
                using var user = await GetJsonAsync(http, $"https://api.github.com/users/{person.Login}", cancellation)
                    .ConfigureAwait(false);
                string name = user.RootElement.TryGetProperty("name", out var nameValue) && nameValue.GetString() is { } value
                    ? value
                    : string.Empty;
                string avatar = user.RootElement.TryGetProperty("avatar_url", out var avatarValue)
                    ? avatarValue.GetString() ?? string.Empty
                    : string.Empty;
                ordered[index] = person with { Name = name, AvatarUrl = avatar };
            }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException or TaskCanceledException)
            {
                // 单个账号查不到不影响整份名单。
                LauncherLog.Write("about", $"账号资料获取失败（{person.Login}）：{error.Message}");
            }
        }

        return ordered;
    }

    private static int creatorIndex(string login)
    {
        for (int index = 0; index < CreatorLogins.Count; index++)
        {
            if (CreatorLogins[index].Equals(login, StringComparison.OrdinalIgnoreCase))
                return index;
        }

        return CreatorLogins.Count;
    }

    /// <summary>
    /// 发一次 GitHub API 请求：先直连，失败且当前源是 gh 镜像时再套一次镜像前缀。
    /// </summary>
    private static async Task<JsonDocument> GetJsonAsync(HttpClient http, string url, CancellationToken cancellation)
    {
        foreach (string candidate in Candidates(url))
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, candidate);
            // GitHub API 要求带 User-Agent，.NET 默认不发 → 403 Forbidden。
            // 这也是「扫不到其它贡献者」的根因：抓取一直失败，界面只好用旧缓存（只有三个人）。
            if (!request.Headers.UserAgent.Any())
                request.Headers.TryAddWithoutValidation("User-Agent", "LauncherVI");
            // 登录了就用令牌：未登录 60 次/小时按 IP 算，启动器自己还要拉图标/查更新，
            // 很容易把额度用光（实测返回 403 rate limit）。令牌能提到 5000 次/小时。
            if (LauncherAuth.AccessToken is { Length: > 0 } token)
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
            using var response = await http.SendAsync(request, cancellation).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                // 状态码和剩余额度都记下来：403 基本就是「未登录限额用光」，
                // 不记的话现场只看到一句「不可用」，根本想不到要登录。
                string remain = response.Headers.TryGetValues("X-RateLimit-Remaining", out var values)
                    ? string.Join('/', values)
                    : "?";
                LauncherLog.Write("about",
                    $"贡献者请求失败：HTTP {(int)response.StatusCode}（剩余额度 {remain}）{candidate}");
                continue;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            return await JsonDocument.ParseAsync(stream, cancellationToken: cancellation).ConfigureAwait(false);
        }

        throw new HttpRequestException($"GitHub API 不可用：{url}");
    }

    private static IEnumerable<string> Candidates(string url)
    {
        yield return url;
        if (MirrorPrefix() is { } prefix)
            yield return prefix + url;
    }

    /// <summary>当前生效的 gh 镜像前缀（跟随「连接」页的选择），不是镜像就返回 null。</summary>
    private static string? MirrorPrefix()
    {
        try
        {
            var settings = LauncherConnectionRuntime.Settings;
            var source = LauncherConnectionRoutes.Resolve(settings, LauncherConnectionRuntime.LastProbeResults)
                .EffectiveSource;
            return source switch
            {
                LauncherConnectionSource.GhproxyNet => "https://ghproxy.net/",
                LauncherConnectionSource.GhProxyCom => "https://gh-proxy.com/",
                LauncherConnectionSource.Ghfast => "https://ghfast.top/",
                _ => null,
            };
        }
        catch (Exception error) when (error is InvalidOperationException or IOException)
        {
            return null;
        }
    }

    /// <summary>头像本地文件；没有缓存时下载一次。失败返回空串（界面显示首字母）。</summary>
    internal static async Task<string> AvatarPathAsync(HttpClient http, LauncherContributor person,
        CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(person.AvatarUrl))
            return string.Empty;

        try
        {
            Directory.CreateDirectory(AvatarDirectory);
            string path = Path.Combine(AvatarDirectory, LauncherPaths.Slugify(person.Login) + ".png");
            if (File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < Ttl)
                return path;

            byte[] bytes = await http.GetByteArrayAsync(person.AvatarUrl, cancellation).ConfigureAwait(false);
            if (bytes.Length is 0 or > 512 * 1024)
                return string.Empty;

            await File.WriteAllBytesAsync(path, bytes, cancellation).ConfigureAwait(false);
            return path;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or UnauthorizedAccessException
                                          or TaskCanceledException or NotSupportedException)
        {
            return string.Empty;
        }
    }

    private static List<LauncherContributor>? ReadCache(out DateTimeOffset fetchedAt)
    {
        fetchedAt = DateTimeOffset.MinValue;
        try
        {
            if (!File.Exists(CacheFile))
                return null;

            var document = JsonSerializer.Deserialize<CacheDocument>(File.ReadAllText(CacheFile));
            if (document is null || document.People.Count == 0)
                return null;

            if (!DateTimeOffset.TryParse(document.FetchedAt, out fetchedAt))
                fetchedAt = DateTimeOffset.MinValue;
            // IsCreator 是 [JsonIgnore]，从缓存读回来一律是 false；不在这里按登录名补回去，
            // 创作者就会被当成普通贡献者塞进下面的列表里。
            return document.People
                .Select(person => person with
                {
                    IsCreator = CreatorLogins.Contains(person.Login, StringComparer.OrdinalIgnoreCase),
                })
                .ToList();
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void WriteCache(List<LauncherContributor> people)
    {
        try
        {
            Directory.CreateDirectory(LauncherPaths.CacheDir);
            var document = new CacheDocument
            {
                FetchedAt = DateTimeOffset.UtcNow.ToString("o"),
                People = people,
            };
            string temporary = CacheFile + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(document));
            File.Move(temporary, CacheFile, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("about", $"贡献者名单写入缓存失败：{error.Message}");
        }
    }
}
