using System.IO;
using LauncherVI.Engine;
using LauncherVI.Plugins;
using Microsoft.UI.Xaml;
using Windows.UI;

namespace LauncherVI;

/// <summary>
/// The window-side half of the plugin contract. Implemented by <see cref="MainWindow"/> so
/// plugin services never reach into window internals directly; the indirection also keeps
/// the services testable without a window.
/// </summary>
internal interface IPluginHostBridge
{
    ThemeSnapshot SnapshotTheme();

    IReadOnlyList<ThemePackInfo> ThemePacks();

    bool ActivateThemePack(string themePackId);

    bool WindowIsActive { get; }

    bool WindowIsMinimized { get; }

    void ShowNotice(string title, string detail);

    /// <summary>建一枚和主界面一模一样的身份标签；认不出的 rank id 返回 null。</summary>
    FrameworkElement? CreateRankBadge(string rankId, string? colorId);

    MachineLoad ReadMachineLoad();
}

/// <summary>Palette keys the shell actually paints with, in a stable order.</summary>
internal static class PluginPaletteKeys
{
    internal static readonly string[] Overridable =
    [
        "SurfaceBrush", "LineBrush", "TextBrush", "MutedBrush", "AccentBrush",
        "AccentLabelBrush", "BadgeBrush", "BadgeLabelBrush", "FocusBrush", "FocusHaloBrush",
        "GreetingAccentBrush", "GreetingOnlineBrush", "SurfaceHoverBrush", "SurfacePressedBrush",
        "SurfaceHoverBorderBrush", "RailButtonHoverBrush", "RailButtonHoverForegroundBrush",
        "RailButtonPressedBrush",
    ];

    internal static bool IsOverridable(string key) =>
        Overridable.Contains(key, StringComparer.OrdinalIgnoreCase);

    /// <summary>Brush keys that would make the launcher unreadable when fully transparent.</summary>
    internal static bool MustStayVisible(string key) =>
        key is "SurfaceBrush" or "TextBrush" or "MutedBrush";
}

/// <summary>
/// Per-plugin view of the theme. Reads the live snapshot from the window, writes go through
/// the host's shared override table so several theme plugins cannot silently fight over one
/// brush without the launcher knowing.
/// </summary>
internal sealed class PluginThemeService : IThemeService
{
    private readonly PluginManifest _manifest;
    private readonly LauncherPluginHost _owner;
    private readonly IPluginHostBridge _bridge;
    private readonly IPluginSettings _settings;

    internal PluginThemeService(PluginManifest manifest, LauncherPluginHost owner,
        IPluginHostBridge bridge, IPluginSettings settings)
    {
        _manifest = manifest;
        _owner = owner;
        _bridge = bridge;
        _settings = settings;
    }

    public ThemeSnapshot Current => _bridge.SnapshotTheme();

    public event EventHandler<ThemeChangedEventArgs>? Changed;

    internal void RaiseChanged()
    {
        try
        {
            Changed?.Invoke(this, new ThemeChangedEventArgs(Current));
        }
        catch (Exception error)
        {
            _owner.LogFor(_manifest.Id).Error("主题变更处理失败", error);
        }
    }

    public IReadOnlyList<ThemePackInfo> Packs => _bridge.ThemePacks();

    public bool ActivateThemePack(string themePackId)
    {
        if (string.IsNullOrWhiteSpace(themePackId))
            return false;
        bool switched = _bridge.ActivateThemePack(themePackId);
        if (!switched)
            _owner.LogFor(_manifest.Id).Warn($"主题包不存在：{themePackId}");
        return switched;
    }

    public IReadOnlyList<string> OverridableBrushKeys => PluginPaletteKeys.Overridable;

    public IReadOnlyDictionary<string, Color> BrushOverrides => _owner.OverridesOf(_manifest.Id);

    public bool OverrideBrush(string brushKey, Color color)
    {
        if (!_owner.CanThemeOverride(_manifest, out string reason))
        {
            _owner.LogFor(_manifest.Id).Warn($"改主题被拒绝：{reason}");
            return false;
        }
        if (!PluginPaletteKeys.IsOverridable(brushKey))
        {
            _owner.LogFor(_manifest.Id).Warn($"未知画刷键：{brushKey}");
            return false;
        }
        if (color.A == 0 && PluginPaletteKeys.MustStayVisible(brushKey))
        {
            _owner.LogFor(_manifest.Id).Warn($"拒绝把 {brushKey} 设为全透明（会让界面不可读）");
            return false;
        }

        _owner.SetBrushOverride(_manifest.Id, brushKey, color, _settings);
        return true;
    }

    public bool ClearBrushOverride(string brushKey) =>
        _owner.ClearBrushOverride(_manifest.Id, brushKey, _settings);

    public void ClearBrushOverrides() => _owner.ClearBrushOverrides(_manifest.Id, _settings);
}

/// <summary>Window facts and the launcher's own notice window.</summary>
internal sealed class PluginWindowService : IHostWindowState
{
    private readonly IPluginHostBridge _bridge;
    private readonly IHostWindowState _state;

    internal PluginWindowService(IPluginHostBridge bridge, IHostWindowState state)
    {
        _bridge = bridge;
        _state = state;
    }

    public bool IsActive => _state.IsActive;

    public bool IsMinimized => _state.IsMinimized;

    public event EventHandler<bool>? ActiveChanged
    {
        add => _state.ActiveChanged += value;
        remove => _state.ActiveChanged -= value;
    }

    public event EventHandler<bool>? MinimizedChanged
    {
        add => _state.MinimizedChanged += value;
        remove => _state.MinimizedChanged -= value;
    }

    public void ShowNotice(string title, string detail) =>
        _bridge.ShowNotice(title ?? string.Empty, detail ?? string.Empty);
}

/// <summary>
/// 宿主自己的身份标签工厂。标签本身由窗口创建（动效、圆角、高对比度都在窗口那边），
/// 这里只做一层转发，插件拿到的就是主界面昵称旁那一枚。
/// </summary>
internal sealed class PluginRankBadgeService : IRankBadgeService
{
    private readonly IPluginHostBridge _bridge;

    internal PluginRankBadgeService(IPluginHostBridge bridge) => _bridge = bridge;

    public FrameworkElement? Create(string rankId, string? colorId = null) =>
        string.IsNullOrWhiteSpace(rankId) ? null : _bridge.CreateRankBadge(rankId.Trim(), colorId);
}

/// <summary>
/// A plugin's own folder, with containment enforced here rather than trusted to the plugin.
/// </summary>
internal sealed class PluginStorageService : IStorageService
{
    private readonly string _pluginId;
    private readonly Func<string> _folder;
    private readonly bool _allowWrite;

    internal PluginStorageService(string pluginId, Func<string> folder, bool allowWrite)
    {
        _pluginId = pluginId;
        _folder = folder;
        _allowWrite = allowWrite;
    }

    public string Directory => Path.Combine(_folder(), "data");

    public string Resolve(string relativePath)
    {
        string root = Directory;
        if (string.IsNullOrWhiteSpace(relativePath))
            return root;

        string cleaned = relativePath.Replace('\\', '/').Trim();
        if (cleaned.StartsWith('/') || Path.IsPathRooted(relativePath))
            return string.Empty;
        if (cleaned.Split('/').Any(part => part == ".."))
            return string.Empty;

        string full = Path.GetFullPath(Path.Combine(root, cleaned));
        string rootFull = Path.GetFullPath(root);
        return full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
               || string.Equals(full, rootFull, StringComparison.OrdinalIgnoreCase)
            ? full
            : string.Empty;
    }

    public bool TryReadText(string relativePath, out string text)
    {
        text = string.Empty;
        string path = Resolve(relativePath);
        if (path.Length == 0 || !File.Exists(path))
            return false;
        try
        {
            text = File.ReadAllText(path);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("plugins", $"{_pluginId}：读文件失败 {relativePath} —— {error.Message}");
            return false;
        }
    }

    public bool TryWriteText(string relativePath, string text)
    {
        if (!_allowWrite)
        {
            LauncherLog.Write("plugins", $"{_pluginId}：没有 storage.write 能力，拒绝写 {relativePath}");
            return false;
        }
        string path = Resolve(relativePath);
        if (path.Length == 0)
        {
            LauncherLog.Write("plugins", $"{_pluginId}：拒绝写越界路径 {relativePath}");
            return false;
        }
        try
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text ?? string.Empty);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("plugins", $"{_pluginId}：写文件失败 {relativePath} —— {error.Message}");
            return false;
        }
    }

    public bool TryDelete(string relativePath)
    {
        if (!_allowWrite)
        {
            LauncherLog.Write("plugins", $"{_pluginId}：没有 storage.write 能力，拒绝删除 {relativePath}");
            return false;
        }
        string path = Resolve(relativePath);
        if (path.Length == 0)
            return false;
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            else if (System.IO.Directory.Exists(path))
                System.IO.Directory.Delete(path, recursive: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            LauncherLog.Write("plugins", $"{_pluginId}：删除失败 {relativePath} —— {error.Message}");
            return false;
        }
    }

    public bool Exists(string relativePath)
    {
        string path = Resolve(relativePath);
        return path.Length > 0 && (File.Exists(path) || System.IO.Directory.Exists(path));
    }
}

/// <summary>Machine facts, sharing the launcher's sampler.</summary>
internal sealed class PluginSystemService : ISystemService
{
    private readonly Func<MachineLoad> _load;

    internal PluginSystemService(Func<MachineLoad> load) => _load = load;

    public int ProcessorCount => Environment.ProcessorCount;

    public string OsVersion => Environment.OSVersion.Version.ToString();

    public MachineLoad ReadLoad() => _load();
}

/// <summary>One bus per launcher window; every plugin subscribes to the same events.</summary>
internal sealed class PluginEventBus : ILauncherEvents
{
    public event EventHandler<LanguageChangedEventArgs>? LanguageChanged;

    public event EventHandler<RepositoryChangedEventArgs>? RepositoryChanged;

    internal void RaiseLanguageChanged(string language)
    {
        try
        {
            LanguageChanged?.Invoke(this, new LanguageChangedEventArgs(language));
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"语言事件处理失败：{error.Message}");
        }
    }

    internal void RaiseRepositoryChanged(string repositoryId, string repositoryName)
    {
        try
        {
            RepositoryChanged?.Invoke(this, new RepositoryChangedEventArgs(repositoryId, repositoryName));
        }
        catch (Exception error)
        {
            LauncherLog.Write("plugins", $"仓库事件处理失败：{error.Message}");
        }
    }
}
