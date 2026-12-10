using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI;

/// <summary>Shared serializer settings for every plugin-facing JSON file.</summary>
internal static class PluginJson
{
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>
/// Everything a plugin may read from the launcher, resolved lazily so a slow save-folder
/// scan happens once per refresh rather than once per widget.
/// </summary>
internal sealed class LauncherPluginServices
{
    private readonly Func<string> _language;
    private readonly Func<string> _greeting;

    internal LauncherPluginServices(Func<string> language, Func<string> greeting)
    {
        _language = language;
        _greeting = greeting;
    }

    /// <summary>
    /// Window-side adapter. Set once the window exists; plugins that ask for a theme,
    /// window or system service before that get the neutral fallback instead of an
    /// exception in their Initialize.
    /// </summary>
    internal IPluginHostBridge Bridge { get; set; } = DefaultHostBridge.Instance;

    /// <summary>Shared language / repository bus for every plugin in this window.</summary>
    internal PluginEventBus Events { get; } = new();

    internal MachineLoad ReadLoad() => _load?.Invoke() ?? new MachineLoad(-1, -1, -1);

    internal LauncherInfoSnapshot Snapshot()
    {
        var settings = LauncherRuntime.Settings;
        var catalog = LauncherRuntime.Catalog;
        var summary = catalog.Summary();

        var slots = new List<SaveSlotInfo>();
        try
        {
            string active = settings.Saves.ActiveSlot;
            foreach (var root in LauncherSaves.DiscoverRoots())
            {
                foreach (var slot in LauncherSaves.ListSlots(root.SavesDir))
                {
                    slots.Add(new SaveSlotInfo
                    {
                        Id = slot.Id,
                        Title = slot.Title.Length > 0 ? slot.Title : slot.Id,
                        Modified = slot.ModifiedLabel,
                        SizeBytes = slot.Size,
                        IsActive = string.Equals(slot.Id, active, StringComparison.OrdinalIgnoreCase),
                    });
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            LauncherLog.Write("plugins", $"读取存档失败：{error.Message}");
        }

        var jobs = new List<JobInfo>();
        try
        {
            foreach (var job in LauncherRuntime.Jobs.Active())
                jobs.Add(new JobInfo { Id = job.Id, Label = job.Label, Percent = job.Progress.Percent });
        }
        catch (Exception error) when (error is InvalidOperationException or ObjectDisposedException)
        {
            LauncherLog.Write("plugins", $"读取任务失败：{error.Message}");
        }

        // Archive details (progress, latest event, counts) come from the same catalogue the
        // old fixed dashboard cards used, so widgets and cards never disagree.
        double? progress = null;
        string milestone = string.Empty;
        string eventTitle = string.Empty;
        string eventDate = string.Empty;
        int projectCount = 0;
        int activeThisWeek = 0;
        bool stale = true;
        try
        {
            var projects = catalog.Projects();
            projectCount = projects.Count;
            activeThisWeek = projects.Count(project => project.DaysSincePush is >= 0 and <= 7);
            var news = catalog.News(24, 30).FirstOrDefault();
            if (news is not null)
            {
                eventTitle = news.Title.Length > 0 ? news.Title : news.KindLabel;
                eventDate = news.DateLabel;
            }
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or JsonException)
        {
            LauncherLog.Write("plugins", $"读取档案摘要失败：{error.Message}");
        }

        return new LauncherInfoSnapshot
        {
            Version = LauncherBuildInfo.DisplayVersion,
            Language = _language(),
            Greeting = _greeting(),
            RepositoryCount = summary.Total,
            DeployedCount = summary.Installed,
            SelectedRepository = settings.Ui.SelectedRepo,
            ProjectProgress = progress,
            ProgressMilestone = milestone,
            LatestEventTitle = eventTitle,
            LatestEventDate = eventDate,
            ProjectCount = projectCount,
            ActiveThisWeek = activeThisWeek,
            ArchiveIsStale = stale,
            SaveSlots = slots,
            ActiveJobs = jobs,
            LoadSampler = _load ?? (() => new MachineLoad(-1, -1, -1)),
        };
    }

    /// <summary>Machine-load sampler, supplied by the window so plugins share one monitor.</summary>
    private Func<MachineLoad>? _load;

    internal void AttachLoadSampler(Func<MachineLoad> sampler) => _load = sampler;

    internal string Language => _language();
}

/// <summary>Immutable per-refresh view handed to plugins.</summary>
internal sealed class LauncherInfoSnapshot : ILauncherInfo
{
    public string Version { get; init; } = string.Empty;
    public string Language { get; init; } = string.Empty;
    public string Greeting { get; init; } = string.Empty;
    public int RepositoryCount { get; init; }
    public int DeployedCount { get; init; }
    public string SelectedRepository { get; init; } = string.Empty;

    /// <summary>Overall progress from the cloud archive, or null when unknown.</summary>
    public double? ProjectProgress { get; init; }
    public string ProgressMilestone { get; init; } = string.Empty;

    /// <summary>Most recent engineering event, for the timeline widget.</summary>
    public string LatestEventTitle { get; init; } = string.Empty;
    public string LatestEventDate { get; init; } = string.Empty;

    public int ProjectCount { get; init; }
    public int ActiveThisWeek { get; init; }
    public bool ArchiveIsStale { get; init; }

    public IReadOnlyList<SaveSlotInfo> SaveSlots { get; init; } = [];
    public IReadOnlyList<JobInfo> ActiveJobs { get; init; } = [];

    /// <summary>Sampler handed over so plugin widgets can read machine load on demand.</summary>
    internal Func<MachineLoad> LoadSampler { get; init; } = () => new MachineLoad(-1, -1, -1);

    public MachineLoad ReadMachineLoad() => LoadSampler();
}

/// <summary>
/// The <see cref="ISurfaceContext"/> a surface plugin receives. Brush resolution goes
/// through the window's palette so a plugin surface looks like part of the launcher.
/// </summary>
internal sealed class PluginSurfaceContext : ISurfaceContext
{
    private readonly Func<string, Brush> _brush;

    internal PluginSurfaceContext(Func<string, Brush> brush, Func<string, string> text, string language,
        ILauncherInfo launcher, IPluginSettings settings, IPluginLog log, string dataDirectory,
        double stageWidth, double stageHeight,
        Func<IReadOnlyList<HostWidgetContribution>> widgets,
        Func<IReadOnlyList<HostMovableElement>> movables)
    {
        _brush = brush;
        _text = text;
        Language = language;
        Launcher = launcher;
        Settings = settings;
        Log = log;
        DataDirectory = dataDirectory;
        StageWidth = stageWidth;
        StageHeight = stageHeight;
        _widgets = widgets;
        _movables = movables;
    }

    private readonly Func<string, string> _text;
    private readonly Func<IReadOnlyList<HostWidgetContribution>> _widgets;
    private readonly Func<IReadOnlyList<HostMovableElement>> _movables;

    public Brush Brush(string key) => _brush(key);
    public string Text(string key) => _text(key);

    /// <summary>Set by the window so a surface can lock the shell while editing.</summary>
    internal Action<bool>? ShellInteractive { get; init; }

    public void SetShellInteractive(bool enabled) => ShellInteractive?.Invoke(enabled);
    public string Language { get; }
    public ILauncherInfo Launcher { get; }
    public IPluginSettings Settings { get; }
    public IPluginLog Log { get; }
    public string DataDirectory { get; }
    public double StageWidth { get; }
    public double StageHeight { get; }
    public IReadOnlyList<HostWidgetContribution> Widgets => _widgets();
    public IReadOnlyList<HostMovableElement> Movables => _movables();
}

/// <summary>
/// The <see cref="IOverlayContext"/> an overlay plugin receives.
///
/// Differences from <see cref="PluginSurfaceContext"/> are deliberate: an overlay has no
/// stage (it fills whatever the window gives it, and is told when that changes), and it has
/// to be able to ask the host to make it clickable or to hide it without tearing it down.
/// Both requests are handed back to the window, which owns the container.
/// </summary>
internal sealed class PluginOverlayContext : IOverlayContext
{
    private readonly Func<string, Brush> _brush;
    private readonly Func<string, string> _text;
    private double _width;
    private double _height;

    internal PluginOverlayContext(Func<string, Brush> brush, Func<string, string> text, string language,
        ILauncherInfo launcher, IPluginSettings settings, IPluginLog log, string dataDirectory,
        IHostWindowState window)
    {
        _brush = brush;
        _text = text;
        Language = language;
        Launcher = launcher;
        Settings = settings;
        Log = log;
        DataDirectory = dataDirectory;
        Window = window;
    }

    /// <summary>Set by the window so pointer / visibility requests reach the container.</summary>
    internal Action<bool>? HitTestRequested { get; init; }

    internal Action<bool>? VisibleRequested { get; init; }

    internal Action<string>? SoundRequested { get; init; }

    public Brush Brush(string key) => _brush(key);

    public string Text(string key) => _text(key);

    public string Language { get; }

    public ILauncherInfo Launcher { get; }

    public IPluginSettings Settings { get; }

    public IPluginLog Log { get; }

    public string DataDirectory { get; }

    public double Width => _width;

    public double Height => _height;

    public IHostWindowState Window { get; }

    public event EventHandler<OverlayGeometryChangedEventArgs>? GeometryChanged;

    /// <summary>
    /// 记录新的可用区域并通知插件。半像素以内的变化不通知：窗口拖动会连着来几十次
    /// SizeChanged，每次都让插件清屏重排的话，画面会一直抖。
    /// </summary>
    internal void UpdateGeometry(double width, double height, double rasterScale)
    {
        if (Math.Abs(_width - width) < 0.5 && Math.Abs(_height - height) < 0.5)
            return;

        _width = width;
        _height = height;
        GeometryChanged?.Invoke(this, new OverlayGeometryChangedEventArgs
        {
            Width = width,
            Height = height,
            RasterScale = rasterScale,
        });
    }

    public void SetHitTestVisible(bool visible) => HitTestRequested?.Invoke(visible);

    public void SetOverlayVisible(bool visible) => VisibleRequested?.Invoke(visible);

    public void PlaySound(string actionId) => SoundRequested?.Invoke(actionId);
}

/// <summary>The <see cref="IPluginHost"/> a plugin receives in Initialize.</summary>
internal sealed class PluginHostFacade : IPluginHost
{
    private readonly LauncherPluginServices _services;
    private readonly Dictionary<string, IPluginSettings> _settings;
    private readonly LauncherPluginHost _owner;

    private PluginThemeService? _theme;
    private PluginWindowService? _window;
    private PluginStorageService? _storage;
    private PluginSystemService? _system;
    private PluginRankBadgeService? _badges;

    internal PluginHostFacade(PluginManifest manifest, LauncherPluginServices services,
        Dictionary<string, IPluginSettings> settings, LauncherPluginHost owner)
    {
        Manifest = manifest;
        Log = new PluginLogger(manifest.Id);
        _services = services;
        _settings = settings;
        _owner = owner;
    }

    public PluginManifest Manifest { get; }
    public IPluginLog Log { get; }

    public ILauncherInfo Launcher => _services.Snapshot();

    private IPluginHostBridge Bridge => _services.Bridge;

    public IHttpAccess Http => _owner.Http;

    public IHostWindowState Window => _window ??= new PluginWindowService(Bridge, _owner.Window);

    public IPluginAccount Account => _owner.Account;

    public IThemeService Theme =>
        _theme ??= new PluginThemeService(Manifest, _owner, Bridge, SettingsFor());

    /// <summary>Same instance as <see cref="Theme"/>, typed so the host can raise changes.</summary>
    internal PluginThemeService ThemeService => (PluginThemeService)Theme;

    public IStorageService Storage =>
        _storage ??= new PluginStorageService(Manifest.Id, () => _owner.FolderFor(Manifest.Id),
            Manifest.HasCapability(PluginCapabilities.StorageWrite) && _owner.AllowStorage);

    public ISystemService System => _system ??= new PluginSystemService(_services.ReadLoad);

    public ILauncherEvents Events => _services.Events;

    public IRankBadgeService Badges => _badges ??= new PluginRankBadgeService(Bridge);

    public IReadOnlyList<ModDefinition> Mods => _owner.ModsFor(Manifest.Id);

    public bool HasCapability(string capability)
    {
        if (!Manifest.HasCapability(capability))
            return false;
        return capability switch
        {
            PluginCapabilities.ThemeOverride => _owner.AllowThemeOverrides,
            PluginCapabilities.ModsLaunch => _owner.AllowMods,
            PluginCapabilities.StorageWrite => _owner.AllowStorage,
            _ => true,
        };
    }

    internal event EventHandler<string>? RefreshRequested;

    public void RequestRefresh()
    {
        try
        {
            RefreshRequested?.Invoke(this, Manifest.Id);
        }
        catch (Exception error)
        {
            Log.Error("RequestRefresh 处理失败", error);
        }
    }

    public void ExecuteCommand(string commandId)
    {
        var plugin = _owner.Plugins.FirstOrDefault(p =>
            string.Equals(p.Manifest.Id, Manifest.Id, StringComparison.OrdinalIgnoreCase));
        var command = plugin?.Commands.FirstOrDefault(c =>
            string.Equals(c.Id, commandId, StringComparison.OrdinalIgnoreCase));
        if (command?.Execute is null)
        {
            Log.Warn($"没有找到命令 {commandId}");
            return;
        }

        try
        {
            command.Execute();
        }
        catch (Exception error)
        {
            Log.Error($"命令 {commandId} 执行失败", error);
        }
    }

    internal IPluginSettings SettingsFor() =>
        _settings.TryGetValue(Manifest.Id, out var existing)
            ? existing
            : _settings[Manifest.Id] = new PluginSettingsStore(Manifest.Id);
}

internal sealed class PluginLogger : IPluginLog
{
    private readonly string _pluginId;

    internal PluginLogger(string pluginId) => _pluginId = pluginId;

    public void Info(string message) => LauncherLog.Write("plugins", $"{_pluginId}：{message}");

    public void Warn(string message) => LauncherLog.Write("plugins", $"{_pluginId}：警告 —— {message}");

    public void Error(string message, Exception? error = null) =>
        LauncherLog.Write("plugins", $"{_pluginId}：错误 —— {message}{(error is null ? "" : $" :: {error}")}");
}

/// <summary>
/// Per-plugin key/value store under <c>LauncherPaths.DataDir/plugin-settings/&lt;id&gt;.json</c>
/// (with read fallback from legacy <c>plugins/&lt;dir&gt;/settings.json</c>). Values are
/// coerced on read, so a hand-edited file cannot crash a widget.
/// </summary>
internal sealed class PluginSettingsStore : IPluginSettings
{
    private readonly string _pluginId;
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
    private bool _loaded;

    internal PluginSettingsStore(string pluginId)
    {
        _pluginId = pluginId;
    }

    private string PrimaryFilePath()
    {
        string safeId = string.Concat(_pluginId.Select(c =>
            c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' ? '_' : c));
        if (string.IsNullOrWhiteSpace(safeId))
            safeId = "plugin";
        return Path.Combine(LauncherPaths.DataDir, "plugin-settings", $"{safeId}.json");
    }

    private string? LegacyFilePath()
    {
        foreach (string root in new[] { LauncherPluginHost.UserPluginRoot(), LauncherPluginHost.BuiltInPluginRoot() }
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            // One folder per plugin id keeps settings next to the plugin that owns them.
            foreach (string dir in SafeDirectories(root))
            {
                string manifest = Path.Combine(dir, PluginContract.ManifestFileName);
                if (!File.Exists(manifest))
                    continue;
                try
                {
                    using var stream = File.OpenRead(manifest);
                    var parsed = JsonSerializer.Deserialize<PluginManifest>(stream, PluginJson.Options);
                    if (parsed is not null && string.Equals(parsed.Id, _pluginId, StringComparison.OrdinalIgnoreCase))
                    {
                        string legacy = Path.Combine(dir, "settings.json");
                        if (File.Exists(legacy))
                            return legacy;
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                  or JsonException or InvalidDataException)
                {
                    continue;
                }
            }
        }
        return null;
    }

    private static IEnumerable<string> SafeDirectories(string path)
    {
        try
        {
            return Directory.Exists(path) ? Directory.GetDirectories(path) : [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded)
            return;
        _loaded = true;
        try
        {
            string primary = PrimaryFilePath();
            string? path = File.Exists(primary) ? primary : LegacyFilePath();
            if (path is null || !File.Exists(path))
                return;
            using var stream = File.OpenRead(path);
            var stored = JsonSerializer.Deserialize<Dictionary<string, string>>(stream, PluginJson.Options);
            if (stored is null)
                return;
            foreach (var pair in stored)
                _values[pair.Key] = pair.Value;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            LauncherLog.Write("plugins", $"{_pluginId}：设置读取失败 —— {error.Message}");
        }
    }

    public string Get(string key, string defaultValue = "")
    {
        EnsureLoaded();
        return _values.TryGetValue(key, out var value) ? value : defaultValue;
    }

    public double GetNumber(string key, double defaultValue = 0) =>
        double.TryParse(Get(key), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double value) ? value : defaultValue;

    public bool GetFlag(string key, bool defaultValue = false) =>
        bool.TryParse(Get(key), out bool value) ? value : defaultValue;

    /// <summary>
    /// A copy of every stored value. Used by the host to restore theme overrides without
    /// the plugin having to be asked; not part of the contract on purpose.
    /// </summary>
    internal IReadOnlyDictionary<string, string> Snapshot()
    {
        EnsureLoaded();
        return new Dictionary<string, string>(_values, StringComparer.OrdinalIgnoreCase);
    }

    public void Set(string key, string value)
    {
        EnsureLoaded();
        _values[key] = value;
    }

    public void SetNumber(string key, double value) =>
        Set(key, value.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));

    public void SetFlag(string key, bool value) => Set(key, value ? "true" : "false");

    public void Save()
    {
        string? temporary = null;
        try
        {
            string path = PrimaryFilePath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            temporary = $"{path}.{Guid.NewGuid():N}.tmp";
            using (var stream = new FileStream(temporary, FileMode.CreateNew))
                JsonSerializer.Serialize(stream, _values, PluginJson.Options);
            File.Move(temporary, path, overwrite: true);
            temporary = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            LauncherLog.Write("plugins", $"{_pluginId}：设置写入失败 —— {error.Message}");
        }
        finally
        {
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}