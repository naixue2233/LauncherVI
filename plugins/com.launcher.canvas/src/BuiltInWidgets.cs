using System.Globalization;
using LauncherVI.Plugins;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace LauncherV.Canvas;

/// <summary>
/// The widgets the launcher ships with. They register through the same
/// <see cref="CanvasWidgetRegistry"/> a plugin uses, which is what makes "built-in" and
/// "from a plugin" the same thing to the canvas.
/// </summary>
internal sealed class BuiltInWidgets
{
    private readonly LauncherCanvasView _canvas;
    private readonly Func<string, string> _text;
    private readonly Func<ILauncherInfo> _info;

    internal BuiltInWidgets(LauncherCanvasView canvas, Func<string, string> text,
        Func<ILauncherInfo> info)
    {
        _canvas = canvas;
        _text = text;
        _info = info;
    }

    internal void Register(CanvasWidgetRegistry registry)
    {
        registry.Register(new CanvasWidgetType
        {
            PluginId = CanvasLayout.BuiltInPluginId,
            WidgetId = "progress",
            Title = Get("canvasWidgetProgress", "项目进度"),
            Glyph = "\uE9D2",
            PreferredWidth = 300,
            PreferredHeight = 96,
            Build = _ => BuildValueCard("dashboardCardProgress", "\uE9D2",
                _info().ProjectProgress, _info().ProgressMilestone, progress: true),
        });

        registry.Register(new CanvasWidgetType
        {
            PluginId = CanvasLayout.BuiltInPluginId,
            WidgetId = "timeline",
            Title = Get("canvasWidgetTimeline", "最新事件"),
            Glyph = "\uE81C",
            PreferredWidth = 300,
            PreferredHeight = 96,
            Build = _ => BuildValueCard("dashboardCardTimeline", "\uE81C", null,
                _info().LatestEventTitle),
        });

        registry.Register(new CanvasWidgetType
        {
            PluginId = CanvasLayout.BuiltInPluginId,
            WidgetId = "archive",
            Title = Get("canvasWidgetArchive", "工程档案"),
            Glyph = "\uE8F1",
            PreferredWidth = 300,
            PreferredHeight = 96,
            Build = _ => BuildArchiveCard(),
        });

        registry.Register(new CanvasWidgetType
        {
            PluginId = CanvasLayout.BuiltInPluginId,
            WidgetId = "monitor",
            Title = Get("canvasWidgetMonitor", "硬件监控"),
            Glyph = "\uE9D9",
            PreferredWidth = 268,
            PreferredHeight = 118,
            Build = _ => MonitorWidget.Build(ToSystemLoad(_info().ReadMachineLoad()), _text,
                Palette("SurfaceBrush"), Palette("LineBrush"),
                Palette("TextBrush"), Palette("MutedBrush")),
        });

        registry.Register(new CanvasWidgetType
        {
            PluginId = CanvasLayout.BuiltInPluginId,
            WidgetId = "clock",
            Title = Get("canvasWidgetClock", "时钟"),
            Glyph = "\uE823",
            PreferredWidth = 220,
            PreferredHeight = 96,
            Build = _ => BuildClockCard(),
        });

        registry.Register(new CanvasWidgetType
        {
            PluginId = CanvasLayout.BuiltInPluginId,
            WidgetId = "note",
            Title = Get("canvasWidgetNote", "便签"),
            Glyph = "\uE70B",
            PreferredWidth = 240,
            PreferredHeight = 120,
            Build = BuildNoteCard,
        });
    }

    /// <summary>Contract load → the widget's own sample type.</summary>
    private static SystemLoad ToSystemLoad(LauncherVI.Plugins.MachineLoad load) =>
        new(load.Cpu, load.Gpu, load.Memory);

    private string Get(string key, string fallback)
    {
        string value = _text(key);
        return value.Length > 0 && value != key ? value : fallback;
    }

    private Brush Palette(string key) => (Brush)_canvas.RootPalette(key);

    private Border Shell(UIElement content) => new()
    {
        Padding = new Thickness(11, 8, 11, 8),
        Background = Palette("SurfaceBrush"),
        BorderBrush = Palette("LineBrush"),
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(7),
        Child = content,
    };

    private UIElement BuildValueCard(string titleKey, string glyph, object? primary, string? detail,
        bool progress = false)
    {
        var grid = new Grid { ColumnSpacing = 9, RowSpacing = 2 };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        grid.Children.Add(new FontIcon
        {
            Glyph = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 14,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 0, 0),
            Foreground = Palette("GreetingAccentBrush"),
        });

        var title = new TextBlock
        {
            Text = _text(titleKey),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = Palette("MutedBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);

        var value = new TextBlock
        {
            Text = primary switch
            {
                null => progress
                    ? _text("dashboardProgressUnavailable")
                    : _text("dashboardTimelineUnavailable"),
                decimal number => string.Format(CultureInfo.CurrentCulture, "{0:0.#}%", number),
                double number => string.Format(CultureInfo.CurrentCulture, "{0:0.#}%", number),
                _ => primary.ToString() ?? string.Empty,
            },
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Foreground = Palette("TextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetRow(value, 1);
        Grid.SetColumn(value, 1);
        grid.Children.Add(value);

        if (progress && primary is not null)
        {
            double percent = primary switch
            {
                decimal d => (double)d,
                double d => d,
                _ => 0,
            };
            var bar = new ProgressBar { Height = 3, Minimum = 0, Maximum = 100, Value = percent };
            Grid.SetRow(bar, 2);
            Grid.SetColumn(bar, 1);
            grid.Children.Add(bar);
        }
        else if (detail is { Length: > 0 })
        {
            var caption = new TextBlock
            {
                Text = detail,
                FontSize = 10,
                Foreground = Palette("MutedBrush"),
                TextWrapping = TextWrapping.Wrap,
                MaxLines = 2,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetRow(caption, 2);
            Grid.SetColumn(caption, 1);
            grid.Children.Add(caption);
        }

        return Shell(grid);
    }

    private UIElement BuildArchiveCard()
    {
        var info = _info();
        var stack = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new TextBlock
        {
            Text = _text("dashboardCardArchive"),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = Palette("MutedBrush"),
        });
        stack.Children.Add(new TextBlock
        {
            Text = info.ProjectCount is int total
                ? string.Format(CultureInfo.CurrentCulture, _text("dashboardRankedCount"), total)
                : _text("dashboardArchiveUnavailable"),
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            Foreground = Palette("TextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        });
        if (info.ActiveThisWeek is int active)
        {
            stack.Children.Add(new TextBlock
            {
                Text = string.Format(CultureInfo.CurrentCulture, _text("dashboardActiveWeek"), active),
                FontSize = 10,
                Foreground = Palette("MutedBrush"),
            });
        }
        return Shell(stack);
    }

    private UIElement BuildClockCard()
    {
        var now = DateTime.Now;
        var stack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        stack.Children.Add(new TextBlock
        {
            Text = now.ToString("HH:mm", CultureInfo.CurrentCulture),
            FontSize = 30,
            FontWeight = FontWeights.Bold,
            Foreground = Palette("TextBrush"),
        });
        stack.Children.Add(new TextBlock
        {
            Text = now.ToString("yyyy-MM-dd dddd", CultureInfo.CurrentCulture),
            FontSize = 11,
            Foreground = Palette("MutedBrush"),
        });
        return Shell(stack);
    }

    private UIElement BuildNoteCard(CanvasWidget state)
    {
        var box = new TextBox
        {
            Text = state.Text,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            FontSize = 12,
            PlaceholderText = _text("canvasNoteDefault"),
        };
        box.TextChanged += (_, _) =>
        {
            if (state.Text == box.Text)
                return;
            state.Text = box.Text;
            CanvasLayout.Save([.. PlacedWidgets(state)]);
        };
        return Shell(box);
    }

    private IEnumerable<CanvasWidget> PlacedWidgets(CanvasWidget changed)
    {
        yield return changed;
    }
}