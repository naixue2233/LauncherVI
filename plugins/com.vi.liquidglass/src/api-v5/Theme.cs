using Microsoft.UI;
using Windows.UI;

namespace LauncherVI.Plugins;

/// <summary>
/// Everything a plugin may read about the launcher's live appearance, and the one thing it
/// may change: individual palette brushes.
///
/// The read side is a snapshot, not a live view — take one when you need it, subscribe to
/// <see cref="Changed"/> to know when to take another. The write side goes through the
/// same palette the launcher itself paints with, so a plugin theme and the shell always
/// agree; a brush the plugin never touched keeps following the player's own theme.
/// </summary>
public interface IThemeService
{
    /// <summary>The palette and appearance settings in effect right now.</summary>
    ThemeSnapshot Current { get; }

    /// <summary>Raised on the UI thread after the player changed theme, accent or window style.</summary>
    event EventHandler<ThemeChangedEventArgs>? Changed;

    /// <summary>Theme packs installed on this machine, newest first. Empty when none.</summary>
    IReadOnlyList<ThemePackInfo> Packs { get; }

    /// <summary>Switches the active theme pack. Returns false when the pack is unknown.</summary>
    bool ActivateThemePack(string themePackId);

    /// <summary>Palette keys a plugin may override; the same list the shell paints with.</summary>
    IReadOnlyList<string> OverridableBrushKeys { get; }

    /// <summary>
    /// Replaces one palette brush. Requires the <c>theme.override</c> capability and the
    /// player's "let plugins restyle the launcher" switch; returns false otherwise.
    ///
    /// The change is visible immediately and is remembered in this plugin's settings, so a
    /// restyle survives a restart. Overriding <c>SurfaceBrush</c> to a fully transparent
    /// colour is refused: a theme must not make the launcher unreadable.
    /// </summary>
    bool OverrideBrush(string brushKey, Color color);

    /// <summary>Drops one override so the brush follows the player's palette again.</summary>
    bool ClearBrushOverride(string brushKey);

    /// <summary>Drops every override this plugin made.</summary>
    void ClearBrushOverrides();

    /// <summary>The overrides this plugin currently holds, keyed by palette key.</summary>
    IReadOnlyDictionary<string, Color> BrushOverrides { get; }
}

/// <summary>
/// A frozen view of the launcher's look. Colours stay valid after the theme changes; the
/// snapshot simply becomes stale and <see cref="IThemeService.Current"/> returns a new one.
/// </summary>
public sealed class ThemeSnapshot
{
    /// <summary>Active theme pack id, or empty when the player uses the built-in look.</summary>
    public string ThemePackId { get; set; } = string.Empty;

    /// <summary>Display name of the active theme pack, or empty.</summary>
    public string ThemePackName { get; set; } = string.Empty;

    public bool IsDark { get; set; }

    public bool HighContrast { get; set; }

    /// <summary>True when the window uses the rounded Windows 11 style.</summary>
    public bool Rounded { get; set; }

    /// <summary>Window style as the player sees it: <c>Windows10</c> or <c>Windows11</c>.</summary>
    public string WindowStyle { get; set; } = "Windows11";

    /// <summary>Backdrop material: <c>Solid</c>, <c>Mica</c>, <c>MicaAlt</c>, <c>AcrylicThin</c> or <c>AcrylicBase</c>.</summary>
    public string Material { get; set; } = "Mica";

    /// <summary>Motion preference: <c>Full</c> or <c>Speed</c>.</summary>
    public string MotionEffects { get; set; } = "Full";

    /// <summary>UI scale factor the shell was laid out with (1 = 100%).</summary>
    public double UiScale { get; set; } = 1;

    /// <summary>The palette, keyed by the same names as <see cref="ThemeBrushKeys.All"/>.</summary>
    public IReadOnlyDictionary<string, Color> Palette { get; set; } = new Dictionary<string, Color>();

    /// <summary>Accent colour without the # (for example <c>FF5C9D</c>).</summary>
    public string AccentHex { get; set; } = string.Empty;

    /// <summary>Convenience read of <see cref="Palette"/> with a fallback.</summary>
    public Color ColorOf(string key, Color fallback = default) =>
        Palette.TryGetValue(key, out Color color) ? color : fallback;

    /// <summary>Accent in a form XAML accepts.</summary>
    public Color Accent => ColorOf(ThemeBrushKeys.Accent, Colors.White);
}

/// <summary>One theme pack installed on this machine.</summary>
public sealed class ThemePackInfo
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Author { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;

    /// <summary>Accent the pack asks for, without <c>#</c>; empty when the pack has none.</summary>
    public string AccentHex { get; set; } = string.Empty;

    /// <summary>True for the pack the launcher is currently playing.</summary>
    public bool IsActive { get; set; }
}

/// <summary>Carries the fresh snapshot so a handler does not have to re-read it.</summary>
public sealed class ThemeChangedEventArgs : EventArgs
{
    public ThemeChangedEventArgs(ThemeSnapshot snapshot) => Snapshot = snapshot;

    public ThemeSnapshot Snapshot { get; }
}
