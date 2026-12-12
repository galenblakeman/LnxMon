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

        DrawTrend(context, _end - _start);
    }

    private void DrawTrend(DrawingContext context, TimeSpan duration)
    {
        var grid = new Pen(ThemeBrush("MonitorDivider"), 0.8);
        var textBrush = ThemeBrush("MonitorText");
        var typeface = ChartAxes.Typeface(this);
        FormattedText Label(string text) => ChartAxes.Text(text, textBrush, typeface, 11);

        var readings = _series.SelectMany(series => series.Points).Where(point => Valid(point.Value)).ToArray();
        var (minimum, maximum) = TrendBounds(readings);
        var ticks = TrendTicks(minimum, maximum, Label);
        var left = Math.Ceiling(ticks.Max(label => label.Width) + 12);
        var plot = new Rect(left, 10, Math.Max(0, Bounds.Width - left - 12), Bounds.Height - 30);
        if (plot.Width < 70 || plot.Height < 18) return;

        DrawTrendScale(context, grid, plot, ticks);
        DrawTrendTimeAxis(context, grid, plot, duration, Label);
        if (readings.Length == 0)
        {
            DrawEmptyTrend(context, plot, Label("No minute averages for this range"));
            return;
        }

        double Y(double value) => plot.Bottom - Math.Clamp((value - minimum) / (maximum - minimum), 0, 1) * plot.Height;
        DrawTrendSeries(context, plot, Y, 60 / duration.TotalSeconds);
        DrawTrendLegend(context, plot, textBrush, typeface);
    }

    private (double Minimum, double Maximum) TrendBounds(TrendPoint[] readings)
    {
        var peak = TrendPeak(readings);
        if (_unit == ChartUnit.Temperature)
            return TemperatureDisplay.Bounds(TrendMinimum(readings), peak, _temperatureUnit);
        return (0d, _unit == ChartUnit.Percent ? 100 : ChartAxes.NiceMaximum(_unit, peak));
    }

    private static double TrendPeak(TrendPoint[] readings) =>
        readings.Select(point => point.Maximum ?? point.Value).Max() ?? 0;

    private static double TrendMinimum(TrendPoint[] readings) =>
        readings.Select(point => point.Minimum ?? point.Value).Min() ?? 0;

    private FormattedText[] TrendTicks(double minimum, double maximum, Func<string, FormattedText> label)
    {
        var divisions = Bounds.Height < 100 ? 2 : 4;
        return Enumerable.Range(0, divisions + 1).Select(tick =>
            label(ChartAxes.Format(_unit, minimum + (maximum - minimum) * tick / divisions, _temperatureUnit))).ToArray();
    }

    private static void DrawTrendScale(DrawingContext context, Pen grid, Rect plot, FormattedText[] ticks)
    {
        var divisions = ticks.Length - 1;
        for (var tick = 0; tick <= divisions; tick++)
        {
            var y = plot.Bottom - plot.Height * tick / divisions;
            context.DrawLine(grid, new Point(plot.Left, y), new Point(plot.Right, y));
            var scale = ticks[tick];
            context.DrawText(scale, new Point(plot.Left - scale.Width - 6, y - scale.Height / 2));
        }
    }

    private void DrawTrendTimeAxis(DrawingContext context, Pen grid, Rect plot, TimeSpan duration, Func<string, FormattedText> label)
    {
        var step = ChartAxes.TimeTickStep(plot.Width);
        var format = duration.TotalDays >= 1 ? "MMM d HH:mm" : "HH:mm";
        for (var tick = 0; tick <= 4; tick++)
        {
            var fraction = tick / 4d;
            var x = plot.Left + plot.Width * fraction;
            context.DrawLine(grid, new Point(x, plot.Top), new Point(x, plot.Bottom));
            if (tick % step != 0) continue;

            var time = (_start + duration * fraction).ToLocalTime();
            var stamp = label(time.ToString(format));
            context.DrawText(stamp, new Point(Math.Clamp(x - stamp.Width / 2, 0, Math.Max(0, Bounds.Width - stamp.Width)), plot.Bottom + 4));
        }
    }

    private static void DrawEmptyTrend(DrawingContext context, Rect plot, FormattedText empty)
    {
        context.DrawText(empty, new Point(Math.Max(plot.Left, plot.Center.X - empty.Width / 2), plot.Center.Y - empty.Height / 2));
    }

    private void DrawTrendSeries(DrawingContext context, Rect plot, Func<double, double> y, double minuteWidth)
    {
        using (context.PushClip(plot))
        {
            foreach (var series in _series) DrawBand(context, series, plot, y, minuteWidth);
            foreach (var series in _series) DrawAverages(context, series, plot, y, minuteWidth);
        }
    }

    private void DrawTrendLegend(DrawingContext context, Rect plot, IBrush textBrush, Typeface typeface)
    {
        if (_series.Count <= 1) return;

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

    private void DrawBand(DrawingContext context, TrendSeries series, Rect plot, Func<double, double> y, double minuteWidth)
    {
        var brush = ThemeBrush(series.BrushKey);
        var width = Math.Max(1, minuteWidth * plot.Width);
        var columns = new Dictionary<int, (double Low, double High)>();
        foreach (var point in series.Points)
        {
            if (!HasTrendBand(point)) continue;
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
            if (CanJoinTrendPoints(previous, point, minuteWidth))
                context.DrawLine(line, previousPosition, position);
            else
                context.DrawEllipse(brush, null, position, 1.5, 1.5);
            previous = point;
            previousPosition = position;
        }
    }

    private static bool HasTrendBand(TrendPoint point) => Valid(point.Value) && Valid(point.Minimum) && Valid(point.Maximum);

    private static bool CanJoinTrendPoints(TrendPoint? previous, TrendPoint point, double minuteWidth) =>
        previous is { Complete: true } prior && point.Complete &&
        point.Offset - prior.Offset <= minuteWidth * 1.01 && point.Device == prior.Device;

    private static bool Valid(double? value) => value is { } reading && double.IsFinite(reading);

    private IBrush ThemeBrush(string name) =>
        this.TryFindResource(name, ActualThemeVariant, out var value) && value is IBrush brush ? brush : Brushes.Gray;
}
