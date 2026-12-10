using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace LauncherVI.Engine;

/// <summary>
/// One downloadable build of a repository version. A version may ship several
/// builds (for example one per GPU vendor); each build is a separate EXE with its
/// own hash, so downloading and installing always work per build.
/// </summary>
internal sealed class RepositoryBuildAsset
{
    internal string AssetId { get; init; } = string.Empty;
    internal string FileName { get; init; } = string.Empty;
    internal long SizeBytes { get; init; }
    internal string Sha256 { get; init; } = string.Empty;

    /// <summary>version.json 声明的入口文件名；启动与预编译都用它定位 exe。</summary>
    internal string EntryPoint { get; init; } = string.Empty;

    /// <summary>目录接口里的相对存储路径，仅供日志与排查使用。</summary>
    internal string StoragePath { get; init; } = string.Empty;

    internal string ConfigFile { get; init; } = string.Empty;

    internal bool IsUsable => AssetId.Length > 0 && FileName.Length > 0 && SizeBytes > 0;
}

internal sealed class RepositoryBuild
{
    internal string Id { get; init; } = string.Empty;
    internal IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyList<string> Vendors { get; init; } = [];
    internal IReadOnlyList<string> Architectures { get; init; } = [];
    internal IReadOnlyList<string> Models { get; init; } = [];
    internal IReadOnlyList<string> Requires { get; init; } = [];
    internal RepositoryBuildAsset Asset { get; init; } = new();

    internal string Label(string locale)
    {
        foreach (string key in new[] { locale, "zh-CN", "en", "ja", "zh-TW" })
            if (Labels.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value))
                return value;
        return Id;
    }

    /// <summary>Empty compatibility lists mean "no restriction", not "probed and matched".</summary>
    internal bool IsUnrestricted => Vendors.Count == 0 && Architectures.Count == 0 && Models.Count == 0;
}

internal sealed class RepositoryVersion
{
    /// <summary>内部版本标识（形如 <c>20261206_3</c>）：目录名、安装记录、比较全用它，别改。</summary>
    internal string Name { get; init; } = string.Empty;

    /// <summary>
    /// 给人看的版本标签（<c>v0.7.0</c> / <c>amd-4.5.1</c> 这种）。
    /// 目录里没写就退回 <see cref="Name"/>，界面只用这个属性，别拿 Name 当显示名。
    /// </summary>
    internal string Label { get; init; } = string.Empty;

    internal string DisplayName => Label.Length > 0 ? Label : Name;

    internal string BuiltAt { get; init; } = string.Empty;
    /// <summary>version.json 声明的可调设置（分辨率、超分、缓存目录…）。</summary>
    internal IReadOnlyList<RepositorySetting> Settings { get; init; } = [];

    /// <summary>首次启动可能需要补的可选文件（DLSS 之类的厂商文件）。</summary>
    internal IReadOnlyList<RepositoryExtra> Extras { get; init; } = [];
    /// <summary>version.json 的启动契约；缺失时为空契约（不可用）。</summary>
    internal RepositoryLaunchSpec Launch { get; init; } = new();

    /// <summary>version.json 的着色器缓存契约；缺失时 <see cref="RepositoryShaderCache.Supported"/> 为 false。</summary>
    internal RepositoryShaderCache ShaderCache { get; init; } = new();

    /// <summary>版本级 entryPoint 契约（多构建时每个 build 也会带一份）。</summary>
    internal RepositoryBuildAsset? Executable { get; init; }

    internal IReadOnlyList<RepositoryBuild> Builds { get; init; } = [];

    /// <summary>Old catalogs carry a single <c>executable</c> instead of <c>builds</c>.</summary>
    internal RepositoryBuild? LegacyBuild => Builds.Count == 1 && Builds[0].Id == "default" ? Builds[0] : null;
}

/// <summary>设置项的落地方式：写环境变量，或拼成一个命令行开关。</summary>
internal sealed class RepositorySettingApply
{
    /// <summary><c>environment</c> 或 <c>argument</c>；其它值一律当不支持。</summary>
    internal string Kind { get; init; } = string.Empty;
    internal string Name { get; init; } = string.Empty;
    internal string Value { get; init; } = string.Empty;
}

/// <summary>version.json 的 <c>settings[]</c> 条目。</summary>
internal sealed class RepositorySetting
{
    internal string Key { get; init; } = string.Empty;
    internal IReadOnlyDictionary<string, string> Labels { get; init; } = new Dictionary<string, string>();

    /// <summary><c>select</c> / <c>boolean</c> / <c>integer</c> / <c>path</c>，其它值按原样转发。</summary>
    internal string Type { get; init; } = string.Empty;

    /// <summary>默认值统一转成字符串（布尔 true/false，数值用不变文化）。</summary>
    internal string DefaultValue { get; init; } = string.Empty;

    internal IReadOnlyList<string> Options { get; init; } = [];
    internal double? Min { get; init; }
    internal double? Max { get; init; }
    internal double? Step { get; init; }
    internal RepositorySettingApply Apply { get; init; } = new();
}

/// <summary>version.json 的 <c>launch</c> 契约，字段允许是占位符。</summary>
internal sealed class RepositoryLaunchSpec
{
    internal string WorkingDirectory { get; init; } = string.Empty;
    internal string Executable { get; init; } = string.Empty;
    internal IReadOnlyList<string> Arguments { get; init; } = [];
    internal IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();

    internal bool IsUsable => Executable.Length > 0;
}

/// <summary>version.json 的 <c>shaderCache.precompile</c> 契约。</summary>
internal sealed class RepositoryPrecompileSpec
{
    internal IReadOnlyList<string> Arguments { get; init; } = [];
    internal string WorkingDirectory { get; init; } = string.Empty;
    internal IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>();
    /// <summary>预编译失败时是否拦住启动；默认 false（仅记 warn 并继续启动游戏）。</summary>
    internal bool RequireBeforeLaunch { get; init; }
}

/// <summary>
/// version.json 的 <c>extras[]</c>：端口需要的可选文件（NVIDIA DLSS / AMD FidelityFX 这类）。
/// <para>
/// 装法有两种，都由契约声明、启动器不认仓库：
/// <list type="number">
/// <item><c>source</c>（后加的那套）：启动器自己下载，走「连接」页的代理 / 镜像 / 续传 / 重试，
/// 按 <c>target</c> 落盘。网络差的机器只有这条路能成。</item>
/// <item><c>command</c>（老契约只有这个）：跑端口自己的下载子命令，例如 <c>get-dlss</c>。
/// 它自己联网，多半不认我们的代理，所以是兜底而不是首选。</item>
/// </list>
/// </para>
/// </summary>
internal sealed class RepositoryExtra
{
    internal string Id { get; init; } = string.Empty;
    internal IReadOnlyDictionary<string, string> Titles { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyDictionary<string, string> Bodies { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyDictionary<string, string> Downloading { get; init; } = new Dictionary<string, string>();

    /// <summary>文件要落在哪（占位符展开后是绝对路径）。</summary>
    internal string Target { get; init; } = string.Empty;

    /// <summary>
    /// 这个文件存在就算齐了；空表示不做存在性检查。
    /// 相对 <see cref="Target"/>，在整棵子树里找（端口常把归档解成自己的子目录层级），
    /// 支持 <c>*</c> / <c>?</c> 通配。
    /// </summary>
    internal string Marker { get; init; } = string.Empty;

    /// <summary>下载用的端口子命令，例如 <c>["get-dlss"]</c>；有 <see cref="Source"/> 时只是兜底。</summary>
    internal IReadOnlyList<string> Command { get; init; } = [];

    /// <summary>启动器代下的声明；null 表示老契约，只能靠端口自己的子命令。</summary>
    internal RepositoryExtraSource? Source { get; init; }

    /// <summary>只有这个设置项真的是"要用"时才装（例如 dlss 不为 off、fgType 不为 off）。</summary>
    internal string SettingKey { get; init; } = string.Empty;
    internal IReadOnlyList<string> SkipWhen { get; init; } = [];

    /// <summary>至少得有一条能装的路，否则这条 extras 没有意义。</summary>
    internal bool IsActionable => Source is { IsUsable: true } || Command.Count > 0;
}

/// <summary>
/// <c>extras[].source</c>：启动器代下的声明（纯 schema，不认识任何具体仓库）。
/// <para>
/// <c>kind = "zip"</c>（默认）：下一个归档，只取 <see cref="Entries"/> 里点名的条目；
/// <c>kind = "files"</c>：逐个下 <see cref="Files"/> 里的单文件（适合"官方仓库里几个固定 dll"这种源）。
/// </para>
/// </summary>
internal sealed class RepositoryExtraSource
{
    /// <summary><c>zip</c> 或 <c>files</c>；其它值按 <c>zip</c> 处理。</summary>
    internal string Kind { get; init; } = "zip";

    /// <summary>zip 模式的归档地址（绝对 http(s) URL，可用 <c>{dataDir}</c> 之类占位符）。</summary>
    internal string Url { get; init; } = string.Empty;

    /// <summary>归档登记的字节数；只用于日志与上限判断，缺省 0 = 不检查。</summary>
    internal long SizeBytes { get; init; }

    /// <summary>归档整包的 SHA-256（hex）；空 = 不校验整包。</summary>
    internal string Sha256 { get; init; } = string.Empty;

    /// <summary>
    /// 只取哪些条目：按 zip 内的完整相对路径做通配匹配（<c>*</c> 不跨目录，<c>**</c> 跨）。
    /// 空 = 全部条目。
    /// </summary>
    internal IReadOnlyList<string> Entries { get; init; } = [];

    /// <summary>true（默认）= 保留条目在归档里的相对目录；false = 只取文件名平铺到目标目录。</summary>
    internal bool KeepLayout { get; init; } = true;

    /// <summary>显式指定要去掉的归档内前缀；空 = 自动去掉所有选中条目的共同顶层目录。</summary>
    internal string StripPrefix { get; init; } = string.Empty;

    /// <summary>落盘时在 <c>extras[].target</c> 下面再套一层子目录（例如 <c>Streamline</c>）。</summary>
    internal string Dir { get; init; } = string.Empty;

    /// <summary><c>kind = files</c> 时的单文件清单。</summary>
    internal IReadOnlyList<RepositoryExtraFile> Files { get; init; } = [];

    internal bool IsUsable => Url.Length > 0 || Files.Any(file => file.Url.Length > 0);
}

/// <summary><c>extras[].source.files[]</c>：一个要单独下载的文件。</summary>
internal sealed class RepositoryExtraFile
{
    internal string Url { get; init; } = string.Empty;

    /// <summary>落盘文件名；空 = 取 URL 最后一段。</summary>
    internal string Name { get; init; } = string.Empty;

    /// <summary>在 <c>source.dir</c> 下面再套一层子目录；空 = 直接放。</summary>
    internal string Dir { get; init; } = string.Empty;

    /// <summary>这个文件的 SHA-256（hex）；空 = 不校验。</summary>
    internal string Sha256 { get; init; } = string.Empty;

    /// <summary>登记的文件字节数；只用于日志，缺省 0 = 不检查。</summary>
    internal long SizeBytes { get; init; }

    /// <summary>落盘文件名：声明的 name 优先，否则取 URL 最后一段（去掉查询串）。</summary>
    internal string FileName => Name.Length > 0 ? Name : FileNameOf(Url);

    private static string FileNameOf(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
            return string.Empty;
        string name = Path.GetFileName(uri.AbsolutePath);
        return name.Length > 0 ? Uri.UnescapeDataString(name) : string.Empty;
    }
}
/// <summary>version.json 的 <c>shaderCache</c> 契约；<see cref="RepositoryShaderCache.Supported"/> 为 false 时整块不参与。</summary>
internal sealed class RepositoryShaderCache
{
    internal bool Supported { get; init; }
    internal string SettingKey { get; init; } = string.Empty;
    internal string EnvironmentVariable { get; init; } = string.Empty;
    internal string DefaultPath { get; init; } = string.Empty;
    internal RepositoryPrecompileSpec? Precompile { get; init; }
}

internal sealed class RepositoryRecord
{
    internal string Repo { get; init; } = string.Empty;

    /// <summary>
    /// 兼容字段：等于 <see cref="Categories"/> 的第一个。旧代码只看这一个，别再往它上面加逻辑。
    /// </summary>
    internal string Category { get; init; } = string.Empty;

    /// <summary>
    /// 这个仓库适配的所有品牌（Nvidia / AMD / Intel，按这个顺序）。
    ///
    /// 以前只存一个字符串，于是「NVIDIA 和 AMD 都能跑」的仓库只能挑一个标，
    /// 用户看到 AMD 标签就以为 N 卡装不了（或者反过来）。现在目录里的
    /// <c>gpuVendor</c> 仍可能是单值，但 <c>builds[].gpuCompatibility.vendors</c>
    /// 本来就分构建写清楚了，两边并起来才是真实情况。
    /// </summary>
    internal IReadOnlyList<string> Categories { get; init; } = [];

    internal string Icon { get; init; } = string.Empty;
    internal IReadOnlyDictionary<string, string> Titles { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyDictionary<string, string> Descriptions { get; init; } = new Dictionary<string, string>();
    internal IReadOnlyList<RepositoryVersion> Versions { get; init; } = [];

    internal string Title(string locale) => Pick(Titles, locale) ?? Repo;
    internal string Description(string locale) => Pick(Descriptions, locale) ?? string.Empty;

    private static string? Pick(IReadOnlyDictionary<string, string> map, string locale)
    {
        foreach (string key in new[] { locale, "zh-CN", "en", "ja", "zh-TW" })
            if (map.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value))
                return value;
        return null;
    }
}

internal sealed class RepositoryCatalog
{
    internal IReadOnlyList<RepositoryRecord> Repositories { get; init; } = [];

    internal IEnumerable<(RepositoryRecord Repo, RepositoryVersion Version, RepositoryBuild Build)> Builds()
    {
        foreach (var repo in Repositories)
            foreach (var version in repo.Versions)
                foreach (var build in version.Builds)
                    yield return (repo, version, build);
    }

    internal RepositoryRecord? Find(string repo) =>
        Repositories.FirstOrDefault(item => string.Equals(item.Repo, repo, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Tolerant parser for <c>https://api.ramirinko.top/repos</c>. Unknown fields are
    /// ignored, unusable builds are dropped, and a broken entry never hides the rest.
    /// </summary>
    internal static RepositoryCatalog Parse(string json)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"仓库目录不是有效 JSON：{error.Message}", error);
        }

        JsonArray? list = root switch
        {
            JsonArray array => array,
            JsonObject obj when obj["repos"] is JsonArray repos => repos,
            _ => null,
        };
        if (list is null)
            throw new InvalidDataException("仓库目录缺少 repos 数组");

        var repositories = new List<RepositoryRecord>();
        foreach (JsonNode? node in list)
        {
            if (node is not JsonObject item)
                continue;
            string repo = Text(item["repo"]);
            if (!Regex.IsMatch(repo, @"^[\w.-]+/[\w.-]+$", RegexOptions.CultureInvariant))
                continue;

            var versions = new List<RepositoryVersion>();
            if (item["versions"] is JsonArray versionNodes)
            {
                foreach (JsonNode? versionNode in versionNodes)
                {
                    if (versionNode is not JsonObject versionObject)
                        continue;
                    var builds = ParseBuilds(versionObject);
                    if (builds.Count == 0)
                        continue;
                    versions.Add(new RepositoryVersion
                    {
                        Name = Text(versionObject["name"]),
                Label = Text(versionObject["label"]),
                        BuiltAt = Text(versionObject["builtAt"]),
                        Builds = builds,
                        // version.json 契约：设置表、启动、着色器缓存、入口点。
                        // 缺字段一律当"不支持"，坏条目不影响其它版本。
                        Settings = ParseSettings(versionObject["settings"]),
                        Launch = ParseLaunch(versionObject["launch"]),
                        ShaderCache = ParseShaderCache(versionObject["shaderCache"]),
                        Extras = ParseExtras(versionObject["extras"]),
                        Executable = versionObject["executable"] is JsonObject versionExecutable
                            ? BuildAsset(versionExecutable)
                            : null,
                    });
                }
            }
            if (versions.Count == 0)
                continue;

            // 品牌 = 目录声明的（gpuVendor/category，可能是 "nvidia, amd" 这种）∪ 各构建声明的 vendors。
            // 取并集而不是挑一个：一个仓库同时发 N 卡和 A 卡构建是很常见的，
            // 只标一个会让另一边的用户以为装不了。
            var declared = NormalizeCategories(Text(item["gpuVendor"]) is { Length: > 0 } vendor
                ? vendor
                : Text(item["category"]));
            var fromBuilds = versions
                .SelectMany(version => version.Builds)
                .SelectMany(build => build.Vendors)
                .Select(NormalizeCategory)
                .Where(name => name.Length > 0);
            var categories = declared
                .Concat(fromBuilds)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => Array.IndexOf(RepositoryBuildMatcher.VendorOrder, name) is var index && index >= 0
                    ? index
                    : int.MaxValue)
                .ThenBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            repositories.Add(new RepositoryRecord
            {
                Repo = repo,
                Category = categories.FirstOrDefault() ?? string.Empty,
                Categories = categories,
                Icon = Text(item["icon"]),
                Titles = LocaleMap(item["title"]),
                Descriptions = LocaleMap(item["description"]),
                Versions = versions,
            });
        }
        return new RepositoryCatalog { Repositories = repositories };
    }

    private static List<RepositoryBuild> ParseBuilds(JsonObject version)
    {
        var builds = new List<RepositoryBuild>();
        if (version["builds"] is JsonArray declared)
        {
            foreach (JsonNode? node in declared)
            {
                if (node is not JsonObject build)
                    continue;
                RepositoryBuild? parsed = ParseBuild(build, Text(build["id"]), build["label"]);
                if (parsed is not null)
                    builds.Add(parsed);
            }
        }
        if (builds.Count == 0 && version["executable"] is JsonObject legacy)
        {
            RepositoryBuild? single = ParseBuild(version, "default", version["title"]);
            if (single is not null)
                builds.Add(single);
        }
        return builds;
    }

    private static RepositoryBuild? ParseBuild(JsonObject build, string id, JsonNode? label)
    {
        if (build["executable"] is not JsonObject executable)
            return null;
        string assetId = Text(executable["assetId"]);
        string fileName = Text(executable["fileName"]);
        long size = Number(executable["sizeBytes"]);
        if (assetId.Length == 0 || fileName.Length == 0 || size <= 0)
            return null;
        if (fileName.IndexOfAny(['\\', '/', ':', '\0']) >= 0)
            return null;
        string sha = Text(executable["sha256"]).ToLowerInvariant();
        if (sha.Length > 0 && !Regex.IsMatch(sha, "^[a-f0-9]{64}$", RegexOptions.CultureInvariant))
            sha = string.Empty;

        JsonObject compatibility = build["gpuCompatibility"] as JsonObject ?? [];
        return new RepositoryBuild
        {
            Id = id.Length > 0 ? id : "default",
            Labels = label is JsonObject map ? LocaleMap(map) : new Dictionary<string, string>(),
            Vendors = Strings(compatibility["vendors"]),
            Architectures = Strings(compatibility["architectures"]),
            Models = Strings(compatibility["models"]),
            Requires = Strings(build["requires"]),
            Asset = BuildAsset(executable),
        };
    }

    /// <summary>assetId / fileName / size / sha256 + entryPoint / storagePath / configFile 的容错解析。</summary>
    private static RepositoryBuildAsset BuildAsset(JsonObject executable) => new()
    {
        AssetId = Text(executable["assetId"]),
        FileName = SafeFileName(Text(executable["fileName"])),
        SizeBytes = Number(executable["sizeBytes"]),
        Sha256 = Text(executable["sha256"]).ToLowerInvariant(),
        EntryPoint = SafeRelative(Text(executable["entryPoint"])),
        StoragePath = SafeRelative(Text(executable["storagePath"])),
        ConfigFile = SafeRelative(Text(executable["configFile"])),
    };

    /// <summary>落盘用的文件名：不带目录分隔符、不带盘符、不是 "." / ".."；不合法一律清空。</summary>
    private static string SafeFileName(string value)
    {
        if (value.IndexOfAny(['\\', '/', ':', '\0']) >= 0)
            return string.Empty;

        string name = value.Trim();
        return name is "" or "." or ".." ? string.Empty : name;
    }

    /// <summary>
    /// 目录内相对路径（entryPoint / storagePath / configFile）：拒绝绝对路径、盘符、控制字符与 ".." 段。
    /// 不合法直接清空，消费方会把它当成"不支持"而不是拿着越界路径去启动。
    /// </summary>
    private static string SafeRelative(string value)
    {
        if (value.Length == 0)
            return string.Empty;
        if (value.IndexOfAny([':', '\0']) >= 0)
            return string.Empty;
        if (value[0] is '/' or '\\' || Path.IsPathRooted(value))
            return string.Empty;

        foreach (string part in value.Replace('\\', '/').Split('/'))
        {
            if (part.Length == 0 || part == "..")
                return string.Empty;
        }

        return value;
    }

    /// <summary>settings[]：缺 key/type 的条目直接丢掉，坏条目不影响整表。</summary>
    /// <summary>
    /// version.json 的 <c>extras[]</c>；坏的条目直接跳过，不影响启动。
    /// 每条要么有 <c>command</c>（端口自己下），要么有可用的 <c>source</c>（启动器代下）。
    /// </summary>
    private static IReadOnlyList<RepositoryExtra> ParseExtras(JsonNode? node)
    {
        if (node is not JsonArray array)
            return [];

        var extras = new List<RepositoryExtra>();
        foreach (JsonNode? entry in array)
        {
            if (entry is not JsonObject item)
                continue;
            string id = Text(item["id"]);
            string target = Text(item["target"]);
            IReadOnlyList<string> command = Strings(item["command"]);
            RepositoryExtraSource? source = ParseExtraSource(item["source"]);
            if (id.Length == 0 || target.Length == 0 || (command.Count == 0 && source is not { IsUsable: true }))
                continue;

            extras.Add(new RepositoryExtra
            {
                Id = id,
                Titles = LocaleMap(item["title"]),
                Bodies = LocaleMap(item["body"]),
                Downloading = LocaleMap(item["downloading"]),
                Target = target,
                Marker = Text(item["marker"]),
                Command = command,
                Source = source,
                SettingKey = Text(item["settingKey"]),
                SkipWhen = Strings(item["skipWhen"]),
            });
        }
        return extras;
    }

    /// <summary>
    /// <c>extras[].source</c>：启动器代下的声明。写成"认得就收、认不得就当没写"，
    /// 这样以后加字段不会让老启动器读不出整条 extras。
    /// </summary>
    private static RepositoryExtraSource? ParseExtraSource(JsonNode? node)
    {
        if (node is not JsonObject item)
            return null;

        string kind = Text(item["kind"]).ToLowerInvariant();
        if (kind.Length == 0)
            kind = "zip";

        var files = new List<RepositoryExtraFile>();
        if (item["files"] is JsonArray fileArray)
        {
            foreach (JsonNode? entry in fileArray)
            {
                if (entry is not JsonObject file)
                    continue;
                string url = Text(file["url"]);
                if (url.Length == 0)
                    continue;
                files.Add(new RepositoryExtraFile
                {
                    Url = url,
                    Name = Text(file["name"]),
                    Dir = Text(file["dir"]),
                    Sha256 = Text(file["sha256"]).ToLowerInvariant(),
                    SizeBytes = Number(file["sizeBytes"]),
                });
            }
        }

        var source = new RepositoryExtraSource
        {
            Kind = kind,
            Url = Text(item["url"]),
            SizeBytes = Number(item["sizeBytes"]),
            Sha256 = Text(item["sha256"]).ToLowerInvariant(),
            Entries = Strings(item["entries"]),
            KeepLayout = !IsFalse(item["keepLayout"]),
            StripPrefix = Text(item["stripPrefix"]).Replace('\\', '/').Trim('/'),
            Dir = Text(item["dir"]).Replace('\\', '/').Trim('/'),
            Files = files,
        };
        return source.IsUsable ? source : null;
    }

    /// <summary>缺省 true，只有显式 false / 0 / "false" 才算关掉。</summary>
    private static bool IsFalse(JsonNode? node)
    {
        if (node is not JsonValue value)
            return false;
        if (value.TryGetValue(out bool flag))
            return !flag;
        if (value.TryGetValue(out double number))
            return number == 0;
        if (!value.TryGetValue(out string? text) || string.IsNullOrWhiteSpace(text))
            return false;
        string trimmed = text.Trim();
        return trimmed == "0" || string.Equals(trimmed, "false", StringComparison.OrdinalIgnoreCase);
    }
    private static IReadOnlyList<RepositorySetting> ParseSettings(JsonNode? node)
    {
        if (node is not JsonArray array)
            return [];

        var settings = new List<RepositorySetting>();
        foreach (JsonNode? entry in array)
        {
            if (entry is not JsonObject item)
                continue;
            string key = Text(item["key"]);
            if (key.Length == 0)
                continue;

            JsonObject apply = item["apply"] as JsonObject ?? [];
            settings.Add(new RepositorySetting
            {
                Key = key,
                Labels = LocaleMap(item["label"]),
                Type = Text(item["type"]),
                DefaultValue = LauncherVersionContract.NormalizeDefault(item["default"]),
                Options = Strings(item["options"]),
                Min = OptionalNumber(item["min"]),
                Max = OptionalNumber(item["max"]),
                Step = OptionalNumber(item["step"]),
                Apply = new RepositorySettingApply
                {
                    Kind = Text(apply["kind"]),
                    Name = Text(apply["name"]),
                    Value = Text(apply["value"]),
                },
            });
        }
        return settings;
    }

    /// <summary>launch 契约：字段缺失就是空契约，调用方据此回落到适配器或直接报错。</summary>
    private static RepositoryLaunchSpec ParseLaunch(JsonNode? node)
    {
        if (node is not JsonObject launch)
            return new RepositoryLaunchSpec();

        return new RepositoryLaunchSpec
        {
            WorkingDirectory = Text(launch["workingDirectory"]),
            Executable = Text(launch["executable"]),
            Arguments = Strings(launch["arguments"]),
            Environment = StringMap(launch["environment"]),
        };
    }

    /// <summary>shaderCache 契约：supported 为假或缺失时整块当不支持。</summary>
    private static RepositoryShaderCache ParseShaderCache(JsonNode? node)
    {
        if (node is not JsonObject cache)
            return new RepositoryShaderCache();

        RepositoryPrecompileSpec? precompile = cache["precompile"] is JsonObject preload
            ? new RepositoryPrecompileSpec
            {
                Arguments = Strings(preload["arguments"]),
                WorkingDirectory = Text(preload["workingDirectory"]),
                Environment = StringMap(preload["environment"]),
                RequireBeforeLaunch = preload["requireBeforeLaunch"] is JsonValue req && req.TryGetValue(out bool required) && required,
            }
            : null;

        return new RepositoryShaderCache
        {
            Supported = cache["supported"] is JsonValue flag && flag.TryGetValue(out bool supported) && supported,
            SettingKey = Text(cache["settingKey"]),
            EnvironmentVariable = Text(cache["environmentVariable"]),
            DefaultPath = Text(cache["defaultPath"]),
            Precompile = precompile,
        };
    }

    private static IReadOnlyDictionary<string, string> StringMap(JsonNode? node)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (node is JsonObject obj)
        {
            foreach ((string key, JsonNode? value) in obj)
            {
                string text = Text(value);
                if (key.Length > 0 && text.Length > 0)
                    map[key] = text;
            }
        }
        return map;
    }

    private static double? OptionalNumber(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue(out double number) && double.IsFinite(number) ? number : null;

    private static IReadOnlyList<string> Strings(JsonNode? node)
    {
        if (node is not JsonArray array)
            return [];
        return array.Select(item => Text(item)).Where(value => value.Length > 0).ToArray();
    }

    private static IReadOnlyDictionary<string, string> LocaleMap(JsonNode? node)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (node is JsonObject obj)
        {
            foreach ((string key, JsonNode? value) in obj)
            {
                string text = Text(value);
                if (text.Length > 0)
                    map[key] = text;
            }
        }
        else if (node is JsonValue value)
        {
            string text = Text(value);
            if (text.Length > 0)
                map["zh-CN"] = text;
        }
        return map;
    }

    private static string Text(JsonNode? node) => node is JsonValue value && value.TryGetValue(out string? text)
        ? text ?? string.Empty
        : string.Empty;

    private static long Number(JsonNode? node)
    {
        if (node is not JsonValue value)
            return 0;
        if (value.TryGetValue(out long number))
            return number;
        if (value.TryGetValue(out double real) && real > 0 && real < long.MaxValue)
            return (long)real;
        return 0;
    }

    /// <summary>
    /// 把 "NVIDIA, AMD"、"nvidia/amd"、"nvidia amd" 这类多值串拆成规范化的品牌集合。
    /// 目录里目前是单值，但允许写成多值，省得以后还要改解析。
    /// </summary>
    private static List<string> NormalizeCategories(string raw)
    {
        var result = new List<string>();
        if (raw.Length == 0)
            return result;
        foreach (string piece in raw.Split([',', '/', ';', '|', ' ', '+'], StringSplitOptions.RemoveEmptyEntries))
        {
            string normalized = NormalizeCategory(piece);
            if (normalized.Length > 0 && !result.Contains(normalized, StringComparer.OrdinalIgnoreCase))
                result.Add(normalized);
        }
        return result;
    }

    private static string NormalizeCategory(string raw)
    {
        string lower = raw.Trim().ToLowerInvariant();
        if (lower.Contains("nvidia")) return "Nvidia";
        if (lower.Contains("amd") || lower.Contains("radeon")) return "AMD";
        if (lower.Contains("intel")) return "Intel";
        return string.Empty;
    }
}

/// <summary>One locally present display adapter, as far as the launcher can tell.</summary>
internal sealed record GpuAdapter(string Vendor, string Model, string Architecture, string Name)
{
    internal long DedicatedMemoryMiB { get; init; }
    internal string DriverVersion { get; init; } = string.Empty;

    internal static GpuAdapter Unknown(string name) => new(string.Empty, string.Empty, string.Empty, name);
}

internal sealed record RepositoryBuildMatch(RepositoryBuild Build, int Score, string Reason)
{
    internal const int ModelMatch = 3;
    internal const int ArchitectureMatch = 2;
    internal const int VendorMatch = 1;
    internal const int Unrestricted = 0;
}

internal static class RepositoryBuildMatcher
{
    internal static readonly string[] VendorOrder = ["Nvidia", "AMD", "Intel"];

    /// <summary>
    /// Picks the most specific compatible build: exact model first, then
    /// architecture, then vendor, then an unrestricted build. Returns null when
    /// nothing is compatible, so the caller can ask instead of guessing.
    /// </summary>
    internal static RepositoryBuildMatch? Select(IReadOnlyList<RepositoryBuild> builds,
        IReadOnlyList<GpuAdapter> adapters)
    {
        RepositoryBuildMatch? best = null;
        foreach (RepositoryBuild build in builds)
        {
            int score = Score(build, adapters);
            if (score < 0)
                continue;
            if (best is null || score > best.Score)
                best = new RepositoryBuildMatch(build, score, Reason(build, score));
        }
        return best;
    }

    internal static bool IsCompatible(RepositoryBuild build, IReadOnlyList<GpuAdapter> adapters) =>
        Score(build, adapters) >= 0;

    /// <summary>
    /// 版本级兼容判定：只要该版本至少有一个适配本机显卡的构建就算兼容；
    /// 没有声明任何构建的旧版条目按兼容处理。
    /// </summary>
    internal static bool IsVersionCompatible(RepositoryVersion version, IReadOnlyList<GpuAdapter> adapters) =>
        version.Builds.Count == 0 || Select(version.Builds, adapters) is not null;

    /// <summary>按本机显卡过滤可用版本；<paramref name="alwaysInclude"/> 可用于保留已安装版本。</summary>
    internal static IReadOnlyList<RepositoryVersion> FilterCompatibleVersions(
        IReadOnlyList<RepositoryVersion> versions,
        IReadOnlyList<GpuAdapter> adapters,
        Func<RepositoryVersion, bool>? alwaysInclude = null)
    {
        if (versions.Count == 0)
            return versions;

        var filtered = new List<RepositoryVersion>(versions.Count);
        foreach (RepositoryVersion version in versions)
        {
            if ((alwaysInclude is not null && alwaysInclude(version)) || IsVersionCompatible(version, adapters))
                filtered.Add(version);
        }
        return filtered;
    }

    /// <summary>
    /// 按「仓库页选中的显卡牌子」判定一个构建是否可选：构建没声明牌子（通用包）算可选，
    /// 声明了就和选中的牌子取交集。
    /// <para>和 <see cref="Score"/> 的区别：这里不看本机实测适配器，也不看架构/型号限制 ——
    /// 玩家把牌子切到 AMD 是想看 AMD 的构建，不是想被本机的 NVIDIA 卡拦住。</para>
    /// </summary>
    internal static bool MatchesSelectedVendors(RepositoryBuild build, IReadOnlyList<string> vendors)
    {
        if (vendors.Count == 0 || build.Vendors.Count == 0)
            return true;
        foreach (string vendor in build.Vendors)
            if (vendors.Contains(vendor, StringComparer.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>
    /// 版本级筛选：按选中的牌子，而不是本机实测适配器。<paramref name="alwaysInclude"/> 用来保留
    /// 已安装版本 —— 换了牌子不该让已经装好的那个从列表里消失。
    /// </summary>
    internal static IReadOnlyList<RepositoryVersion> FilterVersionsByVendors(
        IReadOnlyList<RepositoryVersion> versions,
        IReadOnlyList<string> vendors,
        Func<RepositoryVersion, bool>? alwaysInclude = null)
    {
        if (versions.Count == 0 || vendors.Count == 0)
            return versions;

        var filtered = new List<RepositoryVersion>(versions.Count);
        foreach (RepositoryVersion version in versions)
        {
            if ((alwaysInclude is not null && alwaysInclude(version)) ||
                version.Builds.Count == 0 ||
                version.Builds.Any(build => MatchesSelectedVendors(build, vendors)))
                filtered.Add(version);
        }
        return filtered;
    }

    /// <summary>
    /// 同一个版本里挑一个默认构建：按选中的牌子顺序找专属构建，找不到就退到通用构建，
    /// 再不行用第一个。返回 null 表示不用替玩家挑。
    /// </summary>
    internal static RepositoryBuild? SelectByVendors(IReadOnlyList<RepositoryBuild> builds,
        IReadOnlyList<string> vendors)
    {
        if (builds.Count == 0)
            return null;

        foreach (string vendor in vendors)
            foreach (RepositoryBuild build in builds)
                if (build.Vendors.Contains(vendor, StringComparer.OrdinalIgnoreCase))
                    return build;

        foreach (RepositoryBuild build in builds)
            if (build.IsUnrestricted)
                return build;

        return null;
    }

    /// <summary>-1 when no adapter can run this build, otherwise the specificity score.</summary>
    internal static int Score(RepositoryBuild build, IReadOnlyList<GpuAdapter> adapters)    {
        if (adapters.Count == 0)
            return build.IsUnrestricted ? RepositoryBuildMatch.Unrestricted : -1;
        int best = -1;
        foreach (GpuAdapter adapter in adapters)
        {
            if (build.Vendors.Count > 0 && !build.Vendors.Contains(adapter.Vendor, StringComparer.OrdinalIgnoreCase))
                continue;
            int score = build.Vendors.Count > 0 ? RepositoryBuildMatch.VendorMatch : RepositoryBuildMatch.Unrestricted;
            if (build.Architectures.Count > 0)
            {
                if (adapter.Architecture.Length == 0 ||
                    !build.Architectures.Contains(adapter.Architecture, StringComparer.OrdinalIgnoreCase))
                    continue;
                score = RepositoryBuildMatch.ArchitectureMatch;
            }
            if (build.Models.Count > 0)
            {
                if (adapter.Model.Length == 0 || !MatchesModel(build.Models, adapter.Model))
                    continue;
                score = RepositoryBuildMatch.ModelMatch;
            }
            best = Math.Max(best, score);
        }
        return best;
    }

    private static bool MatchesModel(IReadOnlyList<string> models, string model) =>
        models.Any(candidate => model.Contains(candidate, StringComparison.OrdinalIgnoreCase) ||
                                candidate.Contains(model, StringComparison.OrdinalIgnoreCase));

    private static string Reason(RepositoryBuild build, int score) => score switch
    {
        RepositoryBuildMatch.ModelMatch => "model",
        RepositoryBuildMatch.ArchitectureMatch => "architecture",
        RepositoryBuildMatch.VendorMatch => "vendor",
        _ => "universal",
    };
}

/// <summary>Rolling download quota reported by the console endpoint.</summary>
internal sealed record RepositoryQuota(string Scope, long LimitBytes, long RemainingBytes, string ResetAt)
{
    internal static RepositoryQuota? Parse(string json)
    {
        try
        {
            JsonNode? root = JsonNode.Parse(json);
            JsonNode? quota = root is JsonObject obj && obj["quota"] is JsonObject inner ? inner : root;
            if (quota is not JsonObject source)
                return null;
            long limit = Number(source["limitBytes"]);
            long remaining = Number(source["remainingBytes"]);
            if (limit <= 0)
                return null;
            return new RepositoryQuota(
                (source["scope"]?.GetValue<string>() ?? string.Empty),
                limit,
                Math.Max(0, remaining),
                source["resetAt"]?.GetValue<string>() ?? string.Empty);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }

        static long Number(JsonNode? node) =>
            node is JsonValue value && value.TryGetValue(out long number) ? number : 0;
    }
}

/// <summary>The account's rolling download window is used up.</summary>
internal sealed class RepositoryQuotaException : Exception
{
    internal RepositoryQuotaException(int retryAfterSeconds, RepositoryQuota? quota, string message)
        : base(message)
    {
        RetryAfterSeconds = retryAfterSeconds;
        Quota = quota;
    }

    internal int RetryAfterSeconds { get; }
    internal RepositoryQuota? Quota { get; }
}

/// <summary>The launcher token is missing, expired or revoked.</summary>
internal sealed class RepositoryAuthorizationException : Exception
{
    internal RepositoryAuthorizationException(string message) : base(message) { }
}

internal readonly record struct RepositoryDownloadOutcome(string File, long Bytes, bool Reused);

/// <summary>
/// Downloads one build from the console endpoint. Resume, quota and hash handling
/// live here so the UI only reports progress.
/// </summary>
internal sealed class RepositoryDownloader
{
    internal const string ConsoleBase = "https://console.vi.ramirinko.top";
    internal const string CatalogUrl = "https://api.ramirinko.top/repos";

    /// <summary>
    /// 仓库目录的调试覆盖（与主题目录的 <c>LAUNCHER_THEME_CATALOG_URL</c> 同一个套路）。
    /// 为什么要有：契约里的新字段（<c>extras[].source</c> 之类）得先在本地试过再发到服务器，
    /// 否则"改了契约但启动器读不出来"只能靠用户踩。
    /// </summary>
    internal const string CatalogUrlVariable = "LAUNCHER_REPOSITORY_CATALOG_URL";

    private readonly HttpClient _client;

    private readonly string _consoleBase;
    private readonly string _catalogUrl;

    internal RepositoryDownloader(HttpClient client, string consoleBase = ConsoleBase, string catalogUrl = CatalogUrl)
    {
        _client = client;
        _consoleBase = consoleBase.TrimEnd('/');
        // 只在用默认目录地址时才看覆盖值：测试和别的调用方显式传了地址，就不该被环境变量带走。
        string configured = string.Equals(catalogUrl, CatalogUrl, StringComparison.Ordinal) && AllowCatalogOverride
            ? Environment.GetEnvironmentVariable(CatalogUrlVariable)?.Trim() ?? string.Empty
            : string.Empty;
        _catalogUrl = configured.Length > 0 ? configured : catalogUrl;
    }

    /// <summary>
    /// 目录地址覆盖只在调试构建里默认开启；Release 构建必须显式设
    /// <c>LAUNCHER_ALLOW_CATALOG_OVERRIDE=1</c> 才生效，免得"改个环境变量就能换仓库源"成为出厂能力。
    /// </summary>
    private static bool AllowCatalogOverride
    {
        get
        {
            string? flag = Environment.GetEnvironmentVariable("LAUNCHER_ALLOW_CATALOG_OVERRIDE");
#if DEBUG
            return flag != "0";
#else
            return flag == "1";
#endif
        }
    }

    internal Uri DownloadUri(string assetId) =>
        new($"{_consoleBase}/api/launcher/downloads/{Uri.EscapeDataString(assetId)}");

    internal async Task<RepositoryQuota?> QuotaAsync(string? accessToken, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{_consoleBase}/api/launcher/quota");
        Authorize(request, accessToken);
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellation)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new RepositoryAuthorizationException("启动器授权已失效，请重新登录");
        string body = await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"额度查询失败 HTTP {(int)response.StatusCode}", null, response.StatusCode);
        return RepositoryQuota.Parse(body);
    }

    internal async Task<RepositoryCatalog> FetchCatalogAsync(CancellationToken cancellation)
    {
        using var response = await _client.GetAsync(_catalogUrl, cancellation).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"仓库目录不可用 HTTP {(int)response.StatusCode}", null, response.StatusCode);
        string body = await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
        return RepositoryCatalog.Parse(body);
    }

    /// <summary>
    /// Downloads <paramref name="asset"/> into <paramref name="directory"/>. An already
    /// verified copy is reused; an interrupted transfer resumes from its <c>.part</c>.
    /// </summary>
    internal async Task<RepositoryDownloadOutcome> DownloadAsync(RepositoryBuildAsset asset, string directory,
        string? accessToken, IProgress<(long Received, long Total)>? progress, CancellationToken cancellation)
    {
        if (!asset.IsUsable)
            throw new InvalidDataException("构建缺少可下载资产");
        // 仓库位置没定（没选游戏目录、也没显式指定）时目录是空串：宁可在这里明确拒绝，
        // 也不要让 Directory.CreateDirectory("") 抛一个用户看不懂的 ArgumentException。
        // 这里抛 InvalidDataException，是因为所有调用方本来就捕获它（会显示成"下载失败：…"）。
        if (!Path.IsPathFullyQualified(directory))
            throw new InvalidDataException("仓库位置还没定：请先在设置里选择游戏目录");
        // 目录名里的版本号与构建号来自远端目录响应，拼过一层之后再做一次落地校验，
        // 免得未来新增调用方又把未清洗的字段拼进来。
        string deployRoot = LauncherSettingsStore.Current.EffectivePortsDir;
        if (deployRoot.Length > 0 && !LauncherPaths.TryResolveInside(deployRoot, directory, out _))
            throw new InvalidDataException("仓库目录越界：构建的版本或构建号不合法");
        Directory.CreateDirectory(directory);
        string destination = Path.Combine(directory, asset.FileName);
        string part = destination + ".part";

        if (File.Exists(destination))
        {
            var existing = new FileInfo(destination);
            if (existing.Length == asset.SizeBytes && await MatchesAsync(destination, asset.Sha256, cancellation)
                    .ConfigureAwait(false))
                return new RepositoryDownloadOutcome(destination, existing.Length, true);
            File.Delete(destination);
        }

        long start = 0;
        if (File.Exists(part))
        {
            long partial = new FileInfo(part).Length;
            if (partial > 0 && partial < asset.SizeBytes)
                start = partial;
            else
                File.Delete(part);
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, DownloadUri(asset.AssetId));
        Authorize(request, accessToken);
        if (start > 0)
            request.Headers.Range = new RangeHeaderValue(start, null);

        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
            throw new RepositoryAuthorizationException("启动器授权已失效，请重新登录");
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw await QuotaExceededAsync(response, cancellation).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            File.Delete(part);
            throw new InvalidDataException("续传位置已失效，请重新下载");
        }
        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.PartialContent))
            throw new HttpRequestException($"下载失败 HTTP {(int)response.StatusCode}", null, response.StatusCode);

        bool resuming = response.StatusCode == HttpStatusCode.PartialContent && start > 0;
        long total = response.Content.Headers.ContentLength is long length ? length + (resuming ? start : 0) : asset.SizeBytes;
        if (total > 0 && asset.SizeBytes > 0 && total != asset.SizeBytes)
            throw new InvalidDataException($"下载体积 {total} 与目录声明 {asset.SizeBytes} 不一致");

        long received = resuming ? start : 0;
        await using (var target = new FileStream(part, resuming ? FileMode.Append : FileMode.Create, FileAccess.Write,
                         FileShare.None, 81920, useAsync: true))
        {
            await using var source = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            byte[] buffer = new byte[81920];
            int read;
            while ((read = await source.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
                received += read;
                progress?.Report((received, total > 0 ? total : asset.SizeBytes));
            }
        }

        if (asset.SizeBytes > 0 && received != asset.SizeBytes)
            throw new InvalidDataException($"下载不完整：{received}/{asset.SizeBytes} 字节，已保留断点");
        if (!await MatchesAsync(part, asset.Sha256, cancellation).ConfigureAwait(false))
        {
            File.Delete(part);
            throw new InvalidDataException("下载内容校验失败：SHA-256 不匹配");
        }

        File.Move(part, destination, overwrite: true);
        progress?.Report((received, received));
        return new RepositoryDownloadOutcome(destination, received, false);
    }

    private static void Authorize(HttpRequestMessage request, string? accessToken)
    {
        if (string.IsNullOrWhiteSpace(accessToken))
            return;
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
    }

    private static async Task<RepositoryQuotaException> QuotaExceededAsync(HttpResponseMessage response,
        CancellationToken cancellation)
    {
        int retryAfter = 60;
        if (response.Headers.RetryAfter?.Delta is TimeSpan delta && delta.TotalSeconds > 0)
            retryAfter = (int)Math.Ceiling(delta.TotalSeconds);
        else if (response.Headers.RetryAfter?.Date is DateTimeOffset date)
            retryAfter = Math.Max(1, (int)Math.Ceiling((date - DateTimeOffset.UtcNow).TotalSeconds));
        string body = await response.Content.ReadAsStringAsync(cancellation).ConfigureAwait(false);
        RepositoryQuota? quota = RepositoryQuota.Parse(body);
        string message = quota is null
            ? $"下载额度已用尽，约 {retryAfter} 秒后恢复"
            : $"下载额度已用尽（剩余 {FormatBytes(quota.RemainingBytes)}），约 {retryAfter} 秒后恢复";
        return new RepositoryQuotaException(retryAfter, quota, message);
    }

    private static async Task<bool> MatchesAsync(string file, string sha256, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(sha256))
            return true;
        await using var stream = File.OpenRead(file);
        byte[] hash = await SHA256.HashDataAsync(stream, cancellation).ConfigureAwait(false);
        return string.Equals(Convert.ToHexString(hash), sha256, StringComparison.OrdinalIgnoreCase);
    }

    internal static string FormatQuota(RepositoryQuota? quota) => quota is null
        ? string.Empty
        : $"{FormatBytes(quota.RemainingBytes)} / {FormatBytes(quota.LimitBytes)}";

    internal static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB"];
        double value = Math.Max(0, bytes);
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit += 1;
        }
        return unit == 0 ? $"{value:0} {units[unit]}" : $"{value:0.0} {units[unit]}";
    }
}
