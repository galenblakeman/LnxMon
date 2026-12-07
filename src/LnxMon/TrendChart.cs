using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace LnxMon;

internal readonly record struct TrendPoint(double Offset, double? Value, string? Device);

public sealed class TrendChart : Control
{
    private static readonly Pen Line = new(Brushes.RoyalBlue, 1.5);
    private IReadOnlyList<TrendPoint> _points = [];
    private double _minuteWidth;

    internal void Update(IReadOnlyList<TrendPoint> points, double minuteWidth)
    {
        _points = points;
        _minuteWidth = minuteWidth;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var maximum = Math.Max(1, _points.Select(point => point.Value).Max() ?? 0);
        TrendPoint? previous = null;
        Point previousPosition = default;
        foreach (var point in _points)
        {
            if (point.Value is not { } value)
            {
                previous = null;
                continue;
            }
            var position = new Point(Math.Clamp(point.Offset, 0, 1) * (Bounds.Width - 2) + 1,
                Bounds.Height - 2 - value / maximum * (Bounds.Height - 4));
            if (previous is { } prior && point.Offset - prior.Offset <= _minuteWidth * 1.01 && point.Device == prior.Device)
                context.DrawLine(Line, previousPosition, position);
            else
                context.DrawEllipse(Brushes.RoyalBlue, null, position, 1.5, 1.5);
            previous = point;
            previousPosition = position;
        }
    }
}
