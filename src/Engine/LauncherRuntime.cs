using System.IO;

namespace LauncherVI.Engine;

/// <summary>
/// Process-wide engine services.
///
/// One place that owns the settings document, the adapter catalogue, the profile
/// cache and the job manager, so every pane reads the same instances instead of
/// re-parsing JSON on each navigation. All state lives under
/// <see cref="LauncherPaths.DataDir"/>; nothing here touches the game folder.
/// </summary>
internal static class LauncherRuntime
{
    private static readonly object Gate = new();

    private static LauncherAdapterRegistry? _adapters;
    private static LauncherCatalog? _catalog;
    private static LauncherProfileStore? _profiles;
    private static LauncherJobManager? _jobs;
    private static bool _started;

    /// <summary>最近一次拉取的在线仓库目录，供启动、预编译与启动参数预览共享。</summary>
    internal static RepositoryCatalog? RepositoryCatalog { get; set; }

    internal static LauncherSettings Settings => LauncherSettingsStore.Current;

    internal static void Save() => LauncherSettingsStore.Save(LauncherSettingsStore.Current);

    internal static LauncherAdapterRegistry Adapters
    {
        get
        {
            lock (Gate)
            {
                _adapters ??= new LauncherAdapterRegistry();
                return _adapters;
            }
        }
    }

    internal static LauncherCatalog Catalog
    {
        get
        {
            lock (Gate)
            {
                _catalog ??= new LauncherCatalog(Adapters);
                return _catalog;
            }
        }
    }

    internal static LauncherProfileStore Profiles
    {
        get
        {
            lock (Gate)
            {
                _profiles ??= new LauncherProfileStore();
                return _profiles;
            }
        }
    }

    internal static LauncherJobManager Jobs
    {
        get
        {
            lock (Gate)
            {
                _jobs ??= new LauncherJobManager();
                return _jobs;
            }
        }
    }

    /// <summary>Load the settings document and make sure the data directories exist.</summary>
    internal static void Start()
    {
        lock (Gate)
        {
            if (_started)
                return;
            _started = true;
        }

        try
        {
            LauncherPaths.EnsureDir(LauncherPaths.DataDir);
            LauncherPaths.EnsureDir(LauncherPaths.LogDir);
            LauncherPaths.EnsureDir(LauncherPaths.CacheDir);
            LauncherPaths.EnsureDir(LauncherPaths.IconCacheDir);
            LauncherPaths.EnsureDir(LauncherPaths.DownloadDir);
            LauncherPaths.EnsureDir(LauncherPaths.SaveBackupDir);
            LauncherPaths.EnsureDir(LauncherPaths.DefaultPortsDir);
            LauncherLog.Write("runtime", $"启动器数据目录：{LauncherPaths.DataDir}");
            var settings = LauncherSettingsStore.Current;
            LauncherLog.Write("runtime",
                $"设置已载入：已安装 {settings.Installed.Count} 个端口，游戏目录 {(settings.GameDir.Length > 0 ? settings.GameDir : "未设置")}");
            // 两个存储位置都只从游戏目录推出来：没选游戏目录时是「未定」，不是某个数据目录下的
            // 默认路径（以前会回落到 %LOCALAPPDATA%\LauncherVI\ports / cache）。
            LauncherLog.Write("runtime",
                $"存储位置：仓库 {Describe(settings.EffectivePortsDir)}；着色器 {Describe(settings.EffectiveShaderDir)}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("runtime", $"初始化数据目录失败：{error.Message}");
        }
    }

    /// <summary>The adapter for a repo, with any probed launch profile folded in.</summary>
    internal static LauncherAdapter? AdapterFor(string? repo)
    {
        var adapter = Adapters.Get(repo);
        if (adapter is null)
            return null;
        var profile = Profiles.Get(repo ?? string.Empty);
        return profile is null ? adapter : LauncherProfile.EffectiveAdapter(adapter, profile);
    }

    /// <summary>The installed port for the selected repo, if any.</summary>
    internal static InstalledPort? InstalledFor(string? repo) => Settings.FindInstalled(repo);

    /// <summary>Absolute path of the game executable, or empty when unset.</summary>
    internal static string GameExePath()
    {
        var settings = Settings;
        if (settings.GameDir.Length == 0)
            return string.Empty;
        if (settings.GameExe.Length > 0)
        {
            string explicitPath = Path.Combine(settings.GameDir, settings.GameExe.Replace('/', '\\'));
            if (File.Exists(explicitPath))
                return explicitPath;
        }
        string conventional = Path.Combine(settings.GameDir, LauncherScan.GameExeName);
        return File.Exists(conventional) ? conventional : string.Empty;
    }

    /// <summary>True when a game directory is set and still contains the title.</summary>
    internal static bool GameReady() => GameExePath().Length > 0;

    /// <summary>
    /// 选过游戏目录了吗（只判「有没有选」，不判目录里有没有游戏程序）。
    /// 设置页「着色器位置 / 仓库位置」的禁用态、主界面启动按钮的三态都只读这一个判断，
    /// 别在各处自己拼 <c>string.IsNullOrWhiteSpace(settings.GameDir)</c>。
    /// </summary>
    internal static bool HasGameDirectory => Settings.HasGameDirectory;

    /// <summary>
    /// 选定游戏目录（设置页与主界面「选择游戏目录」共用）：
    /// 写进设置 → 没设过的仓库/着色器位置回填成游戏目录下的默认位置 → 落盘 → 记一行日志。
    /// 没选目录时两个位置都没有默认值，不回落到数据目录，所以日志里是「未定」而不是某个盘符。
    /// </summary>
    internal static void SelectGameDirectory(string? gameDir)
    {
        Settings.SetGameDirectory(gameDir);
        Save();
        var settings = Settings;
        LauncherLog.Write("settings",
            $"游戏目录：{(settings.HasGameDirectory ? settings.GameDir : "未选定")}"
            + $"；仓库位置：{Describe(settings.EffectivePortsDir)}"
            + $"；着色器位置：{Describe(settings.EffectiveShaderDir)}");
    }

    /// <summary>日志/界面上代替空串的说法：还没有路径，是因为还没选游戏目录。</summary>
    internal static string Describe(string path) => path.Length > 0 ? path : "未定（尚未选择游戏目录）";
}
