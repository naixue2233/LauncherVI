namespace LauncherVI.Plugins;

/// <summary>
/// A plugin that loads mods into the game.
///
/// The launcher does not know what a mod is for any given port — one wants an extra
/// command-line switch, another reads a folder next to its executable, a third only looks
/// at an environment variable. So the contract stays at the level the launcher can honour
/// honestly: the plugin appends arguments, adds environment variables, and drops files
/// inside the game directory; the launcher performs those steps at the moment it starts
/// the game and refuses anything that would escape that directory.
///
/// <see cref="GetMods"/> is read at load time and only describes what the plugin offers
/// (used by the settings page). <see cref="Contribute"/> runs right before every launch,
/// on the UI thread, and must be quick — do file preparation elsewhere and cache it.
/// </summary>
public interface IModProvider
{
    /// <summary>What this plugin can load. Shown in settings; never null.</summary>
    IEnumerable<ModDefinition> GetMods();

    /// <summary>
    /// Everything to apply to this launch, or null to leave it alone. Called once per
    /// launch after the plan is built; exceptions are logged and the launch continues
    /// without this plugin's contribution.
    /// </summary>
    ModContribution? Contribute(ModLaunchContext context);
}

/// <summary>
/// A plugin that wants to know when the game starts and stops. Separate from
/// <see cref="IModProvider"/> because a HUD, a server-address switcher or a recorder has
/// nothing to contribute to the command line but still needs the timing.
/// </summary>
public interface ILaunchObserver
{
    void OnGameLaunching(LaunchSessionInfo session);

    void OnGameStarted(LaunchSessionInfo session);

    void OnGameExited(GameExitInfo session);
}

/// <summary>One mod a plugin can load. Purely descriptive.</summary>
public sealed class ModDefinition
{
    /// <summary>Unique within the plugin; the host shows it prefixed with the plugin id.</summary>
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Version { get; set; } = "1.0.0";

    public string Description { get; set; } = string.Empty;

    /// <summary>Repository id this mod targets, or empty for every repository.</summary>
    public string RepositoryId { get; set; } = string.Empty;

    /// <summary>
    /// When false the mod shows up in settings but is not applied unless the player turns
    /// it on through <see cref="ModLaunchContext.Settings"/>.
    /// </summary>
    public bool EnabledByDefault { get; set; } = true;
}

/// <summary>What the launcher is about to start, handed to <see cref="IModProvider.Contribute"/>.</summary>
public sealed class ModLaunchContext
{
    /// <summary>Repository id of the port being launched.</summary>
    public string RepositoryId { get; set; } = string.Empty;

    /// <summary>Repository display name, or the id when the launcher has no better name.</summary>
    public string RepositoryName { get; set; } = string.Empty;

    /// <summary>Installed version label, or empty.</summary>
    public string RepositoryVersion { get; set; } = string.Empty;

    /// <summary>Full path of the process that will be started.</summary>
    public string GameExecutable { get; set; } = string.Empty;

    /// <summary>Working directory of the process; file actions are confined to it.</summary>
    public string GameDirectory { get; set; } = string.Empty;

    /// <summary>Arguments as built so far. Read-only: contribute through <see cref="ModContribution"/>.</summary>
    public IReadOnlyList<string> Arguments { get; set; } = [];

    /// <summary>Environment as built so far.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; set; } =
        new Dictionary<string, string>();

    /// <summary>This plugin's own settings, so a mod can be toggled per player.</summary>
    public IPluginSettings Settings { get; set; } = null!;

    /// <summary>Per-plugin log, written into the launcher log.</summary>
    public IPluginLog Log { get; set; } = null!;
}

/// <summary>What one launch gets from one plugin. Every list is optional.</summary>
public sealed class ModContribution
{
    /// <summary>Arguments appended to the game's argv, in order.</summary>
    public List<string> Arguments { get; } = [];

    /// <summary>Environment variables added for the child process.</summary>
    public Dictionary<string, string> Environment { get; } = new(StringComparer.Ordinal);

    /// <summary>Files and folders to prepare inside the game directory before it starts.</summary>
    public List<ModFileAction> Files { get; } = [];

    /// <summary>Lines written to the launch job log, so the player sees what was loaded.</summary>
    public List<string> Notes { get; } = [];

    public bool IsEmpty =>
        Arguments.Count == 0 && Environment.Count == 0 && Files.Count == 0 && Notes.Count == 0;
}

/// <summary>What a <see cref="ModFileAction"/> does.</summary>
public enum ModFileActionKind
{
    /// <summary>Copy <see cref="ModFileAction.SourcePath"/> to the relative target.</summary>
    Copy,

    /// <summary>Create the relative folder (and parents) if it does not exist.</summary>
    EnsureDirectory,

    /// <summary>Delete the relative file or folder if it exists.</summary>
    Delete,

    /// <summary>Let the mod write the target itself; the launcher only makes sure the parent exists.</summary>
    TouchDirectory,
}

/// <summary>
/// One filesystem step inside the game directory.
///
/// <see cref="RelativeTarget"/> is always relative and confined to the game directory; the
/// launcher rejects anything that resolves outside it, so a plugin cannot use a mod as a
/// way to write to arbitrary paths.
/// </summary>
public sealed class ModFileAction
{
    public ModFileActionKind Kind { get; set; } = ModFileActionKind.Copy;

    /// <summary>Absolute source path. Required for <see cref="ModFileActionKind.Copy"/>.</summary>
    public string SourcePath { get; set; } = string.Empty;

    /// <summary>Target relative to the game directory, e.g. <c>mods/fastloader.dll</c>.</summary>
    public string RelativeTarget { get; set; } = string.Empty;

    /// <summary>Overwrite an existing target. Default true.</summary>
    public bool Overwrite { get; set; } = true;
}

/// <summary>A game launch that is about to happen.</summary>
public sealed class LaunchSessionInfo
{
    public string RepositoryId { get; set; } = string.Empty;
    public string Executable { get; set; } = string.Empty;

    /// <summary>Final argv, including everything plugins contributed.</summary>
    public IReadOnlyList<string> Arguments { get; set; } = [];

    public string WorkingDirectory { get; set; } = string.Empty;

    /// <summary>Final environment, including everything plugins contributed.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; set; } =
        new Dictionary<string, string>();

    /// <summary>Filled once the process exists; 0 while it is still being started.</summary>
    public int ProcessId { get; set; }
}

/// <summary>A game launch that has ended.</summary>
public sealed class GameExitInfo
{
    public string RepositoryId { get; set; } = string.Empty;
    public string Executable { get; set; } = string.Empty;

    /// <summary>Process exit code, or -1 when the process was killed and no code is available.</summary>
    public int ExitCode { get; set; } = -1;

    /// <summary>How long the game ran, in seconds.</summary>
    public double DurationSeconds { get; set; }
}
