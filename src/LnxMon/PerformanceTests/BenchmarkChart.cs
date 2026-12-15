using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace LnxMon.PerformanceTests;

internal readonly record struct BenchmarkPoint(double X, double Value);

internal sealed record BenchmarkSeries(string Name, string BrushKey, IDashStyle? Dash)
{
    public List<BenchmarkPoint> Points { get; } = [];
}

public sealed class BenchmarkChart : Control
{
    private BenchmarkSeries[] _series = [];
    private string _horizontalUnit = "";
    private string _verticalUnit = "";

    internal void Update(BenchmarkSeries[] series, string horizontalUnit, string verticalUnit)
    {
        _series = series;
        _horizontalUnit = horizontalUnit;
        _verticalUnit = verticalUnit;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (Bounds.Width < 120 || Bounds.Height < 90 || !_series.Any(series => series.Points.Count > 0)) return;
        var foreground = Brush("MonitorText", Brushes.Gray);
        var grid = new Pen(foreground, 0.4);
        var plot = new Rect(47, 23, Bounds.Width - 60, Bounds.Height - 52);
        var maxX = Math.Max(0.001, _series.Max(series => series.Points.LastOrDefault().X));
        var maxY = Math.Max(0.01, _series.SelectMany(series => series.Points).Max(point => point.Value) * 1.05);
        for (var tick = 0; tick <= 4; tick++)
        {
            var fraction = tick / 4d;
            var y = plot.Bottom - fraction * plot.Height;
            var x = plot.Left + fraction * plot.Width;
            context.DrawLine(grid, new Point(plot.Left, y), new Point(plot.Right, y));
            Label(context, (maxY * fraction).ToString("0.##"), new Point(1, y - 8), foreground);
            if (tick is 0 or 2 or 4)
                Label(context, (maxX * fraction).ToString(maxX < 1 ? "0.###" : "0.#"), new Point(x - 8, plot.Bottom + 4), foreground);
        }
        Label(context, _verticalUnit, new Point(1, 0), foreground);
        Label(context, _horizontalUnit, new Point(plot.Left, Bounds.Height - 14), foreground);

        foreach (var series in _series)
        {
            var brush = Brush(series.BrushKey, foreground);
            var pen = new Pen(brush, 1.8, series.Dash);
            Point? previous = null;
            foreach (var sample in series.Points)
            {
                var point = new Point(plot.Left + sample.X / maxX * plot.Width,
                    plot.Bottom - sample.Value / maxY * plot.Height);
                if (previous is { } start) context.DrawLine(pen, start, point);
                context.DrawEllipse(brush, null, point, 1.8, 1.8);
                previous = point;
            }
        }
    }

    private IBrush Brush(string key, IBrush fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush ? brush : fallback;

    private static void Label(DrawingContext context, string text, Point point, IBrush brush) =>
        context.DrawText(new FormattedText(text, System.Globalization.CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, Typeface.Default, 11, brush), point);
}
