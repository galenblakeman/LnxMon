using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using MonCore.Monitoring;

namespace LnxMon;

/// <summary>A bounded recent-resource plot; null and gap observations break the trace.</summary>
public sealed class ResourceHistoryChart : Control
{
    private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromRgb(125, 125, 125)), 0.5);
    private static readonly Pen CpuPen = new(new SolidColorBrush(Color.FromRgb(47, 117, 216)), 2);
    private static readonly Pen MemoryPen = new(new SolidColorBrush(Color.FromRgb(0, 151, 136)), 2);
    private static readonly Pen DiskPen = new(new SolidColorBrush(Color.FromRgb(220, 141, 42)), 2);
    private IReadOnlyList<MonitorSample> _samples = [];

    public IReadOnlyList<MonitorSample> Samples
    {
        get => _samples;
        set { _samples = value ?? []; InvalidateVisual(); }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width < 20 || height < 20) return;
        for (var percent = 0; percent <= 100; percent += 50)
        {
            var y = Y(percent, height);
            context.DrawLine(GridPen, new Point(0, y), new Point(width, y));
        }
        Draw(context, CpuPen, sample => sample.TotalCpuPercent, width, height);
        Draw(context, MemoryPen, sample => sample.Resources.MemoryPercent, width, height);
        Draw(context, DiskPen, sample => sample.Resources.DiskActivePercent, width, height);
    }

    private void Draw(DrawingContext context, Pen pen, Func<MonitorSample, double?> reading,
        double width, double height)
    {
        Point? previous = null;
        for (var i = 0; i < _samples.Count; i++)
        {
            var sample = _samples[i];
            var value = sample.IsGap ? null : reading(sample);
            if (value is not { } percent || !double.IsFinite(percent))
            {
                previous = null;
                continue;
            }
            var point = new Point(_samples.Count == 1 ? width : i * width / (_samples.Count - 1),
                Y(percent, height));
            if (previous is { } prior) context.DrawLine(pen, prior, point);
            previous = point;
        }
    }

    private static double Y(double percent, double height) =>
        height - 1 - Math.Clamp(percent, 0, 100) * (height - 2) / 100;
}
