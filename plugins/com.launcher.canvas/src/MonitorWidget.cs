using System.Globalization;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Path = Microsoft.UI.Xaml.Shapes.Path;
using Windows.Foundation;
using Windows.UI;

namespace LauncherV.Canvas;

/// <summary>
/// The hardware monitor card: three rings for CPU, GPU and memory.
///
/// Each ring fills clockwise from the top and is coloured by load — green when idle,
/// yellow around half, red when saturated — so the state reads at a glance without
/// comparing numbers. The percentage sits in the middle of its ring.
/// </summary>
internal static class MonitorWidget
{
    private const double RingSize = 62;
    private const double RingThickness = 7;

    internal static UIElement Build(SystemLoad load, Func<string, string> text, Brush surface, Brush line,
        Brush textBrush, Brush mutedBrush)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 14,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        row.Children.Add(BuildGauge("CPU", load.Cpu, text("canvasWidgetCpu"), surface, line, textBrush, mutedBrush));
        row.Children.Add(BuildGauge("GPU", load.Gpu, text("canvasWidgetGpu"), surface, line, textBrush, mutedBrush));
        row.Children.Add(BuildGauge("MEM", load.Memory, text("canvasWidgetMemory"), surface, line, textBrush, mutedBrush));

        return new Border
        {
            Padding = new Thickness(8, 6, 8, 6),
            Background = surface,
            BorderBrush = line,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7),
            Child = row,
        };
    }

    private static FrameworkElement BuildGauge(string tag, double percent, string label, Brush surface,
        Brush line, Brush textBrush, Brush mutedBrush)
    {
        bool known = percent >= 0;
        double value = known ? Math.Clamp(percent, 0, 100) : 0;

        var stack = new StackPanel { Spacing = 3, Width = RingSize + 6 };
        var host = new Grid { Width = RingSize, Height = RingSize, HorizontalAlignment = HorizontalAlignment.Center };

        host.Children.Add(BuildRing(value, known, line));
        host.Children.Add(new TextBlock
        {
            Text = known ? $"{value:0}%" : "—",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = textBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        });
        stack.Children.Add(host);

        stack.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 10,
            Foreground = mutedBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
        });
        _ = tag;
        _ = surface;
        return stack;
    }

    /// <summary>Track ring plus a coloured arc for the value.</summary>
    private static Grid BuildRing(double percent, bool known, Brush line)
    {
        var grid = new Grid { Width = RingSize, Height = RingSize };

        // Track: a full, very light circle keeps the shape readable at 0%.
        grid.Children.Add(new Ellipse
        {
            Width = RingSize,
            Height = RingSize,
            Stroke = line,
            StrokeThickness = RingThickness,
            Opacity = known ? 0.55 : 0.25,
        });

        if (known && percent > 0)
        {
            grid.Children.Add(new Path
            {
                Stroke = new SolidColorBrush(LoadColor(percent)),
                StrokeThickness = RingThickness,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                Data = ArcGeometry(percent),
            });
        }

        return grid;
    }

    /// <summary>
    /// Arc from 12 o'clock, clockwise, covering <paramref name="percent"/> of the circle.
    /// A full ring is drawn as an ellipse: an arc of exactly 360° collapses to nothing.
    /// </summary>
    private static Geometry ArcGeometry(double percent)
    {
        double radius = (RingSize - RingThickness) / 2;
        var center = new Point(RingSize / 2, RingSize / 2);

        if (percent >= 99.5)
            return new EllipseGeometry
            {
                Center = center,
                RadiusX = radius,
                RadiusY = radius,
            };

        double sweep = percent / 100 * 360;
        double startAngle = -90;
        double endAngle = startAngle + sweep;

        Point start = PointOnCircle(center, radius, startAngle);
        Point end = PointOnCircle(center, radius, endAngle);

        var figure = new PathFigure
        {
            StartPoint = start,
            IsClosed = false,
            IsFilled = false,
        };
        figure.Segments.Add(new ArcSegment
        {
            Point = end,
            Size = new Size(radius, radius),
            SweepDirection = SweepDirection.Clockwise,
            IsLargeArc = sweep > 180,
        });

        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }

    private static Point PointOnCircle(Point center, double radius, double angleDegrees)
    {
        double radians = angleDegrees * Math.PI / 180;
        return new Point(center.X + (radius * Math.Cos(radians)),
            center.Y + (radius * Math.Sin(radians)));
    }

    /// <summary>Green under ~50%, sliding through yellow to red at 100%.</summary>
    internal static Color LoadColor(double percent)
    {
        var green = Color.FromArgb(255, 46, 204, 113);
        var yellow = Color.FromArgb(255, 241, 196, 15);
        var red = Color.FromArgb(255, 231, 76, 60);

        double t = Math.Clamp(percent, 0, 100);
        return t <= 50
            ? Lerp(green, yellow, t / 50)
            : Lerp(yellow, red, (t - 50) / 50);
    }

    private static Color Lerp(Color from, Color to, double amount)
    {
        double t = Math.Clamp(amount, 0, 1);
        return Color.FromArgb(255,
            (byte)Math.Round(from.R + ((to.R - from.R) * t)),
            (byte)Math.Round(from.G + ((to.G - from.G) * t)),
            (byte)Math.Round(from.B + ((to.B - from.B) * t)));
    }

    /// <summary>Exposed for the accessible name so screen readers get the numbers.</summary>
    internal static string Describe(SystemLoad load, Func<string, string> text) =>
        string.Format(CultureInfo.CurrentCulture, "CPU {0} · GPU {1} · 内存 {2}",
            load.Cpu >= 0 ? $"{load.Cpu:0}%" : "—",
            load.Gpu >= 0 ? $"{load.Gpu:0}%" : "—",
            load.Memory >= 0 ? $"{load.Memory:0}%" : "—");
}