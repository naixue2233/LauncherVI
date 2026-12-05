using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LauncherV.Canvas;

/// <summary>
/// One placed widget. It references a widget a plugin registered rather than naming a
/// built-in kind, so adding a plugin never means editing the layout model.
/// </summary>
internal sealed class CanvasWidget
{
    /// <summary>Unique per placement; several instances of the same widget may coexist.</summary>
    public string InstanceId { get; set; } = string.Empty;

    /// <summary>Plugin that owns the widget (built-in widgets use <see cref="CanvasLayout.BuiltInPluginId"/>).</summary>
    public string PluginId { get; set; } = string.Empty;

    /// <summary>Widget id inside that plugin.</summary>
    public string WidgetId { get; set; } = string.Empty;

    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 300;
    public double Height { get; set; } = 96;

    /// <summary>0.2 – 1.0; applies to the widget body only.</summary>
    public double Opacity { get; set; } = 1;

    /// <summary>Per-instance text, used by note-style widgets.</summary>
    public string Text { get; set; } = string.Empty;

    [JsonIgnore]
    internal double ClampedOpacity => Math.Clamp(Opacity, CanvasLayout.MinimumOpacity, 1);

    [JsonIgnore]
    internal string Key => $"{PluginId}/{WidgetId}";
}

/// <summary>
/// Offset of a shell element (greeting block, action dock) the player has moved.
/// These are laid out by the window, not by the canvas, so only the delta is stored.
/// </summary>
internal sealed class CanvasExternal
{
    public string Id { get; set; } = string.Empty;
    public double X { get; set; }
    public double Y { get; set; }
}

/// <summary>
/// The home screen's free canvas layout: placements plus the grid they snap to.
///
/// The file is plain JSON next to the launcher's other settings, so a hand-edited file
/// or a wiped profile both behave predictably — anything unreadable falls back to the
/// stock layout instead of leaving the home screen empty.
/// </summary>
internal static class CanvasLayout
{
    /// <summary>Widgets the launcher itself contributes are registered under this id.</summary>
    internal const string BuiltInPluginId = "launcher.builtin";

    internal const double GridSize = 8;
    internal const double MinimumOpacity = 0.2;
    internal const double MinimumWidth = 140;
    internal const double MinimumHeight = 56;
    internal const double StageWidth = 1280;
    internal const double StageHeight = 720;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private sealed record StoredLayout(int? Version, List<CanvasWidget>? Widgets, List<CanvasExternal>? Externals);

    private const int CurrentVersion = 3;

    /// <summary>Set once by the plugin from ISurfaceContext.DataDirectory.</summary>
    internal static string DataDirectory { get; set; } = string.Empty;

    internal static string FilePath()
    {
        string dataDir = DataDirectory;
        if (string.IsNullOrWhiteSpace(dataDir) || !Path.IsPathFullyQualified(dataDir))
            throw new IOException("The launcher data directory is unavailable.");
        return Path.Combine(dataDir, "canvas.json");
    }

    /// <summary>The layout shipped with the launcher: the cards the old home screen drew.</summary>
    internal static List<CanvasWidget> Defaults() =>
    [
        new() { InstanceId = "progress", PluginId = BuiltInPluginId, WidgetId = "progress", X = 31, Y = 22, Width = 300, Height = 96 },
        new() { InstanceId = "timeline", PluginId = BuiltInPluginId, WidgetId = "timeline", X = 31, Y = 124, Width = 300, Height = 96 },
        new() { InstanceId = "archive", PluginId = BuiltInPluginId, WidgetId = "archive", X = 31, Y = 226, Width = 300, Height = 96 },
    ];

    /// <summary>Widgets plus the shell elements the player has moved.</summary>
    internal sealed record CanvasSnapshot(List<CanvasWidget> Widgets, List<CanvasExternal> Externals);

    internal static CanvasSnapshot Load(string? path = null)
    {
        CanvasSnapshot fallback = new(Defaults(), []);
        try
        {
            using var file = File.OpenRead(path ?? FilePath());
            if (file.Length > 64 * 1024)
                return fallback;
            var stored = JsonSerializer.Deserialize<StoredLayout>(file, Json);
            if (stored is null)
                return fallback;
            var widgets = stored.Widgets is { Count: > 0 } list ? Normalize(list) : Defaults();
            return new CanvasSnapshot(widgets, NormalizeExternals(stored.Externals));
        }
        catch (Exception error) when (IsPathError(error) || error is JsonException)
        {
            return fallback;
        }
    }

    private static List<CanvasExternal> NormalizeExternals(List<CanvasExternal>? externals)
    {
        var result = new List<CanvasExternal>();
        if (externals is null)
            return result;
        foreach (var item in externals)
        {
            if (item.Id.Length == 0)
                continue;
            item.X = Math.Clamp(item.X, -StageWidth, StageWidth);
            item.Y = Math.Clamp(item.Y, -StageHeight, StageHeight);
            result.Add(item);
        }
        return result;
    }

    internal static bool Save(IReadOnlyList<CanvasWidget> widgets, IReadOnlyList<CanvasExternal>? externals = null,
        string? path = null)
    {
        string? temporaryPath = null;
        try
        {
            string targetPath = path ?? FilePath();
            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            temporaryPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
            using (var file = new FileStream(temporaryPath, FileMode.CreateNew))
                JsonSerializer.Serialize(file,
                    new StoredLayout(CurrentVersion, [.. widgets], [.. externals ?? []]), Json);
            File.Move(temporaryPath, targetPath, overwrite: true);
            temporaryPath = null;
            return true;
        }
        catch (Exception error) when (IsPathError(error))
        {
            return false;
        }
        finally
        {
            if (temporaryPath is not null)
            {
                try { File.Delete(temporaryPath); }
                catch (Exception error) when (IsPathError(error)) { }
            }
        }
    }

    /// <summary>Drop unusable entries, clamp values, and give every placement a unique id.</summary>
    private static List<CanvasWidget> Normalize(List<CanvasWidget> widgets)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<CanvasWidget>(widgets.Count);
        foreach (var widget in widgets)
        {
            if (widget.WidgetId.Length == 0)
                continue;
            if (widget.PluginId.Length == 0)
                widget.PluginId = BuiltInPluginId;
            if (widget.InstanceId.Length == 0 || !seen.Add(widget.InstanceId))
                widget.InstanceId = UniqueId(seen, widget.WidgetId);
            widget.Width = Math.Clamp(widget.Width, MinimumWidth, StageWidth);
            widget.Height = Math.Clamp(widget.Height, MinimumHeight, StageHeight);
            widget.Opacity = Math.Clamp(widget.Opacity, MinimumOpacity, 1);
            widget.X = Math.Clamp(widget.X, 0, StageWidth - MinimumWidth);
            widget.Y = Math.Clamp(widget.Y, 0, StageHeight - MinimumHeight);
            result.Add(widget);
        }
        return result.Count > 0 ? result : Defaults();
    }

    internal static string UniqueId(ISet<string> taken, string widgetId)
    {
        string root = widgetId.Length > 0 ? widgetId : "widget";
        for (int i = 1; ; i++)
        {
            string candidate = i == 1 ? root : $"{root}-{i}";
            if (taken.Add(candidate))
                return candidate;
        }
    }

    internal static double Snap(double value) => Math.Round(value / GridSize) * GridSize;

    private static bool IsPathError(Exception error) =>
        error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException
            or System.Security.SecurityException;
}