using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace LnxMon;

public sealed class ResourceGauge : Control
{
    public static readonly StyledProperty<IBrush?> AccentProperty =
        AvaloniaProperty.Register<ResourceGauge, IBrush?>(nameof(Accent));

    private double? _value;
    private GaugePresentation _presentation;
    private double? _peak;

    static ResourceGauge() => AffectsRender<ResourceGauge>(AccentProperty);

    public IBrush? Accent
    {
        get => GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    internal void SetValue(double? fraction, double? peak)
    {
        _value = fraction;
        _peak = peak;
        InvalidateVisual();
    }

    internal void SetPresentation(GaugePresentation presentation)
    {
        _presentation = presentation;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Accent is not { } accent || _presentation == GaugePresentation.None || Bounds.Width < 6 || Bounds.Height < 5)
            return;

        var level = Fraction(_value);
        var peak = level is null ? null : Fraction(_peak);
        if (level is null) return;
        var marker = ThemeBrush("MonitorText", accent);
        var track = ThemeBrush("MonitorDivider", accent);
        if (_presentation is GaugePresentation.LeftBar or GaugePresentation.BottomBar or GaugePresentation.SegmentedBar)
            RenderBar(context, accent, track, marker, level.Value, peak);
        else
            RenderArc(context, accent, track, marker, level.Value, peak);
    }

    private IBrush ThemeBrush(string key, IBrush fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var resource) && resource is IBrush brush ? brush : fallback;

    private static double? Fraction(double? value) =>
        value is { } reading && double.IsFinite(reading) ? Math.Clamp(reading, 0, 1) : null;

    private void RenderArc(DrawingContext context, IBrush accent, IBrush track, IBrush marker, double level, double? peak)
    {
        var needle = _presentation == GaugePresentation.Needle;
        var stroke = needle ? 6d : 8d;
        var center = new Point(Bounds.Width / 2, Bounds.Height - stroke / 2);
        var rx = Math.Min((Bounds.Width - stroke) / 2, Math.Max(0, center.Y - 3) * (needle ? 1 : 1.2));
        var ry = needle ? rx : center.Y - 3;
        if (rx < 5 || ry < 5) return;

        Point At(double fraction, double offset = 0)
        {
            var angle = Math.PI * fraction;
            return new Point(center.X - (rx + offset) * Math.Cos(angle), center.Y - (ry + offset) * Math.Sin(angle));
        }

        void Arc(double from, double to, IBrush color)
        {
            var geometry = new StreamGeometry();
            using (var path = geometry.Open())
            {
                path.BeginFigure(At(from), false);
                path.ArcTo(At(to), new Size(rx, ry), 0, false, SweepDirection.Clockwise);
                path.EndFigure(false);
            }

            context.DrawGeometry(null, new Pen(color, stroke), geometry);
        }

        if (_presentation == GaugePresentation.SegmentedArc)
        {
            var gap = Math.Min(0.025, 1 / (Math.PI * rx));
            for (var index = 0; index < 10; index++)
                Arc(index / 10d + gap, (index + 1) / 10d - gap, index < Math.Round(level * 10) ? accent : track);
        }
        else
        {
            Arc(0, 1, track);
            if (level is > 0 and var active) Arc(0, active, accent);
        }

        if (peak is { } high)
            context.DrawLine(new Pen(marker, 1.8), At(high, -stroke / 2 - 1), At(high, stroke / 2 + 1));
        if (needle)
        {
            context.DrawLine(new Pen(accent, 2.4, lineCap: PenLineCap.Round), center, At(level, -stroke / 2 - 2));
            context.DrawEllipse(accent, null, center, 3, 3);
        }
    }

    private void RenderBar(DrawingContext context, IBrush accent, IBrush track, IBrush marker, double level, double? peak)
    {
        const double start = 1;
        if (_presentation == GaugePresentation.LeftBar)
        {
            var barWidth = Bounds.Width - 2 * start;
            var height = Bounds.Height - 8;
            context.DrawRectangle(track, null, new Rect(start, 4, barWidth, height), 2, 2);
            if (level is > 0 and var active)
                context.DrawRectangle(accent, null, new Rect(start, 4 + height * (1 - active), barWidth, height * active), 2, 2);
            if (peak is { } high)
            {
                var markerY = 4 + height * (1 - high);
                context.DrawLine(new Pen(marker, 1.8), new Point(start - 1, markerY), new Point(start + barWidth + 1, markerY));
            }
            return;
        }

        var width = Bounds.Width - 2 * start;
        var y = (Bounds.Height - 5) / 2;
        if (_presentation == GaugePresentation.SegmentedBar)
        {
            var gap = Math.Min(2, width / 20);
            var segment = (width - gap * 9) / 10;
            for (var index = 0; index < 10; index++)
            {
                var color = index < Math.Round(level * 10) ? accent : track;
                context.DrawRectangle(color, null, new Rect(start + index * (segment + gap), y, segment, 5));
            }
        }
        else
        {
            context.DrawRectangle(track, null, new Rect(start, y, width, 5), 3, 3);
            if (level is > 0 and var active)
                context.DrawRectangle(accent, null, new Rect(start, y, width * active, 5), 3, 3);
        }
        if (peak is { } top)
        {
            var x = start + width * top;
            context.DrawLine(new Pen(marker, 1.8), new Point(x, 0), new Point(x, Bounds.Height));
        }
    }
}
