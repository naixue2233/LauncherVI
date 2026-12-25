using System.IO;
using System.Text.Json;
using LauncherVI.Engine;

namespace LauncherVI;

internal sealed class WidgetCardPosition
{
    public bool Custom { get; set; }
    public double XRatio { get; set; }
    public double YRatio { get; set; }
}

internal sealed class LauncherWidgetSettings
{
    public bool LockLayout { get; set; } = false;
    public bool EnablePlayability { get; set; } = true;
    public bool EnableFps { get; set; } = true;
    public string GpuOverride { get; set; } = string.Empty;
    public int RefreshMinutes { get; set; } = 10;
    public Dictionary<string, bool> PluginWidgets { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, WidgetCardPosition> Positions { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, WidgetCardPosition> ModernPositions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    internal Dictionary<string, WidgetCardPosition> PositionsFor(bool modernHome) =>
        modernHome ? ModernPositions : Positions;

    public bool IsPluginWidgetEnabled(string key) =>
        string.IsNullOrWhiteSpace(key) || !PluginWidgets.TryGetValue(key, out bool enabled) || enabled;

    public void SetPluginWidgetEnabled(string key, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(key))
            return;
        PluginWidgets[key] = enabled;
    }
}

internal static class LauncherWidgetSettingsStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    internal static string FilePath => Path.Combine(LauncherPaths.DataDir, "widgets.json");

    internal static LauncherWidgetSettings Load()
    {
        try
        {
            string path = FilePath;
            if (!File.Exists(path))
                return new LauncherWidgetSettings();

            using var stream = File.OpenRead(path);
            var parsed = JsonSerializer.Deserialize<LauncherWidgetSettings>(stream, Json);
            if (parsed is null)
                return new LauncherWidgetSettings();

            return Normalize(parsed);
        }
        catch (Exception error) when (IsPathError(error) || error is JsonException)
        {
            return new LauncherWidgetSettings();
        }
    }

    internal static bool Save(LauncherWidgetSettings settings)
    {
        string? temporaryPath = null;
        try
        {
            var normalized = Normalize(settings);
            string path = FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            temporaryPath = $"{path}.{Guid.NewGuid():N}.tmp";
            using (var file = new FileStream(temporaryPath, FileMode.CreateNew))
                JsonSerializer.Serialize(file, normalized, Json);
            File.Move(temporaryPath, path, overwrite: true);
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

    internal static bool IsPluginWidgetEnabled(LauncherWidgetSettings settings, string key) =>
        settings.IsPluginWidgetEnabled(key);

    internal static void SetPluginWidgetEnabled(LauncherWidgetSettings settings, string key, bool enabled) =>
        settings.SetPluginWidgetEnabled(key, enabled);

    private static LauncherWidgetSettings Normalize(LauncherWidgetSettings source)
    {
        var pluginWidgets = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        if (source.PluginWidgets is not null)
        {
            foreach (var (key, value) in source.PluginWidgets)
            {
                if (!string.IsNullOrWhiteSpace(key))
                    pluginWidgets[key.Trim()] = value;
            }
        }

        return new LauncherWidgetSettings
        {
            LockLayout = source.LockLayout,
            EnablePlayability = source.EnablePlayability,
            EnableFps = source.EnableFps,
            GpuOverride = (source.GpuOverride ?? string.Empty).Trim(),
            RefreshMinutes = source.RefreshMinutes <= 0 ? 10 : Math.Clamp(source.RefreshMinutes, 2, 60),
            PluginWidgets = pluginWidgets,
            Positions = NormalizePositions(source.Positions),
            ModernPositions = NormalizePositions(source.ModernPositions),
        };
    }

    private static Dictionary<string, WidgetCardPosition> NormalizePositions(Dictionary<string, WidgetCardPosition>? source)
    {
        var positions = new Dictionary<string, WidgetCardPosition>(StringComparer.OrdinalIgnoreCase);
        if (source is null) return positions;
        foreach (var (key, value) in source)
        {
            if (string.IsNullOrWhiteSpace(key) || value is null)
                continue;
            positions[key.Trim()] = new WidgetCardPosition
            {
                Custom = value.Custom,
                XRatio = Math.Clamp(value.XRatio, 0, 1),
                YRatio = Math.Clamp(value.YRatio, 0, 1),
            };
        }
        return positions;
    }

    private static bool IsPathError(Exception error) => error is IOException or UnauthorizedAccessException
        or ArgumentException or NotSupportedException or System.Security.SecurityException;
}
