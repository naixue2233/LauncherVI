using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace LauncherV.Canvas;

/// <summary>
/// A widget type the canvas can place: who owns it, how it is labelled, and how to
/// build its body. Everything — the canvas' own six widgets and anything another plugin
/// contributes — arrives as one of these, so the canvas treats them all the same.
/// </summary>
internal sealed class CanvasWidgetType
{
    internal string PluginId { get; init; } = string.Empty;
    internal string WidgetId { get; init; } = string.Empty;
    internal string Title { get; init; } = string.Empty;
    internal string Glyph { get; init; } = "\uE8A5";
    internal double PreferredWidth { get; init; } = 260;
    internal double PreferredHeight { get; init; } = 96;

    /// <summary>Builds the widget body for one placement.</summary>
    internal Func<CanvasWidget, UIElement?> Build { get; init; } = _ => null;

    internal string Key => $"{PluginId}/{WidgetId}";
}

/// <summary>Holds every widget type the canvas may place.</summary>
internal sealed class CanvasWidgetRegistry
{
    private readonly List<CanvasWidgetType> _types = [];

    internal IReadOnlyList<CanvasWidgetType> Types => _types;

    internal void Clear() => _types.Clear();

    internal void Register(CanvasWidgetType type)
    {
        if (type.WidgetId.Length == 0)
            return;
        _types.RemoveAll(existing => string.Equals(existing.Key, type.Key, StringComparison.OrdinalIgnoreCase));
        _types.Add(type);
    }

    internal CanvasWidgetType? Find(string pluginId, string widgetId) =>
        _types.FirstOrDefault(type =>
            string.Equals(type.PluginId, pluginId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(type.WidgetId, widgetId, StringComparison.OrdinalIgnoreCase));

    internal string TitleFor(string pluginId, string widgetId) =>
        Find(pluginId, widgetId)?.Title ?? widgetId;
}
