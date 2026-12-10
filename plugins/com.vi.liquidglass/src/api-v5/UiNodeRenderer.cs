using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherVI.Plugins;

/// <summary>
/// Renders a declarative <see cref="UiNode"/> tree into WinUI elements.
///
/// This lives in the contract (not in the launcher) so that a surface plugin — which is
/// the thing actually drawing widgets — can render the contributions other plugins make
/// without duplicating the node semantics.
/// </summary>
public sealed class UiNodeRenderer
{
    private readonly Func<string, Brush> _brush;
    private readonly Action<string>? _command;

    /// <param name="brush">Maps a tone name (<c>text</c>, <c>muted</c>, <c>accent</c>, <c>danger</c>, <c>line</c>, <c>soft</c>) to a brush.</param>
    /// <param name="command">Invoked for button nodes carrying a command id.</param>
    public UiNodeRenderer(Func<string, Brush> brush, Action<string>? command = null)
    {
        _brush = brush;
        _command = command;
    }

    public UIElement? Render(UiNode? node)
    {
        if (node is null)
            return null;

        string kind = (node.Kind ?? string.Empty).Trim().ToLowerInvariant();
        return kind switch
        {
            UiNodeKindName.Stack => RenderStack(node),
            UiNodeKindName.Text => RenderText(node),
            UiNodeKindName.Icon => RenderIcon(node),
            UiNodeKindName.Progress => RenderProgress(node),
            UiNodeKindName.Button => RenderButton(node),
            UiNodeKindName.Divider => new Border
            {
                Height = 1,
                Background = _brush("line"),
                VerticalAlignment = VerticalAlignment.Center,
            },
            UiNodeKindName.Spacer => new Border { Height = node.Value > 0 ? node.Value : 8 },
            _ => new TextBlock { Text = $"[{kind}]", FontSize = 10, Foreground = _brush("muted") },
        };
    }

    private UIElement RenderStack(UiNode node)
    {
        bool horizontal = string.Equals(node.Orientation, "horizontal", StringComparison.OrdinalIgnoreCase);
        var panel = new StackPanel
        {
            Orientation = horizontal ? Orientation.Horizontal : Orientation.Vertical,
            Spacing = node.Spacing,
            VerticalAlignment = VerticalAlignment.Center,
        };

        foreach (var child in node.Children)
        {
            if (Render(child) is { } element)
                panel.Children.Add(element);
        }
        return panel;
    }

    private UIElement RenderText(UiNode node)
    {
        var block = new TextBlock
        {
            Text = node.Text ?? string.Empty,
            FontSize = node.FontSize > 0 ? node.FontSize : 12,
            Foreground = _brush(ToneToKey(node.Tone)),
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 3,
            VerticalAlignment = VerticalAlignment.Center,
        };
        block.FontWeight = (node.Weight ?? string.Empty).ToLowerInvariant() switch
        {
            "bold" => FontWeights.Bold,
            "semibold" => FontWeights.SemiBold,
            _ => FontWeights.Normal,
        };
        return block;
    }

    private UIElement RenderIcon(UiNode node) => new FontIcon
    {
        Glyph = node.Glyph.Length > 0 ? node.Glyph : "\uE8A5",
        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
        FontSize = node.FontSize > 0 ? node.FontSize : 14,
        Foreground = _brush(ToneToKey(node.Tone)),
        VerticalAlignment = VerticalAlignment.Center,
    };

    private UIElement RenderProgress(UiNode node) => new ProgressBar
    {
        Minimum = 0,
        Maximum = 100,
        Value = Math.Clamp(node.Value, 0, 100),
        Height = 3,
        Foreground = _brush("accent"),
    };

    private UIElement RenderButton(UiNode node)
    {
        var button = new Button
        {
            Content = node.Text ?? string.Empty,
            FontSize = node.FontSize > 0 ? node.FontSize : 11,
            MinHeight = 0,
            Padding = new Thickness(9, 3, 9, 3),
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(0),
            Background = _brush("soft"),
            Foreground = _brush("accent"),
        };
        string command = node.Command ?? string.Empty;
        if (command.Length > 0 && _command is not null)
            button.Click += (_, _) => _command(command);
        else
            button.IsEnabled = false;
        return button;
    }

    private static string ToneToKey(string? tone) => (tone ?? string.Empty).ToLowerInvariant() switch
    {
        "muted" => "muted",
        "accent" => "accent",
        "danger" => "danger",
        _ => "text",
    };
}