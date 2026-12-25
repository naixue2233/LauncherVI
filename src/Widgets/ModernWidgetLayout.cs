namespace LauncherVI;

/// <summary>Geometry in stage DIPs. Only the space above the dock belongs to the widgets.</summary>
internal sealed class ModernWidgetLayout
{
    internal const double CardHeight = 170;
    private const double MinWidth = 220;
    private const double Gap = 14;
    private readonly double _padding;
    private readonly double _horizontalRange;
    internal double ViewportHeight { get; }
    internal double ContentHeight { get; private set; }
    internal int Columns { get; }
    internal double CardWidth { get; }

    internal ModernWidgetLayout(double width, double height, double dockHeight, int count)
    {
        _padding = width < 640 ? 14 : 22;
        ViewportHeight = Math.Max(0, height - dockHeight - Gap);
        double usable = Math.Max(1, width - 2 * _padding);
        Columns = Math.Clamp((int)((usable + Gap) / (MinWidth + Gap)), 1, Math.Clamp(count, 1, 3));
        CardWidth = Math.Min(Columns == 3 ? double.PositiveInfinity : 420,
            Math.Floor((usable - Gap * (Columns - 1)) / Columns));
        _horizontalRange = usable - CardWidth;
    }

    // Measure plugin cards at their final width first. A taller plugin moves the next row
    // down, and the viewport scrolls instead of stacking several rows at the same Y.
    internal (double X, double Y)[] Arrange(IReadOnlyList<double> heights, IReadOnlyList<WidgetCardPosition?> positions)
    {
        var points = new (double X, double Y)[heights.Count];
        double y = _padding, rowHeight = 0;
        for (int i = 0; i < heights.Count; i++)
        {
            int column = i % Columns;
            if (column == 0 && i > 0)
            {
                y += rowHeight + Gap;
                rowHeight = 0;
            }
            points[i] = (_padding + (CardWidth + Gap) * column, y);
            rowHeight = Math.Max(rowHeight, heights[i]);
        }
        ContentHeight = Math.Max(ViewportHeight, y + rowHeight + 4);
        // A position that was clear on a wide window may sit on top of a different row
        // after narrowing. Keep its saved ratio, falling back only while it would overlap.
        for (int i = 0; i < points.Length; i++)
        {
            if (positions[i] is not { Custom: true } saved) continue;
            var candidate = Restore(saved, heights[i]);
            bool overlaps = false;
            for (int other = 0; other < points.Length; other++)
            {
                if (other == i || Math.Abs(points[other].X - candidate.X) >= CardWidth) continue;
                if (candidate.Y + heights[i] <= points[other].Y || points[other].Y + heights[other] <= candidate.Y) continue;
                overlaps = true;
                break;
            }
            if (!overlaps) points[i] = candidate;
        }
        return points;
    }

    private double VerticalRange(double cardHeight) => Math.Max(0, ContentHeight - _padding - cardHeight - 4);

    internal (double X, double Y) Clamp(double x, double y, double cardHeight) =>
        (Math.Clamp(x, _padding, _padding + _horizontalRange),
         Math.Clamp(y, _padding, _padding + VerticalRange(cardHeight)));

    internal (double X, double Y) Restore(WidgetCardPosition position, double cardHeight) =>
        (_padding + position.XRatio * _horizontalRange, _padding + position.YRatio * VerticalRange(cardHeight));

    internal WidgetCardPosition Save(double x, double y, double cardHeight) => new()
    {
        Custom = true,
        XRatio = Math.Clamp((x - _padding) / Math.Max(1, _horizontalRange), 0, 1),
        YRatio = Math.Clamp((y - _padding) / Math.Max(1, VerticalRange(cardHeight)), 0, 1),
    };
}
