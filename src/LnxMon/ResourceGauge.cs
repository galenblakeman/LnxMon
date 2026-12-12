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
        if (Accent is not { } accent || !HasRoomToRender()) return;
        if (Fraction(_value) is not { } level) return;
        var peak = Fraction(_peak);
        var marker = ThemeBrush("MonitorText", accent);
        var track = ThemeBrush("MonitorDivider", accent);
        if (IsBarPresentation())
            RenderBar(context, accent, track, marker, level, peak);
        else
            RenderArc(context, accent, track, marker, level, peak);
    }

    private bool HasRoomToRender() => _presentation != GaugePresentation.None && !(Bounds.Width < 6 || Bounds.Height < 5);

    private bool IsBarPresentation() =>
        _presentation is GaugePresentation.LeftBar or GaugePresentation.BottomBar or GaugePresentation.SegmentedBar;

    private IBrush ThemeBrush(string key, IBrush fallback) =>
        this.TryFindResource(key, ActualThemeVariant, out var resource) && resource is IBrush brush ? brush : fallback;

    private static double? Fraction(double? value) =>
        value is { } reading && double.IsFinite(reading) ? Math.Clamp(reading, 0, 1) : null;

    private readonly record struct GaugeArc(Point Center, double RadiusX, double RadiusY, double Stroke)
    {
        internal Point At(double fraction, double offset = 0)
        {
            var angle = Math.PI * fraction;
            return new Point(Center.X - (RadiusX + offset) * Math.Cos(angle), Center.Y - (RadiusY + offset) * Math.Sin(angle));
        }
    }

    private GaugeArc CreateArc(bool needle)
    {
        var stroke = needle ? 6d : 8d;
        var center = new Point(Bounds.Width / 2, Bounds.Height - stroke / 2);
        var rx = Math.Min((Bounds.Width - stroke) / 2, Math.Max(0, center.Y - 3) * (needle ? 1 : 1.2));
        var ry = needle ? rx : center.Y - 3;
        return new(center, rx, ry, stroke);
    }

    private void RenderArc(DrawingContext context, IBrush accent, IBrush track, IBrush marker, double level, double? peak)
    {
        var needle = _presentation == GaugePresentation.Needle;
        var arc = CreateArc(needle);
        if (arc.RadiusX < 5 || arc.RadiusY < 5) return;

        DrawArcTrack(context, arc, accent, track, level);
        DrawArcPeak(context, arc, marker, peak);
        if (needle) DrawNeedle(context, arc, accent, level);
    }

    private void DrawArcTrack(DrawingContext context, GaugeArc arc, IBrush accent, IBrush track, double level)
    {
        if (_presentation == GaugePresentation.SegmentedArc)
        {
            var gap = Math.Min(0.025, 1 / (Math.PI * arc.RadiusX));
            for (var index = 0; index < 10; index++)
                DrawArc(context, arc, index / 10d + gap, (index + 1) / 10d - gap, SegmentColor(index, level, accent, track));
            return;
        }

        DrawArc(context, arc, 0, 1, track);
        if (level > 0) DrawArc(context, arc, 0, level, accent);
    }

    private static IBrush SegmentColor(int index, double level, IBrush accent, IBrush track) =>
        index < Math.Round(level * 10) ? accent : track;

    private static void DrawArc(DrawingContext context, GaugeArc arc, double from, double to, IBrush color)
    {
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            path.BeginFigure(arc.At(from), false);
            path.ArcTo(arc.At(to), new Size(arc.RadiusX, arc.RadiusY), 0, false, SweepDirection.Clockwise);
            path.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(color, arc.Stroke), geometry);
    }

    private static void DrawArcPeak(DrawingContext context, GaugeArc arc, IBrush marker, double? peak)
    {
        if (peak is { } high)
            context.DrawLine(new Pen(marker, 1.8), arc.At(high, -arc.Stroke / 2 - 1), arc.At(high, arc.Stroke / 2 + 1));
    }

    private static void DrawNeedle(DrawingContext context, GaugeArc arc, IBrush accent, double level)
    {
        context.DrawLine(new Pen(accent, 2.4, lineCap: PenLineCap.Round), arc.Center, arc.At(level, -arc.Stroke / 2 - 2));
        context.DrawEllipse(accent, null, arc.Center, 3, 3);
    }

    private void RenderBar(DrawingContext context, IBrush accent, IBrush track, IBrush marker, double level, double? peak)
    {
        if (_presentation == GaugePresentation.LeftBar)
            DrawVerticalBar(context, accent, track, marker, level, peak);
        else
            DrawHorizontalBar(context, accent, track, marker, level, peak);
    }

    private void DrawVerticalBar(DrawingContext context, IBrush accent, IBrush track, IBrush marker, double level, double? peak)
    {
        const double start = 1;
        var barWidth = Bounds.Width - 2 * start;
        var height = Bounds.Height - 8;
        context.DrawRectangle(track, null, new Rect(start, 4, barWidth, height), 2, 2);
        if (level > 0)
            context.DrawRectangle(accent, null, new Rect(start, 4 + height * (1 - level), barWidth, height * level), 2, 2);
        if (peak is { } high)
        {
            var markerY = 4 + height * (1 - high);
            context.DrawLine(new Pen(marker, 1.8), new Point(start - 1, markerY), new Point(start + barWidth + 1, markerY));
        }
    }

    private void DrawHorizontalBar(DrawingContext context, IBrush accent, IBrush track, IBrush marker, double level, double? peak)
    {
        const double start = 1;
        var width = Bounds.Width - 2 * start;
        var y = (Bounds.Height - 5) / 2;
        if (_presentation == GaugePresentation.SegmentedBar)
            DrawBarSegments(context, start, y, width, level, accent, track);
        else
        {
            context.DrawRectangle(track, null, new Rect(start, y, width, 5), 3, 3);
            if (level > 0)
                context.DrawRectangle(accent, null, new Rect(start, y, width * level, 5), 3, 3);
        }
        if (peak is { } top)
        {
            var x = start + width * top;
            context.DrawLine(new Pen(marker, 1.8), new Point(x, 0), new Point(x, Bounds.Height));
        }
    }

    private static void DrawBarSegments(DrawingContext context, double start, double y, double width, double level,
        IBrush accent, IBrush track)
    {
        var gap = Math.Min(2, width / 20);
        var segment = (width - gap * 9) / 10;
        for (var index = 0; index < 10; index++)
        {
            var color = SegmentColor(index, level, accent, track);
            context.DrawRectangle(color, null, new Rect(start + index * (segment + gap), y, segment, 5));
        }
    }

}
