using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI.Plugins;

/// <summary>
/// A plugin that contributes a piece of live UI to the launcher's home screen.
///
/// This is the escape hatch from the declarative <see cref="UiNode"/> tree: a widget made
/// of text and icons needs no code, but something like the free-form canvas needs real
/// controls, gestures and its own persistence. Such a plugin returns a fully built
/// <see cref="FrameworkElement"/> and the host only decides where it goes.
///
/// The returned element is owned by the plugin: build it once, keep it, and update it
/// yourself. The host will not rebuild it on every refresh.
/// </summary>
public interface ISurfaceProvider
{
    /// <summary>
    /// Build (or return the already built) root element. Called once on the UI thread.
    /// Returning null means the plugin contributes no surface right now.
    /// </summary>
    FrameworkElement? CreateSurface(ISurfaceContext context);
}

/// <summary>What a surface plugin may ask of the launcher while building and running.</summary>
public interface ISurfaceContext
{
    /// <summary>Resolves palette brushes so the surface matches the launcher theme.</summary>
    Brush Brush(string key);

    /// <summary>Launcher language code (<c>zh-CN</c>, <c>en</c>, …).</summary>
    string Language { get; }

    /// <summary>Resolves a launcher UI string, so a surface speaks the same language.</summary>
    string Text(string key);

    /// <summary>Read-only launcher data.</summary>
    ILauncherInfo Launcher { get; }

    /// <summary>This plugin's private settings.</summary>
    IPluginSettings Settings { get; }

    IPluginLog Log { get; }

    /// <summary>Writes the surface's layout file next to the launcher's own settings.</summary>
    string DataDirectory { get; }

    /// <summary>Logical size of the home stage the surface is placed into.</summary>
    double StageWidth { get; }

    double StageHeight { get; }

    /// <summary>
    /// Every widget other plugins contribute, so a canvas surface can offer them in its
    /// add menu. Recomputed each time it is read.
    /// </summary>
    IReadOnlyList<HostWidgetContribution> Widgets { get; }

    /// <summary>
    /// Shell elements the surface is allowed to move (greeting, account block, dock).
    /// The host keeps ownership; the surface only applies offsets.
    /// </summary>
    IReadOnlyList<HostMovableElement> Movables { get; }

    /// <summary>
    /// Enable or disable the launcher's own controls (launch button, account, dock).
    ///
    /// A surface that enters an editing mode should call this with <c>false</c>: a drag
    /// that started on the launch button would otherwise deploy the game. The host
    /// restores them when the surface is disposed or the plugin is disabled.
    /// </summary>
    void SetShellInteractive(bool enabled);
}

/// <summary>Palette keys a surface may resolve through <see cref="ISurfaceContext.Brush"/>.</summary>
public static class ThemeBrushKeys
{
    public const string Surface = "SurfaceBrush";
    public const string Line = "LineBrush";
    public const string Text = "TextBrush";
    public const string Muted = "MutedBrush";
    public const string Accent = "AccentBrush";
    public const string Soft = "BadgeBrush";
    public const string SoftText = "BadgeLabelBrush";
    public const string Greeting = "GreetingAccentBrush";

    public static readonly string[] All =
        [Surface, Line, Text, Muted, Accent, Soft, SoftText, Greeting];
}