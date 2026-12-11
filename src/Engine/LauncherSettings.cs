using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LauncherVI.Engine;

/// <summary>One deployed port, recorded after a successful deploy/adopt/build.</summary>
internal sealed class InstalledPort
{
    public string Repo { get; set; } = string.Empty;
    public string PortDir { get; set; } = string.Empty;
    public string Exe { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string DeployedAt { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public string AdapterId { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;

    /// <summary>Launch contract captured at deploy time, so a later probe cannot change it.</summary>
    public AdapterLaunch? Launch { get; set; }

    /// <summary>Precompile contract captured at deploy time.</summary>
    public AdapterPreload? Preload { get; set; }

    /// <summary>Git branch a source build came from.</summary>
    public string BuildBranch { get; set; } = string.Empty;

    /// <summary>Full commit SHA a source build came from.</summary>
    public string BuildCommit { get; set; } = string.Empty;

    /// <summary><c>git</c> or <c>zip</c>.</summary>
    public string BuildMethod { get; set; } = string.Empty;

    /// <summary><c>repo</c> for an exact recipe, <c>generic</c> for the fallback.</summary>
    public string BuildRecipe { get; set; } = string.Empty;

    public string BuildConfidence { get; set; } = string.Empty;
    public string BuildProfile { get; set; } = string.Empty;
    public string BuildTargetDir { get; set; } = string.Empty;
    public string BuiltAt { get; set; } = string.Empty;

    [JsonIgnore]
    internal bool IsAdopted => string.Equals(Source, "adopt", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    internal bool IsBuilt => string.Equals(Source, "build", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    internal string ExePath => string.IsNullOrWhiteSpace(Exe) ? string.Empty : Path.Combine(PortDir, Exe);
}

/// <summary>A single <c>--set KEY VALUE</c> pair shown on the launch parameters page.</summary>
internal sealed class LaunchSetEntry
{
    public string Name { get; set; } = string.Empty;
    public string Value { get; set; } = "1";
    public bool Enabled { get; set; } = true;
}

internal sealed class LaunchParamsSettings
{
    public string Res { get; set; } = "1440";
    public string Dlss { get; set; } = "quality";
    public int Framegen { get; set; }
    public string FgType { get; set; } = "auto";
    public int Fps { get; set; } = 1000;
    /// <summary>光线追踪档位：off / low / medium / high / ultra。</summary>
    public string RayTracing { get; set; } = "off";
    /// <summary>纹理质量：low / medium / high / ultra。</summary>
    public string TextureQuality { get; set; } = "high";
    /// <summary>垂直同步：off / on / adaptive。</summary>
    public string VSync { get; set; } = "off";
    public bool SeriesS { get; set; }
    /// <summary>
    /// 是否由启动器向端口注入画面与 S/X 模式预设环境变量/参数（并同步 F1 菜单配置文件）。
    /// 默认关闭（Issue #60）：端口环境变量优先级高于游戏内菜单和配置文件，自动注入会锁死游戏内设置；
    /// 用户的附加参数（<see cref="ExtraArgs"/>）与自定义键值（<see cref="ExtraSets"/>）不受此开关限制。
    /// </summary>
    public bool OverrideGameSettings { get; set; }
    public bool FramegenReady { get; set; }
    public List<LaunchSetEntry> ExtraSets { get; set; } = [];
    public List<string> ExtraArgs { get; set; } = [];

    internal LaunchParamsSettings Clone() => new()
    {
        Res = Res,
        Dlss = Dlss,
        Framegen = Framegen,
        FgType = FgType,
        Fps = Fps,
        RayTracing = RayTracing,
        TextureQuality = TextureQuality,
        VSync = VSync,
        SeriesS = SeriesS,
        OverrideGameSettings = OverrideGameSettings,
        FramegenReady = FramegenReady,
        ExtraSets = ExtraSets
            .Where(entry => entry is not null)
            .Select(entry => new LaunchSetEntry
            {
                Name = entry.Name,
                Value = entry.Value,
                Enabled = entry.Enabled,
            }).ToList(),
        ExtraArgs = [.. ExtraArgs],
    };
}

internal sealed class PrecompileSettings
{
    public bool OnLaunch { get; set; } = true;
    public string CacheMode { get; set; } = "perPort";
    /// <summary>旧字段：曾被当成第二套缓存目录，读取时并入 ShaderRoot 后清空。</summary>
    public string CacheDir { get; set; } = string.Empty;
    public int Jobs { get; set; }
    public string Mode { get; set; } = "auto";
    public List<string> ExtraArgs { get; set; } = [];
    /// <summary>
    /// 端口版本变化时是否顺手把着色器缓存整个删掉。
    /// 默认关：缓存是按内容寻址的（文件名就是着色器字节的哈希），该不该失效由端口
    /// 自己按它的翻译器版本判断。启动器按版本号一把清掉，会把本可以复用的几万条
    /// 着色器和管线记录一起删了，表现就是「每次换版本都从零重译」。
    /// </summary>
    public bool ClearOnVersionChange { get; set; }

    /// <summary>默认值迁移标记：升到"预编译默认开启"之后置 1，老配置只迁一次。</summary>
    public int DefaultsVersion { get; set; }

    /// <summary>着色器已经翻译完成的标记：仓库 → "版本|UTC 时间"。启动按钮的小闪电看这里。</summary>
    public Dictionary<string, string> Compiled { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 管线预热记录：仓库 → "版本|尝试次数|UTC 时间"（端口真的产出过则追加 "|warm"）。
    ///
    /// 为什么和 <see cref="Compiled"/> 分两份：着色器翻译跑一次就完事，管线预热却要等端口
    /// 手里有"已知管线"清单 —— 而清单只来自之前运行留下的产物，第一次预热必然是
    /// "0 pipelines known" 然后退出 0。把两件事记成一个状态，就是把"翻译完"当成整体完成，
    /// 管线那一半（几万条）再也补不上。尝试次数一边允许补跑，一边挡住"每次启动都空跑一遍"。
    /// </summary>
    public Dictionary<string, string> PipelineWarm { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 这个版本没有预编译可做：仓库 → 版本。
    /// 契约里 <c>shaderCache.supported=false</c> 且适配器也没声明 preload 时记一笔，
    /// 免得「已编译」标记永远写不进去、启动按钮永远停在「编译着色器」。
    /// 与 <see cref="Compiled"/> 分开：一个是"跑完了"，一个是"没得跑"。
    /// </summary>
    public Dictionary<string, string> Unsupported { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class BuildSettings
{
    public string SourceMode { get; set; } = "auto";
    public int Jobs { get; set; }
    public string TargetDir { get; set; } = string.Empty;
    public bool KeepSource { get; set; }
    public string Rustflags { get; set; } = string.Empty;
    public bool AutoUpdate { get; set; } = true;
}

/// <summary>
/// The cloud archive and the remote adapter manifest are fixed, read-only sources:
/// the launcher no longer ships a cloud settings page, so the endpoints below are
/// constants and any value an older build wrote under <c>cloud</c> is ignored on load.
/// </summary>
internal sealed class CloudSettings
{
    /// <summary>The site's dashboard document; the only archive endpoint in use.</summary>
    private const string DashboardEndpoint = "https://vi.ramirinko.top/api/dashboard";

    /// <summary>How long a cached archive counts as current. Fixed policy, not user-editable.</summary>
    private const int ArchiveTtlMinutes = 360;

    [JsonIgnore]
    public string DashboardUrl => DashboardEndpoint;

    [JsonIgnore]
    public int ManifestTtlMinutes => ArchiveTtlMinutes;

    /// <summary>
    /// Proxy for the git / cargo downloads a source build needs. It follows the 连接 page
    /// (Download scope) instead of a cloud-only field, so there is one place to configure it.
    /// </summary>
    [JsonIgnore]
    public string Proxy
    {
        get
        {
            var (mode, address) = LauncherConnectionRuntime.Settings.ProxyFor(LauncherNetworkScope.Download);
            return mode == LauncherProxyMode.Custom && address is not null ? address.ToString() : string.Empty;
        }
    }
}

internal sealed class UiSettings
{
    public string SelectedRepo { get; set; } = string.Empty;
    public string CustomRepositoryExecutable { get; set; } = string.Empty;
    public string[] CustomRepositoryArguments { get; set; } = [];
    public Dictionary<string, string> CustomRepositoryEnvironment { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool CustomRepositoryPassLaunchParams { get; set; }

    /// <summary>上次在仓库面板里选中的构建日期（版本名，例如 <c>20261203_1</c>）。</summary>
    public string SelectedVersion { get; set; } = string.Empty;

    /// <summary>日志模式：开启时编译着色器与启动游戏都会自动打开运行日志面板。</summary>
    public bool LogMode { get; set; } = true;

    /// <summary>
    /// 界面语言覆盖："" = 跟随系统，其余是 launcher-strings.json 里的语言代码
    /// （zh-CN / zh-Hant / en / ja）。
    /// 为什么留空当"跟随系统"而不是存一台机器的解析结果：系统区域是会变的，
    /// 存解析结果等于把用户钉死在某天的系统设置上。
    /// </summary>
    public string Language { get; set; } = string.Empty;

    /// <summary>
    /// 每个仓库一份启动配置：仓库 → (version.json 的 settings key → 用户选的值)。
    /// 键名与版本契约里的 <c>settings[].key</c> 一致；没有覆盖的项用契约默认值。
    /// </summary>
    public Dictionary<string, Dictionary<string, string>> LaunchProfiles { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);

    public double Scale { get; set; } = 1;
}

internal sealed class SilentOverride
{
    public string Exe { get; set; } = string.Empty;
    public List<string> ArgsTemplate { get; set; } = [];
}

internal sealed class LaunchSettings
{
    public bool Silent { get; set; } = true;
    public Dictionary<string, SilentOverride> SilentOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool SingleInstance { get; set; } = true;
    public bool AutoRetrySeriesS { get; set; } = true;
}

internal sealed class CloneEntry
{
    public string Dir { get; set; } = string.Empty;
    public string Marker { get; set; } = string.Empty;
    public string AddedAt { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
}

/// <summary>One repository that has a newer release than the deployed build.</summary>
internal sealed class UpdateCandidate
{
    public string Repo { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string CurrentVersion { get; set; } = string.Empty;
    public string LatestVersion { get; set; } = string.Empty;

    /// <summary>给人看的版本标签（目录里的自定义版本号）；空串时界面退回 <see cref="CurrentVersion"/>。</summary>
    public string CurrentLabel { get; set; } = string.Empty;

    /// <summary>给人看的版本标签（目录里的自定义版本号）；空串时界面退回 <see cref="LatestVersion"/>。</summary>
    public string LatestLabel { get; set; } = string.Empty;
    public string PublishedAt { get; set; } = string.Empty;
    public string AssetName { get; set; } = string.Empty;
    public string AssetUrl { get; set; } = string.Empty;
    public long AssetSize { get; set; }
}

/// <summary>Result of one update check, persisted so the UI survives a restart.</summary>
internal sealed class UpdateCheckResult
{
    public string CheckedAt { get; set; } = string.Empty;
    public List<UpdateCandidate> Updates { get; set; } = [];
    public int CheckedCount { get; set; }
    public string? Error { get; set; }
}

internal sealed class UpdateSettings
{
    public bool AutoCheck { get; set; } = true;
    public int IntervalMinutes { get; set; } = 60;
    public bool AutoApply { get; set; }

    /// <summary>用户点了「稍后」的版本号；同一版本不再自动弹窗，设置页手动检查仍能看到。</summary>
    public string SkippedTag { get; set; } = string.Empty;

    /// <summary>更新日志从哪个 GitHub 仓库取；默认是启动器自己的发布仓库。</summary>
    public string NotesRepo { get; set; } = "YunxiRamito/LauncherVI";
    public string LastCheckAt { get; set; } = string.Empty;
    public UpdateCheckResult? LastResult { get; set; }
}

internal sealed class SaveSettings
{
    public string Dir { get; set; } = string.Empty;
    public string BackupDir { get; set; } = string.Empty;
    public bool AutoBackup { get; set; } = true;
    public int KeepBackups { get; set; } = 10;
    public string ActiveSlot { get; set; } = string.Empty;
    public Dictionary<string, string> ActiveSlots { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> PendingSlotSources { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool ApplyOnLaunch { get; set; }
}

internal sealed class LaunchStats
{
    public int Launches { get; set; }
    public string LastLaunchAt { get; set; } = string.Empty;
    public string LastPrecompileAt { get; set; } = string.Empty;
}

internal sealed class TelemetrySettings
{
    /// <summary>Privacy consent state: "unset" | "accepted" | "declined".</summary>
    public string ConsentState { get; set; } = "unset";
    public int ConsentVersion { get; set; } = 0;
    public bool StarScoutSynced { get; set; } = false;
}

/// <summary>
/// The launcher settings document.
/// One JSON file under the data directory, written atomically, every value
/// validated on load so a hand-edited file cannot break a launch.
/// </summary>
internal sealed class LauncherSettings
{
    internal const int SchemaVersion = 1;

    public int Schema { get; set; } = SchemaVersion;
    public string GameDir { get; set; } = string.Empty;
    public string GameExe { get; set; } = string.Empty;
    public string DeployRoot { get; set; } = string.Empty;
    public string ShaderRoot { get; set; } = string.Empty;

    public LaunchParamsSettings Params { get; set; } = new();
    /// <summary>可选按仓库独立保存的画面/附加参数；开启独立配置后才会写入，关闭则回落全局 Params。</summary>
    public Dictionary<string, LaunchParamsSettings> RepoParams { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public PrecompileSettings Precompile { get; set; } = new();
    public BuildSettings Build { get; set; } = new();
    public CloudSettings Cloud { get; set; } = new();
    public UiSettings Ui { get; set; } = new();
    public LaunchSettings Launch { get; set; } = new();
    public UpdateSettings Updates { get; set; } = new();
    public SaveSettings Saves { get; set; } = new();

    /// <summary>
    /// 键盘秘技（↑↑↓↓←→←→BA）解锁的本地开发者模式。只影响本机界面（关于页标 DEV），
    /// 不参与更新校验、不上报、也不影响发布包行为。
    /// </summary>
    public bool DeveloperMode { get; set; }

    public Dictionary<string, CloneEntry> Clones { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, InstalledPort> Installed { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> SeenVersions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public LaunchStats Stats { get; set; } = new();
    public TelemetrySettings Telemetry { get; set; } = new();

    /// <summary>
    /// 选过游戏目录了吗？只判「选没选」，不判目录里有没有游戏程序（那是
    /// <see cref="LauncherRuntime.GameReady"/>）。设置页的禁用态与主界面按钮的三态都读这一个判断。
    /// </summary>
    [JsonIgnore]
    internal bool HasGameDirectory => !string.IsNullOrWhiteSpace(GameDir);

    /// <summary>仓库位置的默认值：游戏位置下的 repo 子目录。没选游戏目录就没有默认位置（空串）。</summary>
    internal static string DefaultDeployRootFor(string? gameDir) =>
        string.IsNullOrWhiteSpace(gameDir) ? string.Empty : Path.Combine(gameDir.Trim(), "repo");

    /// <summary>着色器位置的默认值：游戏位置下的 cache 子目录。没选游戏目录就没有默认位置（空串）。</summary>
    internal static string DefaultShaderRootFor(string? gameDir) =>
        string.IsNullOrWhiteSpace(gameDir) ? string.Empty : Path.Combine(gameDir.Trim(), "cache");

    // 仓库位置：留空时默认放在游戏位置下的 repo 子目录；每个项目、每个版本再各自建子目录。
    // 没选游戏目录时既没有"留空默认值"，也不回落到数据目录（<数据目录>\ports 在默认安装下就是
    // C:\Users\…\AppData\Local\LauncherVI\ports）：还没定就是没有路径，落盘前由调用方拦下
    // （LauncherDeploy 的绝对路径检查、RepositoryDownloader 的目录检查）。
    [JsonIgnore]
    internal string EffectivePortsDir => !string.IsNullOrWhiteSpace(DeployRoot)
        ? DeployRoot
        : DefaultDeployRootFor(GameDir);

    // 着色器位置：留空时默认放在游戏位置下的 cache 子目录；没选游戏目录时同样是空。
    // 注意这只是「用户填了什么/沿用的老位置」这一个层面的值：端口真正读写的缓存根由
    // LauncherPrecompile.PortCacheDir 决定（留空时是启动器数据目录下的私有根）。
    // 这里保留旧语义，是因为仓库管理页还要用它把老目录列出来给用户清。
    [JsonIgnore]
    internal string EffectiveShaderDir => !string.IsNullOrWhiteSpace(ShaderRoot)
        ? ShaderRoot
        : DefaultShaderRootFor(GameDir);

    /// <summary>
    /// 选一个游戏目录：清空时只清目录与程序名（已经填过的存储位置不动，重选后照样沿用）；
    /// 选了目录时把「仓库位置 / 着色器位置」里**还没设过**的那两项定位到游戏目录下的默认位置，
    /// 用户手动改过的一律不覆盖。返回是否改动了存储位置（调用方据此决定要不要写盘/刷新）。
    /// </summary>
    internal bool SetGameDirectory(string? gameDir)
    {
        string cleaned = (gameDir ?? string.Empty).Trim();
        GameDir = cleaned;
        GameExe = cleaned.Length > 0 ? LauncherScan.GameExeName : string.Empty;
        if (cleaned.Length == 0)
            return false;

        bool changed = false;
        if (string.IsNullOrWhiteSpace(DeployRoot))
        {
            DeployRoot = DefaultDeployRootFor(cleaned);
            changed = true;
        }
        if (string.IsNullOrWhiteSpace(ShaderRoot))
        {
            ShaderRoot = DefaultShaderRootFor(cleaned);
            changed = true;
        }
        return changed;
    }

    /// <summary>某个项目某个版本的仓库子目录（下载与安装都写在这里）；仓库位置没定时是空串。</summary>
    internal string RepoDirFor(string repo, string version, string buildId)
    {
        string root = EffectivePortsDir;
        return root.Length == 0
            ? string.Empty
            : Path.Combine(root, LauncherPaths.RepoSegment(repo), LauncherPaths.SafeSegment(version), LauncherPaths.SafeSegment(buildId));
    }

    /// <summary>某个项目某个版本的着色器子目录；着色器位置没定时是空串。</summary>
    internal string ShaderDirFor(string repo, string version)
    {
        string root = EffectiveShaderDir;
        return root.Length == 0
            ? string.Empty
            : Path.Combine(root, LauncherPaths.RepoSegment(repo), LauncherPaths.SafeSegment(version));
    }

    /// <summary>某个仓库的启动配置；没存过就返回空表，全部走 version.json 的默认值。</summary>
    internal IReadOnlyDictionary<string, string> LaunchProfileFor(string repo) =>
        repo.Length > 0 && Ui.LaunchProfiles.TryGetValue(repo, out var profile)
            ? profile
            : EmptyLaunchProfile;

    private static readonly IReadOnlyDictionary<string, string> EmptyLaunchProfile =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>这个仓库是否已经选过配置（首次启动前要弹窗让人选）。</summary>
    internal bool HasLaunchProfile(string repo) =>
        repo.Length > 0 && Ui.LaunchProfiles.TryGetValue(repo, out var profile) && profile.Count > 0;

    internal void SaveLaunchProfile(string repo, IReadOnlyDictionary<string, string> values)
    {
        if (repo.Length == 0)
            return;
        var cleaned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in values)
        {
            if (entry.Key.Length > 0 && !string.IsNullOrWhiteSpace(entry.Value))
                cleaned[entry.Key] = entry.Value;
        }
        if (cleaned.Count == 0)
            Ui.LaunchProfiles.Remove(repo);
        else
            Ui.LaunchProfiles[repo] = cleaned;
    }

    internal void ClearLaunchProfile(string repo)
    {
        if (repo.Length > 0)
            Ui.LaunchProfiles.Remove(repo);
    }

    internal static bool SupportsRepoParamsOverride(string? repo) =>
        !string.IsNullOrWhiteSpace(repo) && !string.Equals(repo, LauncherLocalRepository.Id, StringComparison.OrdinalIgnoreCase);

    internal bool HasRepoParamsOverride(string? repo) =>
        SupportsRepoParamsOverride(repo) && RepoParams.ContainsKey(repo!.Trim());

    internal LaunchParamsSettings EffectiveParamsFor(string? repo) =>
        SupportsRepoParamsOverride(repo) && RepoParams.TryGetValue(repo!.Trim(), out var custom) && custom is not null
            ? custom
            : Params;

    internal void SetRepoParamsOverride(string? repo, bool enabled)
    {
        if (!SupportsRepoParamsOverride(repo))
            return;
        string key = repo!.Trim();
        if (enabled)
        {
            if (!RepoParams.ContainsKey(key))
                RepoParams[key] = Params.Clone();
            SyncParamsToLaunchProfile(key);
            return;
        }
        RepoParams.Remove(key);
        SyncParamsToLaunchProfile(key);
    }

    /// <summary>把「设置 → 启动参数」和「画面参数」浮层的改动同步回当前仓库已保存的配置档。</summary>
    internal void SyncParamsToLaunchProfile(string? targetRepo = null)
    {
        string repo = (targetRepo ?? Ui.SelectedRepo).Trim();
        if (repo.Length == 0 || !Ui.LaunchProfiles.TryGetValue(repo, out var profile))
            return;

        var p = EffectiveParamsFor(repo);
        if (profile.ContainsKey("resolution")) profile["resolution"] = p.Res;
        if (profile.ContainsKey("res")) profile["res"] = p.Res;
        if (profile.ContainsKey("dlss")) profile["dlss"] = p.Dlss;
        if (profile.ContainsKey("fsrQuality") && p.Dlss is "quality" or "balanced" or "performance")
            profile["fsrQuality"] = p.Dlss;
        if (profile.ContainsKey("fgType")) profile["fgType"] = p.FgType;
        if (profile.ContainsKey("framegen")) profile["framegen"] = p.Framegen.ToString(CultureInfo.InvariantCulture);
        if (profile.ContainsKey("frameGeneration")) profile["frameGeneration"] = p.Framegen > 0 ? "1" : "0";
        if (profile.ContainsKey("fps")) profile["fps"] = p.Fps.ToString(CultureInfo.InvariantCulture);
        if (profile.ContainsKey("raytracing")) profile["raytracing"] = p.RayTracing;
        if (profile.ContainsKey("textureQuality")) profile["textureQuality"] = p.TextureQuality;
        if (profile.ContainsKey("vsync")) profile["vsync"] = p.VSync;
        if (profile.ContainsKey("seriesS")) profile["seriesS"] = p.SeriesS ? "true" : "false";
        if (profile.ContainsKey("console")) profile["console"] = p.SeriesS ? "series-s" : "series-x";
    }

    /// <summary>仓库选项弹窗确认后，把与通用启动参数对应的字段回写到当前仓库生效的参数集。</summary>
    internal void SyncLaunchProfileToParams(string repo)
    {
        if (repo.Length == 0)
            return;
        if (Ui.SelectedRepo.Length > 0 && !string.Equals(Ui.SelectedRepo, repo, StringComparison.OrdinalIgnoreCase))
            return;
        if (!Ui.LaunchProfiles.TryGetValue(repo, out var profile))
            return;

        var p = EffectiveParamsFor(repo);
        if ((profile.TryGetValue("resolution", out string? res) || profile.TryGetValue("res", out res)) && res.Length > 0)
            p.Res = res switch
            {
                "1920x1080" => "1080",
                "2560x1440" => "1440",
                "3840x2160" => "4k",
                _ => res,
            };
        if ((profile.TryGetValue("dlss", out string? dlss) || profile.TryGetValue("fsrQuality", out dlss)) && dlss.Length > 0)
            p.Dlss = dlss;
        if (profile.TryGetValue("fgType", out string? fgType) && fgType.Length > 0)
            p.FgType = fgType;
        if (profile.TryGetValue("framegen", out string? fg)
            && int.TryParse(fg, NumberStyles.Integer, CultureInfo.InvariantCulture, out int framegen))
        {
            p.Framegen = framegen;
            p.FramegenReady = framegen > 0;
        }
        else if (profile.TryGetValue("frameGeneration", out string? fgOn))
        {
            bool enabled = string.Equals(fgOn, "1", StringComparison.OrdinalIgnoreCase)
                           || string.Equals(fgOn, "true", StringComparison.OrdinalIgnoreCase);
            p.Framegen = enabled ? Math.Max(2, p.Framegen) : 0;
            p.FramegenReady = enabled;
        }
        if (profile.TryGetValue("fps", out string? fpsText)
            && int.TryParse(fpsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fps))
            p.Fps = fps;
        if (profile.TryGetValue("raytracing", out string? rt) && rt.Length > 0)
            p.RayTracing = rt;
        if (profile.TryGetValue("textureQuality", out string? tq) && tq.Length > 0)
            p.TextureQuality = tq;
        if (profile.TryGetValue("vsync", out string? vsync) && vsync.Length > 0)
            p.VSync = vsync;
        if (profile.TryGetValue("seriesS", out string? seriesS))
            p.SeriesS = string.Equals(seriesS, "true", StringComparison.OrdinalIgnoreCase) || seriesS == "1";
        else if (profile.TryGetValue("console", out string? console) && console.Length > 0)
            p.SeriesS = string.Equals(console, "series-s", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>这个仓库的这个版本，着色器是不是已经完整编译过（启动按钮的小闪电看它）。</summary>
    internal bool IsShaderCompiled(string repo, string version) =>
        repo.Length > 0 && version.Length > 0
        && Precompile.Compiled.TryGetValue(repo, out string? marked)
        && marked.StartsWith(version + "|", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 这个版本压根没有预编译这回事（契约里 supported=false、适配器也没有）。
    /// <para>
    /// 必须单独记一笔：不记的话「已编译」标记永远写不进去，启动按钮就永远停在
    /// 「编译着色器」，点了也只是跳过 —— 群友反馈的「卡在编译着色器进不去游戏」就是这个。
    /// 和 <see cref="Compiled"/> 分开放，是因为语义不同：一个是"跑完了"，一个是"没得跑"。
    /// </para>
    /// </summary>
    internal bool IsPrecompileUnsupported(string repo, string version) =>
        repo.Length > 0 && version.Length > 0
        && Precompile.Unsupported.TryGetValue(repo, out string? marked)
        && string.Equals(marked, version, StringComparison.OrdinalIgnoreCase);

    /// <summary>记下「这个版本没有预编译」，让启动判定不再卡在编译阶段。</summary>
    internal void MarkPrecompileUnsupported(string repo, string version)
    {
        if (repo.Length == 0 || version.Length == 0)
            return;
        Precompile.Unsupported[repo] = version;
    }

    /// <summary>着色器可以直接用了：翻译完了，或者压根不需要。</summary>
    internal bool ShadersUsable(string repo, string version) =>
        IsShaderCompiled(repo, version) || IsPrecompileUnsupported(repo, version);

    /// <summary>预编译成功时打标，供启动按钮与后续启动判断。</summary>
    internal void MarkShaderCompiled(string repo, string version)
    {
        if (repo.Length == 0 || version.Length == 0)
            return;
        Precompile.Compiled[repo] = $"{version}|{DateTime.UtcNow:o}";
    }

    /// <summary>切换版本 / 卸载后抹掉标记，避免旧标记冒充新版本的编译结果。</summary>
    internal void ForgetShaderCompiled(string repo, string version = "")
    {
        if (repo.Length == 0)
            return;
        if (version.Length == 0)
        {
            Precompile.Compiled.Remove(repo);
            // 版本未知时一并清掉「无需预热」：新版本可能就带上契约了。
            Precompile.Unsupported.Remove(repo);
            return;
        }
        if (IsShaderCompiled(repo, version))
            Precompile.Compiled.Remove(repo);
        Precompile.Unsupported.Remove(repo);
    }

    /// <summary>
    /// 管线预热最多自动尝试几次。留到 2 是因为补跑要有机会（端口要先被玩过一局才攒得出
    /// 已知管线清单），又不能无限重跑：清单还不存在时每跑一次就是几万条着色器的空转。
    /// </summary>
    internal const int PipelineWarmAttemptLimit = 2;

    /// <summary>
    /// 下一趟「管线预热」记录尝试次数时不计这一趟。由预编译引擎在"缓存目录里没有索引、
    /// 端口因此报 0 pipelines known"时置位，<see cref="RecordPipelineWarmAttempt"/> 读一次就清。
    /// 放在设置这边是为了让记账不必反过来依赖预编译引擎（有几个测试项目只编 Engine 的个别文件）。
    /// </summary>
    internal static bool SkipNextWarmAttemptCredit { get; set; }

    // 记录格式与 Compiled 保持同一路子（"版本|…"），坏串一律当没记过：宁可多试一次，
    // 也不要因为一串手改坏的字符把管线预热永久关掉。格式与判定在 LauncherPipelineWarmup 里
    // （纯逻辑，测试工程直接编它）；这边只负责把它接到设置上。
    private static bool TryParsePipelineWarmMark(string? raw, out LauncherPipelineWarmup.WarmRecord mark) =>
        LauncherPipelineWarmup.WarmRecord.TryParse(raw, out mark);

    private static string EncodePipelineWarmMark(string version, int attempts, bool warmed,
        LauncherPipelineWarmup.IndexStamp index) =>
        new LauncherPipelineWarmup.WarmRecord(version, attempts, warmed, index).Encode();

    /// <summary>端口缓存里那本管线索引现在的指纹（大小 + 写入时间）。</summary>
    internal LauncherPipelineWarmup.IndexStamp CurrentPipelineIndex(string repo) =>
        LauncherPipelineWarmup.IndexStamp.Read(PipelineWarmupDir(repo), LauncherPipelineWarmup.IsLarpRepo(repo));

    /// <summary>上次记账时那本索引的指纹；没记过、换了版本、老格式都是 <c>Unknown</c>。</summary>
    internal LauncherPipelineWarmup.IndexStamp RecordedPipelineIndex(string repo, string version)
    {
        if (repo.Length == 0 || version.Length == 0)
            return LauncherPipelineWarmup.IndexStamp.Unknown;
        return Precompile.PipelineWarm.TryGetValue(repo, out string? raw)
               && TryParsePipelineWarmMark(raw, out var mark)
               && string.Equals(mark.Version, version, StringComparison.OrdinalIgnoreCase)
            ? mark.Index
            : LauncherPipelineWarmup.IndexStamp.Unknown;
    }

    /// <summary>端口的管线目录（Darner/VIctory 在 <c>pipelines</c> 子目录；larp 通过 <c>LARP_PIPELINE_CACHE_DIR</c> 直接落在缓存根）。</summary>
    internal string PipelineWarmupDir(string repo) =>
        LauncherPipelineWarmup.IsLarpRepo(repo)
            ? LauncherPrecompile.PortCacheDir(this, repo)
            : Path.Combine(LauncherPrecompile.PortCacheDir(this, repo), "pipelines");

    /// <summary>
    /// 这个仓库的这个版本，端口是不是真的产出过管线（与着色器翻译无关）。
    /// <para>
    /// 只有「打过 warm 标、且当时的索引指纹和现在一样」才算。索引变了（又玩了一局、
    /// 解锁了新管线）就不算 —— 那种情况本就该再补一次。老格式的记录没有指纹，
    /// 一律当没预热过：它们那个 warm 标就是「目录里有非空文件」这条坏判据打上去的。
    /// </para>
    /// </summary>
    internal bool IsPipelineWarm(string repo, string version)
    {
        if (repo.Length == 0 || version.Length == 0)
            return false;
        return Precompile.PipelineWarm.TryGetValue(repo, out string? raw)
               && TryParsePipelineWarmMark(raw, out var mark)
               && mark.IsWarmFor(version, CurrentPipelineIndex(repo));
    }

    /// <summary>这个版本已经自动试过几次管线预热；换版本、没记过都算 0。</summary>
    internal int PipelineWarmAttempts(string repo, string version)
    {
        if (repo.Length == 0 || version.Length == 0)
            return 0;
        return Precompile.PipelineWarm.TryGetValue(repo, out string? raw)
               && TryParsePipelineWarmMark(raw, out var mark)
               && string.Equals(mark.Version, version, StringComparison.OrdinalIgnoreCase)
            ? mark.Attempts
            : 0;
    }

    /// <summary>
    /// 记一次尝试并返回累计次数。产出与否都要记：只记成功的话，"清单不存在 → 0 条 →
    /// 下次再跑"就是每次启动都空跑一遍几万着色器。
    /// <para>
    /// 例外：上一趟预编译开局时缓存目录里根本没有 <c>known-pipelines.bin</c>，端口因此报
    /// <c>0 pipelines known</c> —— 那是"我们把缓存指到了没有索引的目录"，属于环境问题，
    /// 不是"端口跑了一遍没产出"。额度是有限的（2 次），被环境问题吃掉之后，用户把目录
    /// 修好也不会再自动预热了，所以这种一趟不计数。
    /// </para>
    /// </summary>
    internal int RecordPipelineWarmAttempt(string repo, string version)
    {
        if (repo.Length == 0 || version.Length == 0)
            return 0;

        if (SkipNextWarmAttemptCredit)
        {
            // 一次性信号：读完就清掉，别让下一次真正的空跑也白得一次免计。
            // 也不记索引指纹：这一趟目录里本来就没有索引，等它真的出现时才算「变了」。
            SkipNextWarmAttemptCredit = false;
            return PipelineWarmAttempts(repo, version);
        }

        var index = CurrentPipelineIndex(repo);
        bool warmed = false;
        int attempts = 0;
        if (Precompile.PipelineWarm.TryGetValue(repo, out string? raw)
            && TryParsePipelineWarmMark(raw, out var mark)
            && string.Equals(mark.Version, version, StringComparison.OrdinalIgnoreCase))
        {
            attempts = mark.Attempts;
            // 索引没变才保留原来的 warm 标；索引变了说明有新的管线要热，旧的 warm 不再作数
            // （留下来的话 IsPipelineWarm 会拿新索引配上老 warm，又变成「没产出也算预热过」）。
            warmed = mark.Warmed && mark.Index == index;
        }
        attempts = Math.Min(attempts + 1, 99);
        Precompile.PipelineWarm[repo] = EncodePipelineWarmMark(version, attempts, warmed, index);
        return attempts;
    }

    /// <summary>端口真的产出了管线（warm-done.txt 有内容 / 本次跑出了 host-pipelines.bin）时打标。</summary>
    internal void MarkPipelineWarmed(string repo, string version)
    {
        if (repo.Length == 0 || version.Length == 0)
            return;
        Precompile.PipelineWarm[repo] = EncodePipelineWarmMark(version, PipelineWarmAttempts(repo, version), true,
            CurrentPipelineIndex(repo));
    }


    // 旧的 EffectiveCacheDir 已删除：预编译缓存与「着色器位置」合并成同一份设置（EffectiveShaderDir）。

    internal InstalledPort? FindInstalled(string? repo)
    {
        if (string.IsNullOrWhiteSpace(repo))
            return null;
        return Installed.TryGetValue(repo, out var entry) ? entry : null;
    }

    internal void MarkInstalled(InstalledPort entry)
    {
        Installed[entry.Repo] = entry;
    }

    internal void UnmarkInstalled(string repo)
    {
        Installed.Remove(repo);
        SeenVersions.Remove(repo);
    }

    /// <summary>Clamp every value that came from disk or a remote document.</summary>
    internal LauncherSettings Normalize()
    {
        Schema = SchemaVersion;
        GameDir = Clean(GameDir);
        GameExe = Clean(GameExe);
        DeployRoot = Clean(DeployRoot);
        ShaderRoot = Clean(ShaderRoot);

        Params ??= new LaunchParamsSettings();
        NormalizeLaunchParams(Params);

        var cleanedRepoParams = new Dictionary<string, LaunchParamsSettings>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in (RepoParams ?? []).Take(64))
        {
            string key = Clean(entry.Key);
            if (!SupportsRepoParamsOverride(key) || entry.Value is null)
                continue;
            NormalizeLaunchParams(entry.Value);
            cleanedRepoParams[key] = entry.Value;
        }
        RepoParams = cleanedRepoParams;

        Precompile ??= new PrecompileSettings();
        Precompile.CacheMode = Precompile.CacheMode is "shared" or "perPort" ? Precompile.CacheMode : "perPort";
        // 旧版的预编译缓存目录是第二套设置；合并进「目录 → 着色器位置」后，
        // 着色器位置为空就沿用旧值，然后把旧字段清掉，之后只写 ShaderRoot。
        string legacyCacheDir = Clean(Precompile.CacheDir);
        if (legacyCacheDir.Length > 0)
        {
            if (string.IsNullOrWhiteSpace(ShaderRoot))
                ShaderRoot = legacyCacheDir;
            Precompile.CacheDir = string.Empty;
        }
        Precompile.Jobs = Math.Clamp(Precompile.Jobs, 0, 256);
        Precompile.Mode = LauncherOptionSets.PrecompileModeValues.Contains(Precompile.Mode, StringComparer.Ordinal)
            ? Precompile.Mode
            : "auto";
        Precompile.ExtraArgs = (Precompile.ExtraArgs ?? []).Where(arg => !string.IsNullOrWhiteSpace(arg)).Take(64).ToList();
        // 老配置里预编译是默认关闭的；只迁一次，之后用户自己的开关说了算。
        if (Precompile.DefaultsVersion < 1)
        {
            Precompile.OnLaunch = true;
            Precompile.DefaultsVersion = 1;
        }
        // v2：换版本不再清着色器缓存。老配置里这个值存的是旧默认 true，没法区分
        // 「用户特意开的」和「默认值」，所以这里一并改成 false —— 想清的用户还有旁边的
        // 「清理缓存」按钮，也不至于丢功能。
        if (Precompile.DefaultsVersion < 2)
        {
            Precompile.ClearOnVersionChange = false;
            Precompile.DefaultsVersion = 2;
        }
        // v3：以前「拿不到预编译契约」也会被打上「已编译」的标记，导致那台机器之后再也不预热。
        // 标记本身分不清真假，只能一次性全清，让每台机器下次启动重新判一次
        // （已经预热过的机器重判时缓存是全的，很快就过）。
        if (Precompile.DefaultsVersion < 3)
        {
            Precompile.Compiled?.Clear();
            Precompile.DefaultsVersion = 3;
        }
        Precompile.Compiled ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Precompile.Compiled.ToArray())
        {
            if (string.IsNullOrWhiteSpace(entry.Value))
                Precompile.Compiled.Remove(entry.Key);
        }
        // 缺字段的老配置（只记过着色器翻译）在这里补成空表：启动判断会把它当成
        // "试过 0 次"，于是给一次补跑机会，再由尝试上限封顶。
        Precompile.PipelineWarm ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Precompile.PipelineWarm.ToArray())
        {
            if (!TryParsePipelineWarmMark(entry.Value, out _))
                Precompile.PipelineWarm.Remove(entry.Key);
        }

        Build ??= new BuildSettings();
        Build.SourceMode = Build.SourceMode is "auto" or "git" or "zip" ? Build.SourceMode : "auto";
        Build.Jobs = Math.Clamp(Build.Jobs, 0, 256);
        Build.TargetDir = Clean(Build.TargetDir);
        Build.Rustflags = Clean(Build.Rustflags);

        // Fixed read-only cloud sources: nothing to normalise, and a value written by an
        // older build (dashboard address, adapter manifest URL, TTL, proxy) is dropped.
        Cloud ??= new CloudSettings();

        Ui ??= new UiSettings();
        Ui.SelectedRepo = Clean(Ui.SelectedRepo);
        Ui.CustomRepositoryExecutable = Clean(Ui.CustomRepositoryExecutable);
        Ui.CustomRepositoryArguments = Ui.CustomRepositoryExecutable.Length > 0
            ? LauncherLocalRepository.NormalizeArguments(Ui.CustomRepositoryArguments)
            : [];
        Ui.SelectedVersion = Clean(Ui.SelectedVersion);
        // 认不出的语言代码当作「跟随系统」：手改坏的值既不崩，也不会把界面钉在一份不存在的词表上。
        Ui.Language = LauncherText.NormalizeLanguage(Ui.Language);
        // 启动配置：仓库键与设置键都做一次清洗，空值/空仓库整条丢掉。
        Ui.LaunchProfiles ??= new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in Ui.LaunchProfiles.ToArray())
        {
            string repoKey = Clean(profile.Key);
            if (repoKey.Length == 0 || profile.Value is null || profile.Value.Count == 0)
            {
                Ui.LaunchProfiles.Remove(profile.Key);
                continue;
            }
            var cleaned = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in profile.Value.Take(64))
            {
                string key = Clean(entry.Key);
                string value = Clean(entry.Value);
                if (key.Length > 0 && value.Length > 0)
                    cleaned[key] = value;
            }
            Ui.LaunchProfiles.Remove(profile.Key);
            if (cleaned.Count > 0)
                Ui.LaunchProfiles[repoKey] = cleaned;
        }
        // 旧的 themeMode / themeAccent（壁纸取色）已随壁纸功能删除；旧文件里的键会被忽略。
        Ui.Scale = double.IsFinite(Ui.Scale) ? Math.Clamp(Ui.Scale, 0.8, 1.25) : 1;

        Launch ??= new LaunchSettings();
        Launch.SilentOverrides ??= new Dictionary<string, SilentOverride>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in Launch.SilentOverrides.ToArray())
        {
            if (value is null || string.IsNullOrWhiteSpace(value.Exe))
                Launch.SilentOverrides.Remove(key);
            else
                value.ArgsTemplate = (value.ArgsTemplate ?? []).Where(arg => !string.IsNullOrWhiteSpace(arg)).Take(32).ToList();
        }

        Updates ??= new UpdateSettings();
        Updates.IntervalMinutes = Math.Clamp(Updates.IntervalMinutes, 5, 1440);
        Updates.LastCheckAt = Clean(Updates.LastCheckAt);
        Updates.SkippedTag = Clean(Updates.SkippedTag);
        Updates.NotesRepo = GithubApi.IsValidRepo(Updates.NotesRepo) ? Updates.NotesRepo : "YunxiRamito/LauncherVI";

        Saves ??= new SaveSettings();
        Saves.Dir = Clean(Saves.Dir);
        Saves.BackupDir = Clean(Saves.BackupDir);
        Saves.KeepBackups = Math.Clamp(Saves.KeepBackups, 0, 200);
        Saves.ActiveSlot = Clean(Saves.ActiveSlot);
        Saves.ActiveSlots ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Saves.PendingSlotSources = new Dictionary<string, string>(
            Saves.PendingSlotSources ?? [], StringComparer.OrdinalIgnoreCase);

        Clones ??= new Dictionary<string, CloneEntry>(StringComparer.OrdinalIgnoreCase);
        Installed ??= new Dictionary<string, InstalledPort>(StringComparer.OrdinalIgnoreCase);
        SeenVersions ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Stats ??= new LaunchStats();

        Telemetry ??= new TelemetrySettings();
        string consent = Clean(Telemetry.ConsentState).ToLowerInvariant();
        Telemetry.ConsentState = consent is "accepted" or "declined" or "unset" ? consent : "unset";
        Telemetry.ConsentVersion = Math.Clamp(Telemetry.ConsentVersion, 0, 1000);

        foreach (var (repo, entry) in Installed.ToArray())
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.PortDir))
                Installed.Remove(repo);
            else if (!string.Equals(entry.Repo, repo, StringComparison.Ordinal))
                entry.Repo = repo;
        }
        return this;
    }

    private static void NormalizeLaunchParams(LaunchParamsSettings p)
    {
        // 白名单与 UI 选项集统一由 LauncherOptionSets 提供：两处各写一份是「界面选了
        // 却保存不上」这类静默改写的根源（例如 UI 的 off / full / fast 曾被这里抹回
        // auto）。res 的旧值（1080/900/720/空串）也一并收敛到契约内的 1440。
        p.Res = LauncherOptionSets.ResValues.Contains(Clean(p.Res), StringComparer.Ordinal)
            ? Clean(p.Res)
            : "1440";
        p.Dlss = LauncherOptionSets.DlssValues.Contains(p.Dlss, StringComparer.Ordinal) ? p.Dlss : "quality";
        p.Framegen = Math.Clamp(p.Framegen, 0, 6);
        p.FgType = LauncherOptionSets.FgTypeValues.Contains(p.FgType, StringComparer.Ordinal) ? p.FgType : "auto";
        p.RayTracing = LauncherOptionSets.RayTracingValues.Contains(p.RayTracing, StringComparer.Ordinal) ? p.RayTracing : "off";
        p.TextureQuality = LauncherOptionSets.TextureQualityValues.Contains(p.TextureQuality, StringComparer.Ordinal) ? p.TextureQuality : "high";
        p.VSync = LauncherOptionSets.VSyncValues.Contains(p.VSync, StringComparer.Ordinal) ? p.VSync : "off";
        p.Fps = Math.Clamp(p.Fps <= 0 ? 1000 : p.Fps, 30, 1000);
        p.ExtraSets = (p.ExtraSets ?? []).Where(entry => entry is not null && !string.IsNullOrWhiteSpace(entry.Name))
            .Take(64).ToList();
        foreach (var entry in p.ExtraSets)
        {
            entry.Name = Clean(entry.Name);
            entry.Value = string.IsNullOrWhiteSpace(entry.Value) ? "1" : Clean(entry.Value);
        }
        p.ExtraArgs = (p.ExtraArgs ?? []).Where(arg => !string.IsNullOrWhiteSpace(arg)).Take(64).ToList();
    }

    private static string Clean(string? value) => value?.Trim() ?? string.Empty;
}

/// <summary>Load / save <see cref="LauncherSettings"/> with atomic replacement.</summary>
internal static class LauncherSettingsStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        MaxDepth = 32,
    };

    private static readonly object Gate = new();
    private static LauncherSettings? _cached;

    internal static LauncherSettings Current
    {
        get
        {
            lock (Gate)
                return _cached ??= Load();
        }
    }

    internal static LauncherSettings Load()
    {
        try
        {
            if (File.Exists(LauncherPaths.SettingsFile))
            {
                string text = File.ReadAllText(LauncherPaths.SettingsFile);
                var parsed = JsonSerializer.Deserialize<LauncherSettings>(text, Json);
                if (parsed is not null)
                {
                    var settings = parsed.Normalize();
                    // 旧布局按版本分的缓存留在 <数据目录>\ports\<端口>\<版本>\home\cache 里白占地方。
                    // 这里只在日志里报一句"发现可清理的 N 份 / X"（后台线程量大小），绝不自动删：
                    // 清理入口是设置 → 通用 → 旧版缓存，用户点了才动磁盘。
                    LauncherPrecompile.LogOldCacheHint(settings);
                    return settings;
                }
            }
        }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException
                                          or NotSupportedException or ArgumentException)
        {
            LauncherLog.Write("settings", $"读取设置失败，改用默认值：{error.Message}");
            QuarantineCorruptSettings();
        }
        return new LauncherSettings().Normalize();
    }

    /// <summary>
    /// 设置文件解析失败时先把它改名留档，避免随后任意一次 Save 用默认值覆盖掉用户的配置。
    /// 改名失败也只是记日志，读取仍然回落到默认值。
    /// </summary>
    private static void QuarantineCorruptSettings()
    {
        try
        {
            if (!File.Exists(LauncherPaths.SettingsFile))
                return;

            string backup = LauncherPaths.SettingsFile
                + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            File.Move(LauncherPaths.SettingsFile, backup, overwrite: true);
            LauncherLog.Write("settings", $"已把损坏的设置文件留档为 {Path.GetFileName(backup)}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            LauncherLog.Write("settings", $"损坏设置留档失败：{error.Message}");
        }
    }

    internal static bool Save(LauncherSettings settings)
    {
        lock (Gate)
        {
            settings.Normalize();
            _cached = settings;
            try
            {
                LauncherPaths.WriteAllTextAtomic(LauncherPaths.SettingsFile, JsonSerializer.Serialize(settings, Json));
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                LauncherLog.Write("settings", $"写入设置失败：{error.Message}");
                return false;
            }
        }
    }

    /// <summary>Re-read from disk (used after an external edit).</summary>
    internal static LauncherSettings Reload()
    {
        lock (Gate)
        {
            _cached = null;
            return Current;
        }
    }

    internal static LauncherSettings Reset()
    {
        lock (Gate)
        {
            var fresh = new LauncherSettings().Normalize();
            _cached = fresh;
            try
            {
                LauncherPaths.WriteAllTextAtomic(LauncherPaths.SettingsFile, JsonSerializer.Serialize(fresh, Json));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                LauncherLog.Write("settings", $"重置设置失败：{error.Message}");
            }
            return fresh;
        }
    }
}
