namespace LauncherVI.Plugins;

/// <summary>
/// The single interface a plugin entry type implements. The host constructs it once,
/// calls <see cref="Initialize"/>, and calls <see cref="Shutdown"/> on exit.
/// </summary>
public interface ILauncherPlugin
{
    /// <summary>
    /// Called before anything else. The host already validated the manifest, so this
    /// only needs to wire the plugin up against the services it was granted.
    /// </summary>
    void Initialize(IPluginHost host);

    /// <summary>Best-effort cleanup. Exceptions here are logged and ignored.</summary>
    void Shutdown();
}

/// <summary>
/// Supplies widgets to the launcher's home canvas. One plugin may return any number.
/// </summary>
public interface IWidgetProvider
{
    /// <summary>Descriptors are read once at load; <see cref="WidgetDescriptor.Render"/> is called whenever data changes.</summary>
    IEnumerable<WidgetDescriptor> GetWidgets();
}

/// <summary>Supplies extra commands to the launcher (shown in the widget toolbar / command list).</summary>
public interface ICommandProvider
{
    IEnumerable<PluginCommand> GetCommands();
}

/// <summary>A widget the launcher can place on the canvas.</summary>
public sealed class WidgetDescriptor
{
    /// <summary>Unique across all plugins; the host prefixes it with the plugin id.</summary>
    public string Id { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    /// <summary>Localized titles keyed by language code.</summary>
    public Dictionary<string, string> Titles { get; set; } = [];

    public string Glyph { get; set; } = "\uE8A5";

    public double PreferredWidth { get; set; } = 260;

    public double PreferredHeight { get; set; } = 96;

    /// <summary>
    /// Builds the widget body. Called on the UI thread whenever the host refreshes, so it
    /// must be quick and must not block. Returning null renders a placeholder.
    /// </summary>
    public Func<IWidgetContext, UiNode?>? Render { get; set; }

    /// <summary>
    /// A body fixed at load time, used when <see cref="Render"/> is null. Declarative
    /// (JSON-only) widgets fill this in from the manifest.
    /// </summary>
    public UiNode? Body { get; set; }
}

/// <summary>A command a plugin exposes to the launcher UI.</summary>
public sealed class PluginCommand
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Glyph { get; set; } = "\uE8A5";
    public string Description { get; set; } = string.Empty;

    /// <summary>Invoked on the UI thread. Exceptions are logged against the plugin.</summary>
    public Action? Execute { get; set; }
}

/// <summary>Per-render context handed to <see cref="WidgetDescriptor.Render"/>.</summary>
public interface IWidgetContext
{
    /// <summary>Language code the launcher is running in (<c>zh-CN</c>, <c>en</c>, …).</summary>
    string Language { get; }

    /// <summary>Resolves a string from this plugin's own resources, then the launcher's.</summary>
    string Text(string key);

    /// <summary>This plugin's private settings.</summary>
    IPluginSettings Settings { get; }

    /// <summary>Read-only view of launcher data.</summary>
    ILauncherInfo Launcher { get; }

    /// <summary>The placement this render is for (useful for per-instance state).</summary>
    WidgetPlacement Placement { get; }
}

/// <summary>Where a widget instance sits on the canvas and how it looks.</summary>
public sealed class WidgetPlacement
{
    public string InstanceId { get; set; } = string.Empty;
    public string PluginId { get; set; } = string.Empty;
    public string WidgetId { get; set; } = string.Empty;
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double Opacity { get; set; } = 1;
}

/// <summary>What a plugin may ask of the launcher.</summary>
public interface IPluginHost
{
    /// <summary>This plugin's manifest, already validated.</summary>
    PluginManifest Manifest { get; }

    IPluginLog Log { get; }

    /// <summary>Read-only launcher facts and data.</summary>
    ILauncherInfo Launcher { get; }

    /// <summary>
    /// Network access that honours the player's 连接 settings (proxy / mirror). Plugin
    /// traffic should go through this rather than a bare <c>HttpClient</c>.
    /// </summary>
    IHttpAccess Http { get; }

    /// <summary>Window state and the launcher notice window.</summary>
    IHostWindowState Window { get; }

    /// <summary>
    /// The player's website account. Read it at render time (it is cheap); it is never null,
    /// and reports <see cref="IPluginAccount.SignedIn"/> = false while nobody is signed in,
    /// so a plugin that only wants the account channel can ask and fall back to anonymous.
    /// </summary>
    IPluginAccount Account { get; }

    /// <summary>
    /// The launcher's live appearance, plus the palette brushes this plugin may replace.
    /// Reading is always allowed; writing needs the <c>theme.override</c> capability.
    /// </summary>
    IThemeService Theme { get; }

    /// <summary>A private, path-contained folder for this plugin's own files.</summary>
    IStorageService Storage { get; }

    /// <summary>Machine facts and the shared load sampler.</summary>
    ISystemService System { get; }

    /// <summary>Language and repository changes.</summary>
    ILauncherEvents Events { get; }

    /// <summary>
    /// 启动器自己的身份标签。要显示 <c>rankTags</c> 徽章就直接要一枚，不要自己画 ——
    /// 主界面那枚带金属薄膜动效，还跟随窗口圆角与高对比度。
    /// </summary>
    IRankBadgeService Badges { get; }

    /// <summary>
    /// Mods this plugin offers, merged from its manifest and from
    /// <see cref="IModProvider.GetMods"/>. Empty for a plugin that loads no mods.
    /// </summary>
    IReadOnlyList<ModDefinition> Mods { get; }

    /// <summary>
    /// Asks the host to re-render this plugin's widgets. The host coalesces calls, so a
    /// timer that ticks every second is fine.
    /// </summary>
    void RequestRefresh();

    /// <summary>Raises one of this plugin's commands, if it declared one with that id.</summary>
    void ExecuteCommand(string commandId);

    /// <summary>
    /// Whether the manifest declared <paramref name="capability"/> and the player has not
    /// switched it off. A plugin should ask before promising the player a feature.
    /// </summary>
    bool HasCapability(string capability);
}

/// <summary>
/// Optional: called after the player changed a value in the launcher's 插件 menu, so a
/// running plugin can apply it without being switched off and on again.
///
/// A plugin that does not implement this still gets the new values — it just reads them on
/// its next load (manifest edits and the menu write the same <c>settings.json</c>). The call
/// arrives on the UI thread; keep it short, and do not throw (the host logs and continues).
/// </summary>
public interface IPluginSettingsObserver
{
    void OnSettingsChanged();
}

/// <summary>Read-only launcher data a plugin may render.</summary>
public interface ILauncherInfo
{
    string Version { get; }
    string Language { get; }

    /// <summary>Number of repositories the launcher knows about.</summary>
    int RepositoryCount { get; }

    /// <summary>Number deployed right now.</summary>
    int DeployedCount { get; }

    /// <summary>Currently selected repository id, or empty.</summary>
    string SelectedRepository { get; }

    /// <summary>Overall project progress from the cloud archive, or null when unknown.</summary>
    double? ProjectProgress { get; }

    /// <summary>Milestone line that goes with <see cref="ProjectProgress"/>.</summary>
    string ProgressMilestone { get; }

    /// <summary>Headline of the most recent engineering event, or empty.</summary>
    string LatestEventTitle { get; }

    /// <summary>Date label for <see cref="LatestEventTitle"/>.</summary>
    string LatestEventDate { get; }

    /// <summary>Projects counted in the cloud archive.</summary>
    int ProjectCount { get; }

    /// <summary>Projects pushed to within the last week.</summary>
    int ActiveThisWeek { get; }

    /// <summary>True when the shown archive data came from the bundled snapshot.</summary>
    bool ArchiveIsStale { get; }

    /// <summary>Save slots found on this machine.</summary>
    IReadOnlyList<SaveSlotInfo> SaveSlots { get; }

    /// <summary>Running launcher jobs.</summary>
    IReadOnlyList<JobInfo> ActiveJobs { get; }

    /// <summary>Current greeting line for the time of day.</summary>
    string Greeting { get; }

    /// <summary>
    /// Live machine load, in percent. <c>-1</c> means "not measurable here".
    /// Plugins that draw a monitor call this on their own schedule.
    /// </summary>
    MachineLoad ReadMachineLoad();
}

/// <summary>CPU / GPU / memory usage sample, in percent (-1 = unavailable).</summary>
public readonly record struct MachineLoad(double Cpu, double Gpu, double Memory);

public sealed class SaveSlotInfo
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Modified { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public bool IsActive { get; set; }
}

public sealed class JobInfo
{
    public string Id { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public double Percent { get; set; }
}