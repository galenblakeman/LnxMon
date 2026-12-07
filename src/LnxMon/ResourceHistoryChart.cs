using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using MonCore.Monitoring;

namespace LnxMon;

internal enum HistoryChartMode { Overview, Cpu, Memory, DiskActivity, DiskThroughput, DiskLatency, Network }

/// <summary>Retained resource readings, with gaps and selection changes breaking the traces.</summary>
public sealed class ResourceHistoryChart : Control
{
    private static readonly Pen GridPen = new(new SolidColorBrush(Color.FromRgb(125, 125, 125)), 0.5);
    private static readonly Pen Blue = new(new SolidColorBrush(Color.FromRgb(47, 117, 216)), 2);
    private static readonly Pen Teal = new(new SolidColorBrush(Color.FromRgb(0, 151, 136)), 2);
    private static readonly Pen Orange = new(new SolidColorBrush(Color.FromRgb(220, 141, 42)), 2);
    private IReadOnlyList<MonitorSample> _samples = [];
    private HistoryChartMode _mode;
    private MonitorSample? _selected;

    internal MonitorSample? Selected
    {
        get => _selected;
        set { _selected = value; InvalidateVisual(); }
    }

    public IReadOnlyList<MonitorSample> Samples
    {
        get => _samples;
        set { _samples = value; InvalidateVisual(); }
    }

    internal HistoryChartMode Mode
    {
        get => _mode;
        set { _mode = value; InvalidateVisual(); }
    }

    private sealed record Series(Pen Pen, Func<MonitorSample, double?> Read, Func<MonitorSample, string>? Device = null);
    private static readonly Series Cpu = new(Blue, sample => sample.TotalCpuPercent);
    private static readonly Series Memory = new(Teal, sample => sample.Resources.MemoryPercent);
    private static readonly Series[][] Modes =
    [
        [Cpu, Memory, new(Orange, s => s.Resources.DiskActivePercent, s => s.Resources.DiskName)],
        [Cpu],
        [Memory],
        [new(Blue, s => s.Resources.DiskActivePercent, s => s.Resources.DiskName),
            new(Teal, s => s.Resources.SecondaryDiskActivePercent, s => s.Resources.SecondaryDiskName)],
        [new(Blue, s => s.Resources.DiskBytesPerSecond, s => s.Resources.DiskName),
            new(Teal, s => s.Resources.SecondaryDiskBytesPerSecond, s => s.Resources.SecondaryDiskName)],
        [new(Blue, s => s.Resources.DiskResponseSeconds * 1000, s => s.Resources.DiskName),
            new(Teal, s => s.Resources.SecondaryDiskResponseSeconds * 1000, s => s.Resources.SecondaryDiskName)],
        [new(Blue, s => s.Resources.ReceiveBytesPerSecond, s => s.Resources.NetworkId),
            new(Teal, s => s.Resources.SendBytesPerSecond, s => s.Resources.NetworkId)]
    ];

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width < 20 || height < 20 || _samples.Count == 0) return;
        for (var fraction = 0d; fraction <= 1; fraction += 0.5)
        {
            var y = Y(fraction, height);
            context.DrawLine(GridPen, new Point(0, y), new Point(width, y));
        }
        var series = Modes[(int)Mode];
        var maximum = Mode <= HistoryChartMode.DiskActivity ? 100 :
            Math.Max(1, series.SelectMany(line => _samples.Select(line.Read)).Where(x => x is { } v && double.IsFinite(v)).Max() ?? 0);
        foreach (var line in series) Draw(context, line, maximum, width, height);
        if (Selected is { } selected)
        {
            var index = Array.FindIndex(_samples.ToArray(), sample => SampleKey.Of(sample) == SampleKey.Of(selected));
            if (index >= 0)
            {
                var x = X(index, width);
                context.DrawLine(GridPen, new Point(x, 0), new Point(x, height));
            }
        }
    }

    private void Draw(DrawingContext context, Series series, double maximum, double width, double height)
    {
        Point? previous = null;
        string? device = null;
        for (var i = 0; i < _samples.Count; i++)
        {
            var sample = _samples[i];
            var value = sample.IsGap ? null : series.Read(sample);
            if (value is not { } reading || !double.IsFinite(reading))
            {
                previous = null;
                continue;
            }
            var point = new Point(X(i, width), Y(reading / maximum, height));
            var currentDevice = series.Device?.Invoke(sample);
            if (previous is { } prior && currentDevice == device) context.DrawLine(series.Pen, prior, point);
            else context.DrawEllipse(series.Pen.Brush, null, point, 1.5, 1.5);
            previous = point;
            device = currentDevice;
        }
    }

    private double X(int index, double width)
    {
        var first = _samples[0].MonotonicTimestamp;
        var span = _samples[^1].MonotonicTimestamp - first;
        var fraction = span > 0 ? (_samples[index].MonotonicTimestamp - first) / (double)span :
            _samples.Count == 1 ? 1 : index / (double)(_samples.Count - 1);
        return width * Math.Clamp(fraction, 0, 1);
    }

    private static double Y(double fraction, double height) =>
        height - 1 - Math.Clamp(fraction, 0, 1) * (height - 2);
}
