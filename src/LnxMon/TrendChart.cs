using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace LnxMon;

internal readonly record struct TrendPoint(double Offset, double? Value, string? Device,
    double? Minimum = null, double? Maximum = null, bool Complete = true);

internal sealed record TrendSeries(string Name, string BrushKey, IReadOnlyList<TrendPoint> Points, IDashStyle? Dash = null);

public sealed class TrendChart : Control
{
    private IReadOnlyList<TrendSeries> _series = [];
    private DateTimeOffset _start;
    private DateTimeOffset _end;
    private ChartUnit _unit;
    private TemperatureUnit _temperatureUnit;

    internal void Update(IReadOnlyList<TrendSeries> series, DateTimeOffset start, DateTimeOffset end, ChartUnit unit, TemperatureUnit temperatureUnit)
    {
        _series = series;
        _start = start;
        _end = end;
        _unit = unit;
        _temperatureUnit = temperatureUnit;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width < 120 || Bounds.Height < 48 || _end <= _start) return;

        var duration = _end - _start;
        var grid = new Pen(ThemeBrush("MonitorDivider"), 0.8);
        var textBrush = ThemeBrush("MonitorText");
        var typeface = ChartAxes.Typeface(this);
        FormattedText Label(string text) => ChartAxes.Text(text, textBrush, typeface, 11);

        var readings = _series.SelectMany(series => series.Points).Where(point => Valid(point.Value)).ToArray();
        var peak = readings.Select(point => point.Maximum ?? point.Value).Max() ?? 0;
        var (minimum, maximum) = _unit == ChartUnit.Temperature
            ? TemperatureDisplay.Bounds(readings.Select(point => point.Minimum ?? point.Value).Min() ?? 0, peak, _temperatureUnit)
            : (0d, _unit == ChartUnit.Percent ? 100 : ChartAxes.NiceMaximum(_unit, peak));
        var divisions = Bounds.Height < 100 ? 2 : 4;
        var ticks = Enumerable.Range(0, divisions + 1)
            .Select(tick => Label(ChartAxes.Format(_unit, minimum + (maximum - minimum) * tick / divisions, _temperatureUnit))).ToArray();
        var left = Math.Ceiling(ticks.Max(label => label.Width) + 12);
        var plot = new Rect(left, 10, Math.Max(0, Bounds.Width - left - 12), Bounds.Height - 30);
        if (plot.Width < 70 || plot.Height < 18) return;

        double Y(double value) => plot.Bottom - Math.Clamp((value - minimum) / (maximum - minimum), 0, 1) * plot.Height;
        for (var tick = 0; tick <= divisions; tick++)
        {
            var y = plot.Bottom - plot.Height * tick / divisions;
            context.DrawLine(grid, new Point(plot.Left, y), new Point(plot.Right, y));
            var scale = ticks[tick];
            context.DrawText(scale, new Point(plot.Left - scale.Width - 6, y - scale.Height / 2));
        }

        var step = ChartAxes.TimeTickStep(plot.Width);
        for (var tick = 0; tick <= 4; tick++)
        {
            var fraction = tick / 4d;
            var x = plot.Left + plot.Width * fraction;
            context.DrawLine(grid, new Point(x, plot.Top), new Point(x, plot.Bottom));
            if (tick % step != 0) continue;
            var time = (_start + duration * fraction).ToLocalTime();
            var stamp = Label(time.ToString(duration.TotalDays >= 1 ? "MMM d HH:mm" : "HH:mm"));
            context.DrawText(stamp, new Point(Math.Clamp(x - stamp.Width / 2, 0, Math.Max(0, Bounds.Width - stamp.Width)), plot.Bottom + 4));
        }

        if (readings.Length == 0)
        {
            var empty = Label("No minute averages for this range");
            context.DrawText(empty, new Point(Math.Max(plot.Left, plot.Center.X - empty.Width / 2), plot.Center.Y - empty.Height / 2));
            return;
        }

        var minuteWidth = 60 / duration.TotalSeconds;
        using (context.PushClip(plot))
        {
            foreach (var series in _series) DrawBand(context, series, plot, Y, minuteWidth);
            foreach (var series in _series) DrawAverages(context, series, plot, Y, minuteWidth);
        }
        if (_series.Count > 1)
        {
            var x = plot.Left + 6;
            foreach (var series in _series)
            {
                var brush = ThemeBrush(series.BrushKey);
                var label = ChartAxes.Text(series.Name, textBrush, typeface, 10);
                context.DrawLine(new Pen(brush, 1.5, series.Dash), new Point(x, plot.Top + 9), new Point(x + 16, plot.Top + 9));
                context.DrawText(label, new Point(x + 20, plot.Top + 2));
                x += label.Width + 30;
            }
        }
    }

    private void DrawBand(DrawingContext context, TrendSeries series, Rect plot, Func<double, double> y, double minuteWidth)
    {
        var brush = ThemeBrush(series.BrushKey);
        var width = Math.Max(1, minuteWidth * plot.Width);
        var columns = new Dictionary<int, (double Low, double High)>();
        foreach (var point in series.Points)
        {
            if (!Valid(point.Value) || !Valid(point.Minimum) || !Valid(point.Maximum)) continue;
            var column = (int)Math.Floor(point.Offset * plot.Width);
            var low = point.Minimum!.Value;
            var high = point.Maximum!.Value;
            if (columns.TryGetValue(column, out var existing))
                (low, high) = (Math.Min(low, existing.Low), Math.Max(high, existing.High));
            columns[column] = (low, high);
        }
        using var opacity = context.PushOpacity(0.22);
        foreach (var (column, bounds) in columns)
        {
            var top = y(bounds.High);
            context.FillRectangle(brush, new Rect(plot.Left + column, top, width, Math.Max(1, y(bounds.Low) - top)));
        }
    }

    private void DrawAverages(DrawingContext context, TrendSeries series, Rect plot, Func<double, double> y, double minuteWidth)
    {
        var brush = ThemeBrush(series.BrushKey);
        var line = new Pen(brush, 1.5, series.Dash);
        TrendPoint? previous = null;
        Point previousPosition = default;
        foreach (var point in series.Points)
        {
            if (!Valid(point.Value))
            {
                previous = null;
                continue;
            }
            var x = plot.Left + point.Offset * plot.Width;
            var position = new Point(x, y(point.Value!.Value));
            if (previous is { Complete: true } prior && point.Complete &&
                point.Offset - prior.Offset <= minuteWidth * 1.01 && point.Device == prior.Device)
                context.DrawLine(line, previousPosition, position);
            else
                context.DrawEllipse(brush, null, position, 1.5, 1.5);
            previous = point;
            previousPosition = position;
        }
    }

    private static bool Valid(double? value) => value is { } reading && double.IsFinite(reading);

    private IBrush ThemeBrush(string name) =>
        this.TryFindResource(name, ActualThemeVariant, out var value) && value is IBrush brush ? brush : Brushes.Gray;
}
