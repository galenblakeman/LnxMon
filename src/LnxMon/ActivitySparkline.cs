using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace LnxMon;

public sealed class ActivitySparkline : Control
{
    public static readonly StyledProperty<IReadOnlyList<double?>?> SamplesProperty =
        AvaloniaProperty.Register<ActivitySparkline, IReadOnlyList<double?>?>(nameof(Samples));

    public static readonly StyledProperty<IBrush?> AccentProperty =
        AvaloniaProperty.Register<ActivitySparkline, IBrush?>(nameof(Accent));

    static ActivitySparkline() => AffectsRender<ActivitySparkline>(SamplesProperty, AccentProperty);

    public IBrush? Accent
    {
        get => GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    public IReadOnlyList<double?>? Samples
    {
        get => GetValue(SamplesProperty);
        set => SetValue(SamplesProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        if (Samples is not { Count: > 0 } samples || Bounds.Width <= 0 || Bounds.Height < 4) return;
        var brush = Accent ?? (this.TryFindResource("MonitorCpu", ActualThemeVariant, out var value) && value is IBrush resource
            ? resource : Brushes.Gray);
        var pen = new Pen(brush, 1.25);
        Point? previous = null;
        for (var i = 0; i < samples.Count; i++)
        {
            if (samples[i] is not { } reading || !double.IsFinite(reading))
            {
                previous = null;
                continue;
            }

            var x = samples.Count == 1 ? Bounds.Width - 1 : i * (Bounds.Width - 2) / (samples.Count - 1) + 1;
            var point = new Point(x, Bounds.Height - 2 - Math.Clamp(reading / 100, 0, 1) * (Bounds.Height - 4));
            if (previous is { } start) context.DrawLine(pen, start, point);
            else context.DrawEllipse(brush, null, point, 1, 1);
            previous = point;
        }
    }
}
