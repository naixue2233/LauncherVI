using LauncherVI.Plugins;

namespace LauncherV.Canvas;

/// <summary>
/// Render context for a widget another plugin contributed. The canvas does not expose
/// that plugin's settings or the full launcher snapshot; it only answers the pieces a
/// render callback is expected to need.
/// </summary>
internal sealed class ContributingWidgetContext : IWidgetContext
{
    private readonly Func<string, string> _text;

    internal ContributingWidgetContext(string language, Func<string, string> text, string pluginId)
    {
        Language = language;
        _text = text;
        PluginId = pluginId;
    }

    internal string PluginId { get; }

    public string Language { get; }
    public IPluginSettings Settings { get; } = new EmptyPluginSettings();
    public ILauncherInfo Launcher { get; } = new EmptyLauncherInfo();
    public WidgetPlacement Placement { get; } = new();

    public string Text(string key) => _text(key);
}

internal sealed class EmptyPluginSettings : IPluginSettings
{
    public string Get(string key, string defaultValue = "") => defaultValue;
    public double GetNumber(string key, double defaultValue = 0) => defaultValue;
    public bool GetFlag(string key, bool defaultValue = false) => defaultValue;
    public void Set(string key, string value) { }
    public void SetNumber(string key, double value) { }
    public void SetFlag(string key, bool value) { }
    public void Save() { }
}

/// <summary>Placeholder launcher info for contributed widgets; the canvas passes the real
/// data through its own widgets instead.</summary>
internal sealed class EmptyLauncherInfo : ILauncherInfo
{
    public string Version => string.Empty;
    public string Language => string.Empty;
    public int RepositoryCount => 0;
    public int DeployedCount => 0;
    public string SelectedRepository => string.Empty;
    public double? ProjectProgress => null;
    public string ProgressMilestone => string.Empty;
    public string LatestEventTitle => string.Empty;
    public string LatestEventDate => string.Empty;
    public int ProjectCount => 0;
    public int ActiveThisWeek => 0;
    public bool ArchiveIsStale => false;
    public IReadOnlyList<SaveSlotInfo> SaveSlots => [];
    public IReadOnlyList<JobInfo> ActiveJobs => [];
    public string Greeting => string.Empty;
    public MachineLoad ReadMachineLoad() => new(-1, -1, -1);
}
