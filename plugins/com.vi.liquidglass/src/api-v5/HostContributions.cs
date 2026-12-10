using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI.Plugins;

/// <summary>
/// One widget another plugin contributes to the home canvas.
///
/// The canvas is itself a plugin, so it cannot see the host's private registries. The
/// host hands it these contributions instead, and the canvas decides how to draw them.
/// </summary>
public sealed class HostWidgetContribution
{
    /// <summary>Plugin that owns the widget (<c>launcher.builtin</c> for host widgets).</summary>
    public string PluginId { get; set; } = string.Empty;

    public string WidgetId { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public string Glyph { get; set; } = "\uE8A5";

    public double PreferredWidth { get; set; } = 260;

    public double PreferredHeight { get; set; } = 96;

    /// <summary>Declarative body, when the contributing plugin provided one.</summary>
    public UiNode? Body { get; set; }

    /// <summary>Code body, when the contributing plugin renders dynamically.</summary>
    public Func<IWidgetContext, UiNode?>? Render { get; set; }
}

/// <summary>
/// A shell element (greeting text, account block, action dock) the canvas plugin may
/// reposition. The host owns these elements; the plugin only moves them.
/// </summary>
public sealed class HostMovableElement
{
    public string Id { get; set; } = string.Empty;

    /// <summary>The live element. Only ever touch it on the UI thread.</summary>
    public FrameworkElement? Element { get; set; }

    /// <summary>Applies an offset in stage pixels, relative to the element's layout position.</summary>
    public Action<double, double>? Move { get; set; }
}
