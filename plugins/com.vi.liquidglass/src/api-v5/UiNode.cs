namespace LauncherVI.Plugins;

/// <summary>
/// A tiny declarative UI tree.
///
/// Plugins never touch WinUI types: WinUI 3 cannot be loaded twice into one process, and
/// a plugin compiled against a different Windows App SDK build would break the launcher
/// at runtime. Describing the widget as data instead means a plugin is portable across
/// launcher builds, and a JSON-only plugin needs no compiler at all.
/// </summary>
public sealed class UiNode
{
    /// <summary>One of the names in <see cref="UiNodeKindName"/>.</summary>
    public string Kind { get; set; } = UiNodeKindName.Stack;

    /// <summary>Primary text or the binding token, depending on <see cref="Kind"/>.</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>Optional secondary text (captions, hints, button labels).</summary>
    public string Detail { get; set; } = string.Empty;

    /// <summary>Segoe Fluent icon glyph for <see cref="UiNodeKindName.Icon"/>.</summary>
    public string Glyph { get; set; } = string.Empty;

    /// <summary>Font size in logical pixels; 0 keeps the renderer default.</summary>
    public double FontSize { get; set; }

    /// <summary><c>bold</c>, <c>semibold</c>, <c>normal</c>.</summary>
    public string Weight { get; set; } = string.Empty;

    /// <summary><c>text</c>, <c>muted</c>, <c>accent</c>, <c>danger</c>.</summary>
    public string Tone { get; set; } = string.Empty;

    /// <summary><c>horizontal</c> or <c>vertical</c> for stacks; ignored elsewhere.</summary>
    public string Orientation { get; set; } = string.Empty;

    /// <summary>Gap between children for stacks.</summary>
    public double Spacing { get; set; }

    /// <summary>0–100 for <see cref="UiNodeKindName.Progress"/>.</summary>
    public double Value { get; set; }

    /// <summary>Command id raised when the node is a button.</summary>
    public string Command { get; set; } = string.Empty;

    /// <summary>Bindings available to <c>{token}</c> placeholders in this node.</summary>
    public Dictionary<string, string> Bindings { get; set; } = [];

    public List<UiNode> Children { get; set; } = [];
}

/// <summary>The node kinds the host renderer understands.</summary>
public static class UiNodeKindName
{
    public const string Stack = "stack";
    public const string Text = "text";
    public const string Icon = "icon";
    public const string Progress = "progress";
    public const string Button = "button";
    public const string Divider = "divider";
    public const string Spacer = "spacer";

    public static readonly string[] All =
        [Stack, Text, Icon, Progress, Button, Divider, Spacer];
}