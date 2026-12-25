using LauncherVI.Plugins;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI;

namespace LauncherVI;

internal sealed partial class LauncherWidgetsSurface
{
    private ModernWidgetLayout _modernLayout = new(0, 0, 0, 0);
    private ScrollViewer? _modernViewport;
    private bool _layoutQueued;

    internal double ScrollOffset => _modernViewport?.VerticalOffset ?? 0;

    private void SetModernViewport(bool enabled)
    {
        if (enabled)
        {
            Children.Remove(_stage);
            _modernViewport = new ScrollViewer
            {
                Content = _stage,
                VerticalAlignment = VerticalAlignment.Top,
                VerticalContentAlignment = VerticalAlignment.Top,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                IsTabStop = false,
            };
            AutomationProperties.SetAutomationId(_modernViewport, "ModernHomeWidgets");
            _modernViewport.ViewChanged += (_, _) => CardBoundsChanged?.Invoke();
            Children.Add(_modernViewport);
        }
        else if (_modernViewport is not null)
        {
            _modernViewport.Content = null;
            Children.Remove(_modernViewport);
            _modernViewport = null;
            Children.Add(_stage);
        }
    }

    private void QueueModernLayout()
    {
        if (_layoutQueued) return;
        _layoutQueued = DispatcherQueue.TryEnqueue(() =>
        {
            _layoutQueued = false;
            if (_modernHome && IsLoaded) ApplyResponsiveLayout();
        });
    }

    private void ApplyModernLayout(double width, double height)
    {
        if (_modernViewport is null) return;
        var cards = new List<(string Key, Border Card)>();
        if (_playabilityCard.Visibility == Visibility.Visible) cards.Add((PlayabilityCardKey, _playabilityCard));
        if (_fpsCard.Visibility == Visibility.Visible) cards.Add((FpsCardKey, _fpsCard));
        foreach (var plugin in _pluginCards.Values.OrderByDescending(c => c.Contribution.PluginId == "com.betterradio.quick"))
            cards.Add((plugin.Key, plugin.Card));

        _modernLayout = new ModernWidgetLayout(width, height, _dockHeight, cards.Count);
        double cardWidth = _modernLayout.CardWidth;
        var heights = new double[cards.Count];
        var saved = new WidgetCardPosition?[cards.Count];
        for (int i = 0; i < cards.Count; i++)
        {
            var (key, card) = cards[i];
            if (card.Width != cardWidth) card.Width = cardWidth;
            heights[i] = MeasureCardHeight(card, cardWidth, ModernWidgetLayout.CardHeight);
            _settings.ModernPositions.TryGetValue(key, out saved[i]);
        }
        var positions = _modernLayout.Arrange(heights, saved);
        // Leave the full-height area available for a plugin's own flyout when no rows overflow.
        bool overflow = _modernLayout.ContentHeight > _modernLayout.ViewportHeight;
        _modernViewport.IsHitTestVisible = cards.Count > 0;
        _modernViewport.Height = overflow ? _modernLayout.ViewportHeight : height;
        _stage.Width = width;
        _stage.Height = overflow ? _modernLayout.ContentHeight : height;
        for (int i = 0; i < cards.Count; i++)
        {
            var card = cards[i].Card;
            var (x, y) = positions[i];
            if (Canvas.GetLeft(card) != x) Canvas.SetLeft(card, x);
            if (Canvas.GetTop(card) != y) Canvas.SetTop(card, y);
        }
        CardBoundsChanged?.Invoke();
    }

    private static string EmptyState(PortWatchSnapshot snapshot) =>
        snapshot.LastError.Length > 0 ? "offline" : snapshot.UpdatedAt.HasValue ? "noData" : "loading";

    private TextBlock ModernEmptyMessage(string state)
    {
        var message = MakeText(PortWatchStrings.Pick(_language, state), 13, "muted");
        message.TextAlignment = TextAlignment.Center;
        message.Margin = new Thickness(0, 40, 0, 0);
        return message;
    }

    private void RenderModernPlayability(PortWatchSnapshot snapshot)
    {
        if (snapshot.TopBuilds.Count == 0)
        {
            _playabilityBody.Children.Add(ModernEmptyMessage(EmptyState(snapshot)));
            return;
        }

        foreach (var entry in snapshot.TopBuilds.Take(3))
        {
            var line = new Grid { ColumnSpacing = 8 };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var name = MakeText(entry.Name, 12, "text");
            line.Children.Add(name);
            var percent = MakeText($"{entry.Score:0.#}%", 11, "accent", FontWeights.SemiBold);
            percent.Foreground = _brush(ThemeBrushKeys.SoftText);
            var badge = new Border { Padding = new Thickness(5, 2, 5, 2), Background = ResolveBrush("soft"), Child = percent };
            LauncherCornerStyle.Apply(badge, Border.CornerRadiusProperty, new CornerRadius(5));
            Grid.SetColumn(badge, 1);
            line.Children.Add(badge);

            var row = new StackPanel { Spacing = 4 };
            row.Children.Add(line);
            row.Children.Add(MakeWideProgressBar(entry.Score, 5));
            ToolTipService.SetToolTip(row, entry.Fps is double fps ? $"{entry.Name} · {fps:0.#} FPS" : entry.Name);
            _playabilityBody.Children.Add(row);
        }
    }

    private void RenderModernFps(RepoFpsEstimate estimate, string gpuLine, string repo, List<string> metadata)
    {
        var content = new Grid { MinHeight = 120 };
        var metrics = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        var value = MakeText(string.Empty, 30, "text", FontWeights.Bold);
        value.TextAlignment = TextAlignment.Center;
        value.Inlines.Add(new Run { Text = $"~{estimate.MedianFps:0.#}" });
        value.Inlines.Add(new Run { Text = "  FPS", FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = ResolveBrush("muted") });
        AutomationProperties.SetAutomationId(value, "HomeEstimatedFps");
        metrics.Children.Add(value);
        if (estimate.MedianLow1 is double low)
        {
            var lowValue = MakeText($"1% Low  {low:0.#}", 11.5, "muted");
            lowValue.TextAlignment = TextAlignment.Center;
            metrics.Children.Add(lowValue);
        }
        if (gpuLine.Length > 0)
        {
            content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var gpu = MakeText(gpuLine, 11.5, "muted");
            gpu.TextAlignment = TextAlignment.Center;
            Grid.SetRow(gpu, 1);
            content.Children.Add(gpu);
            metadata.Insert(0, gpuLine);
        }
        content.Children.Add(metrics);
        metadata.Insert(0, repo);
        ToolTipService.SetToolTip(content, string.Join(" · ", metadata));
        _fpsBody.Children.Add(content);
    }

    // Keep material opacity, custom accents and high contrast under the shell's control.
    private Brush ModernCardBrush(Color material)
    {
        if (_brush(ThemeBrushKeys.Text) is not SolidColorBrush text ||
            _brush(ThemeBrushKeys.Greeting) is not SolidColorBrush accent) return new SolidColorBrush(material);
        var start = LauncherPalette.Mix(material, text.Color, _isDark() ? .07 : .015);
        var end = LauncherPalette.Mix(material, accent.Color, _isDark() ? .09 : .04);
        return Gradient(LauncherPalette.WithAlpha(start, material.A), LauncherPalette.WithAlpha(end, material.A), diagonal: true);
    }

    private Brush ModernProgressBrush()
    {
        var accent = ResolveBrush("accent");
        if (_isHighContrast() || accent is not SolidColorBrush color ||
            ResolveBrush("text") is not SolidColorBrush text || ResolveBrush("soft") is not SolidColorBrush soft)
            return accent;
        return Gradient(LauncherPalette.Mix(color.Color, soft.Color, .23), LauncherPalette.Mix(color.Color, text.Color, .22));
    }

    private static Brush Gradient(Color start, Color end, bool diagonal = false) => new LinearGradientBrush
    {
        StartPoint = new Point(0, 0), EndPoint = new Point(1, diagonal ? 1 : 0),
        GradientStops =
        {
            new GradientStop { Offset = 0, Color = start },
            new GradientStop { Offset = 1, Color = end },
        },
    };
}
