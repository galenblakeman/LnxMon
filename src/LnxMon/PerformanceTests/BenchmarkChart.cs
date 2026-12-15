using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace LnxMon.PerformanceTests;

internal readonly record struct BenchmarkPoint(double X, double Value);
internal readonly record struct BenchmarkGuide(string Label, string BrushKey, double Value);

internal sealed record BenchmarkSeries(string Name, string BrushKey, IDashStyle? Dash)
{
    public List<BenchmarkPoint> Points { get; } = [];
    public bool RightAxis { get; init; }
}

public sealed class BenchmarkChart : Control
{
    private BenchmarkSeries[] _series = [];
    private BenchmarkSeries[]? _highlighted;
    private string _horizontalUnit = "";
    private string _verticalUnit = "";
    private string? _rightUnit;
    private BenchmarkGuide[] _rightGuides = [];

    internal void Update(BenchmarkSeries[] series, string horizontalUnit, string verticalUnit,
        BenchmarkSeries[]? highlighted = null, string? rightUnit = null, BenchmarkGuide[]? rightGuides = null)
    {
        _series = series;
        _highlighted = highlighted;
        _horizontalUnit = horizontalUnit;
        _verticalUnit = verticalUnit;
        _rightUnit = rightUnit;
        _rightGuides = rightGuides ?? [];
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (Bounds.Width < 120 || Bounds.Height < 90 || !_series.Any(series => series.Points.Count > 0)) return;
        var foreground = Brush("MonitorText", Brushes.Gray);
        var grid = new Pen(foreground, 0.4);
        var plot = new Rect(47, 23, Bounds.Width - (_rightUnit is null ? 60 : 99), Bounds.Height - 52);
        var maxX = Math.Max(0.001, _series.Max(series => series.Points.LastOrDefault().X));
        var maxY = _verticalUnit == "% utilization" ? 100 : AxisMaximum(right: false);
        var maxRight = AxisMaximum(right: true);
        var minRight = 0d;
        if (_rightUnit == "°C" && _rightGuides.Length + _series.Count(line => line.RightAxis && line.Points.Count > 0) > 0)
        {
            var temperatures = _series.Where(line => line.RightAxis).SelectMany(line => line.Points)
                .Select(point => point.Value).Concat(_rightGuides.Select(guide => guide.Value)).ToArray();
            minRight = Math.Floor((temperatures.Min() - 2) / 5) * 5;
            maxRight = Math.Max(minRight + 10, Math.Ceiling((temperatures.Max() + 2) / 5) * 5);
        }
        for (var tick = 0; tick <= 4; tick++)
        {
            var fraction = tick / 4d;
            var y = plot.Bottom - fraction * plot.Height;
            var x = plot.Left + fraction * plot.Width;
            context.DrawLine(grid, new Point(plot.Left, y), new Point(plot.Right, y));
            Label(context, (maxY * fraction).ToString("0.##"), new Point(1, y - 8), foreground);
            if (_rightUnit is not null)
                Label(context, (minRight + (maxRight - minRight) * fraction).ToString("0.##"), new Point(plot.Right + 5, y - 8), foreground);
            if (tick is 0 or 2 or 4)
                Label(context, (maxX * fraction).ToString(maxX < 1 ? "0.###" : "0.#"), new Point(x - 8, plot.Bottom + 4), foreground);
        }
        Label(context, _verticalUnit, new Point(1, 0), foreground);
        if (_rightUnit is not null)
            Label(context, _rightUnit, new Point(plot.Right + 5, 0), foreground);
        Label(context, _horizontalUnit, new Point(plot.Left, Bounds.Height - 14), foreground);

        for (var index = 0; index < _rightGuides.Length; index++)
        {
            var guide = _rightGuides[index];
            var y = plot.Bottom - (guide.Value - minRight) / (maxRight - minRight) * plot.Height;
            var brush = Brush(guide.BrushKey, foreground);
            context.DrawLine(new Pen(brush, 1, DashStyle.Dash), new Point(plot.Left, y), new Point(plot.Right, y));
            var label = $"{guide.Label} {guide.Value:0.#} °C";
            var labelWidth = FormatLabel(label, brush).Width;
            var x = index == 0 || plot.Width < labelWidth * 2 ? plot.Left + 3 : plot.Right - labelWidth - 3;
            var labelY = y - 13 - (index > 0 && x == plot.Left + 3 ? 12 : 0);
            Label(context, label, new Point(x, Math.Max(0, labelY)), brush);
        }

        foreach (var series in _series.OrderBy(IsHighlighted))
        {
            var dimmed = _highlighted is not null && !IsHighlighted(series);
            using var opacity = context.PushOpacity(dimmed ? 0.24 : 1);
            var brush = Brush(series.BrushKey, foreground);
            var pen = new Pen(brush, 1.8, series.Dash, PenLineCap.Round);
            Point? previous = null;
            foreach (var sample in series.Points)
            {
                var fraction = series.RightAxis ? (sample.Value - minRight) / (maxRight - minRight) : sample.Value / maxY;
                var point = new Point(plot.Left + sample.X / maxX * plot.Width, plot.Bottom - fraction * plot.Height);
                if (previous is { } start) context.DrawLine(pen, start, point);
                context.DrawEllipse(brush, null, point, 1.8, 1.8);
                previous = point;
            }
        }
    }

    private double AxisMaximum(bool right) =>
        Math.Max(0.01, _series.Where(series => series.RightAxis == right)
            .SelectMany(series => series.Points).Select(point => point.Value).DefaultIfEmpty(0).Max() * 1.05);

    private bool IsHighlighted(BenchmarkSeries series) =>
        _highlighted?.Any(line => ReferenceEquals(line, series)) == true;

    private IBrush Brush(string key, IBrush fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush ? brush : fallback;

    private static void Label(DrawingContext context, string text, Point point, IBrush brush) =>
        context.DrawText(FormatLabel(text, brush), point);

    private static FormattedText FormatLabel(string text, IBrush brush) =>
        new(text, System.Globalization.CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Typeface.Default, 11, brush);
}
