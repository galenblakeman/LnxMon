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
        DrawSamples(context, samples, SparklineBrush());
    }

    private IBrush SparklineBrush() => Accent ??
        (this.TryFindResource("MonitorCpu", ActualThemeVariant, out var value) && value is IBrush resource ? resource : Brushes.Gray);

    private void DrawSamples(DrawingContext context, IReadOnlyList<double?> samples, IBrush brush)
    {
        var pen = new Pen(brush, 1.25);
        Point? previous = null;
        for (var i = 0; i < samples.Count; i++)
        {
            if (ValidSample(samples[i]) is not { } reading)
            {
                previous = null;
                continue;
            }

            var point = SamplePoint(reading, i, samples.Count);
            if (previous is { } start) context.DrawLine(pen, start, point);
            else context.DrawEllipse(brush, null, point, 1, 1);
            previous = point;
        }
    }

    private static double? ValidSample(double? value) => value is { } reading && double.IsFinite(reading) ? reading : null;

    private Point SamplePoint(double reading, int index, int count)
    {
        var x = count == 1 ? Bounds.Width - 1 : index * (Bounds.Width - 2) / (count - 1) + 1;
        return new Point(x, Bounds.Height - 2 - Math.Clamp(reading / 100, 0, 1) * (Bounds.Height - 4));
    }
}
