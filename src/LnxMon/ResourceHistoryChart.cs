using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using MonCore.Monitoring;

namespace LnxMon;

internal enum HistoryChartMode
{
    Overview, Cpu, Memory, DiskActivity, DiskThroughput, DiskLatency, Network,
    SmallMultiples, Heatmap, LogicalProcessors, Temperatures,
    FocusCpu, FocusMemory, FocusDisk, FocusNetwork, FocusGpu, FocusDisk2
}

[Flags]
internal enum ChartResource
{
    None = 0,
    Cpu = 1, Memory = 2, Disk = 4, SecondDisk = 8, Network = 16, Gpu = 32,
    All = Cpu | Memory | Disk | SecondDisk | Network | Gpu
}

/// <summary>Resource readings rendered with gaps at missing observations and device changes.</summary>
public sealed partial class ResourceHistoryChart : Control
{
    private IReadOnlyList<MonitorSample> _samples = [];
    private HistoryChartMode _mode;
    private MonitorSample? _selected;
    private ChartResource _visibleResources = ChartResource.All;

    private TemperatureUnit _temperatureUnit;

    internal TemperatureUnit TemperatureUnit
    {
        get => _temperatureUnit;
        set { if (_temperatureUnit != value) { _temperatureUnit = value; InvalidateVisual(); } }
    }

    private string FormatAxis(ChartUnit unit, double value) => ChartAxes.Format(unit, value, TemperatureUnit);

    internal DateTimeOffset? WindowStart { get; set; }
    internal DateTimeOffset? WindowEnd { get; set; }
    internal bool LiveTimeAxis { get; set; }

    internal MonitorSample? Selected
    {
        get => _selected;
        set
        {
            _selected = value;
            if (value is null) _readingFlyout?.Hide();
            InvalidateVisual();
        }
    }

    public IReadOnlyList<MonitorSample> Samples
    {
        get => _samples;
        set { _samples = value; InvalidateVisual(); }
    }

    internal HistoryChartMode Mode
    {
        get => _mode;
        set
        {
            if (_mode == value) return;
            _mode = value;
            ClearReadingPlots();
            _readingFlyout?.Hide();
            InvalidateVisual();
        }
    }

    internal ChartResource VisibleResources
    {
        get => _visibleResources;
        set { if (_visibleResources != value) { _visibleResources = value; InvalidateVisual(); } }
    }

    internal event Action<MonitorSample>? SampleRequested;
    internal event Action<MonitorSample>? SnapshotRequested;
    internal event Action? LiveRequested;
    internal event Action<bool>? MarkerRequested;
    internal IReadOnlyList<MonitorSample> Markers { get; set; } = [];

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!Focusable || e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;

        Focus();
        var point = e.GetPosition(this);
        if (ReadingPlotAt(point) is { } plot)
        {
            var sample = SampleAt(point.X, plot.Bounds);
            if (sample is not null) SnapshotRequested?.Invoke(sample);
            ShowReading(sample, plot.Processor);
            e.Handled = true;
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || !Focusable) return;
        if (e.KeyModifiers == KeyModifiers.Control && e.Key is Key.Left or Key.Right)
            MarkerRequested?.Invoke(e.Key == Key.Left);
        else if (e.KeyModifiers != KeyModifiers.None) return;
        else if (e.Key == Key.End) LiveRequested?.Invoke();
        else if (_samples.Count > 0 && e.Key is Key.Left or Key.Right or Key.Home)
        {
            var index = SelectedIndex();
            if (index < 0) index = _samples.Count - 1;
            index = e.Key == Key.Home ? 0 : Math.Clamp(index + (e.Key == Key.Left ? -1 : 1), 0, _samples.Count - 1);
            SampleRequested?.Invoke(_samples[index]);
        }
        else return;
        e.Handled = true;
    }

    private sealed record Series(ChartResource Resource, string Label, string BrushKey, Func<MonitorSample, double?> Read,
        ChartUnit Unit = ChartUnit.Percent, Func<MonitorSample, string>? Device = null,
        IDashStyle? Dash = null, bool PerProcessor = false);

    private sealed record Pane(Series[] Lines, string? SideLabel = null, int Weight = 1);

    private static readonly Series Cpu = new(ChartResource.Cpu, "CPU", "MonitorCpu", s => s.TotalCpuPercent);
    private static readonly Series Memory = new(ChartResource.Memory, "Memory", "MonitorMemory", s => s.Resources.MemoryPercent);
    private static readonly Series Disk = new(ChartResource.Disk, "Disk 1", "MonitorDisk", s => s.Resources.DiskActivePercent,
        Device: s => s.Resources.DiskName);
    private static readonly Series SecondDisk = new(ChartResource.SecondDisk, "Disk 2", "MonitorSecondDisk",
        s => s.Resources.SecondaryDiskActivePercent, Device: s => s.Resources.SecondaryDiskName);
    private static readonly Series Receive = new(ChartResource.Network, "Network", "MonitorNetwork",
        s => s.Resources.ReceiveBytesPerSecond, ChartUnit.Throughput, s => s.Resources.NetworkId);
    private static readonly Series Send = Receive with
    {
        Label = "Send", Read = s => s.Resources.SendBytesPerSecond, Dash = DashStyle.Dash
    };
    private static readonly Series Gpu = new(ChartResource.Gpu, "GPU", "MonitorGpu", s => s.Resources.GpuPercent,
        Device: s => s.Resources.GpuName);
    private static readonly Series[] Overview = [Cpu, Memory, Disk, SecondDisk, Receive, Gpu];
    private static readonly Series[] Temperatures =
    [
        Cpu with
        {
            Label = "CPU temp.", BrushKey = "MonitorTemperature", Unit = ChartUnit.Temperature,
            Read = s => s.Resources.CpuTemperature?.Celsius,
            Device = s => s.Resources.CpuTemperature is { } reading ? $"{reading.HardwareId}/{reading.SensorId}/{reading.Generation}" : ""
        },
        Disk with
        {
            Label = "Disk 1 temp.", Unit = ChartUnit.Temperature, Read = s => s.Resources.DiskTemperatureCelsius
        },
        SecondDisk with
        {
            Label = "Disk 2 temp.", Unit = ChartUnit.Temperature, Read = s => s.Resources.SecondaryDiskTemperatureCelsius
        },
        Gpu with
        {
            Label = "GPU temp.", Unit = ChartUnit.Temperature, Read = s => s.Resources.GpuThermals.FirstOrDefault()?.TemperatureCelsius,
            Device = s => s.Resources.GpuThermals.FirstOrDefault() is { } reading ? $"{reading.AdapterId}/{reading.SensorId}/{reading.SensorGeneration}" : ""
        }
    ];

    internal static ChartResource FocusResource(HistoryChartMode mode) => mode switch
    {
        HistoryChartMode.FocusCpu => ChartResource.Cpu,
        HistoryChartMode.FocusMemory => ChartResource.Memory,
        HistoryChartMode.FocusDisk => ChartResource.Disk,
        HistoryChartMode.FocusDisk2 => ChartResource.SecondDisk,
        HistoryChartMode.FocusNetwork => ChartResource.Network,
        HistoryChartMode.FocusGpu => ChartResource.Gpu,
        _ => ChartResource.None
    };

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        ClearReadingPlots();
        if (Focusable) context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));
        var height = Bounds.Height - 24;
        if (Bounds.Width < 100 || height < 12 || _samples.Count == 0) return;

        var grid = new Pen(Brush("MonitorDivider"), 0.8);
        var labels = Brush("MonitorText");
        var series = GetSeries().Where(line => (VisibleResources & line.Resource) != 0).ToArray();
        if (series.Length == 0 || !series.Any(HasReadings))
        {
            var notice = series.Length == 0 ? "No resources selected" : "No readings available";
            if (Mode == HistoryChartMode.LogicalProcessors && VisibleResources.HasFlag(ChartResource.Cpu))
                notice = "Logical processor readings unavailable";
            context.DrawText(Label(notice, labels), new Point(8, 8));
            return;
        }

        if (Mode == HistoryChartMode.Temperatures)
            series = series.Where(HasReadings).ToArray();

        if (Mode == HistoryChartMode.LogicalProcessors)
        {
            DrawProcessorGrid(context, series, grid, labels, height);
            DrawTimeAxis(context, labels, 4, Bounds.Width - 8);
            return;
        }

        var panes = GetPanes(series);
        var gutter = LabelGutter(panes, labels);
        var overlayTemperature = panes[0].Lines.FirstOrDefault(line => line.Unit == ChartUnit.Temperature);
        var rightGutter = overlayTemperature is not null && panes[0].Lines.Any(line => line.Unit == ChartUnit.Percent)
            ? Math.Ceiling(Label(FormatAxis(ChartUnit.Temperature, TemperatureRange([overlayTemperature]).Maximum), labels).Width + 12)
            : 12;
        var width = Bounds.Width - gutter - rightGutter;
        if (width < 60) return;

        if (Focusable)
        {
            _readingPlot = new Rect(gutter, 0, width, height);
            _readingDetails = panes.SelectMany(pane => pane.Lines)
                .Where(line => line.Unit is ChartUnit.Temperature or ChartUnit.Latency ||
                    (line.Unit == ChartUnit.Throughput && line.Label is "Read" or "Write"))
                .ToArray();
        }

        var focused = FocusResource(Mode) != ChartResource.None && panes.Length > 1;
        var primaryHeight = focused ? Math.Floor(height * 0.55) : 0;
        var spacing = focused ? Math.Min(5, height * 0.04) : 0;
        var laneBudget = height - primaryHeight - spacing;
        var totalWeight = panes.Skip(focused ? 1 : 0).Sum(pane => pane.Weight);
        var top = 0d;
        for (var index = 0; index < panes.Length; index++)
        {
            var pane = panes[index];
            var paneHeight = focused && index == 0 ? primaryHeight : laneBudget * pane.Weight / totalWeight;
            DrawPane(context, pane, new Rect(gutter, top, width, paneHeight), grid, labels);
            top += paneHeight + (focused && index == 0 ? spacing : 0);
        }
        foreach (var marker in Markers)
        {
            if (marker.Timestamp < _samples[0].Timestamp || marker.Timestamp > _samples[^1].Timestamp) continue;
            var x = gutter + TimeX(marker.Timestamp, width);
            context.DrawLine(new Pen(Brush("MonitorTemperature"), 2), new Point(x, 0), new Point(x, 8));
        }
        DrawTimeAxis(context, labels, gutter, width);
    }

    private Pane[] GetPanes(Series[] series)
    {
        if (Mode is HistoryChartMode.SmallMultiples or HistoryChartMode.Heatmap)
            return series.Select(line => new Pane([line], line.Label)).ToArray();

        var focus = FocusResource(Mode);
        if (focus == ChartResource.None) return [new Pane(series)];

        var panes = new List<Pane> { new(series.Where(line => line.Resource == focus).ToArray()) };
        if (focus == ChartResource.Disk)
        {
            panes.Add(new Pane(
            [
                Disk with { Label = "Read", Unit = ChartUnit.Throughput, Read = s => s.Resources.DiskReadBytesPerSecond },
                Disk with { Label = "Write", Unit = ChartUnit.Throughput, Read = s => s.Resources.DiskWriteBytesPerSecond, Dash = DashStyle.Dash }
            ], "Disk I/O", 2));
            panes.Add(new Pane(
                [Disk with { Unit = ChartUnit.Latency, Read = s => s.Resources.DiskResponseSeconds * 1000 }], "Latency", 2));
        }
        else if (focus == ChartResource.SecondDisk)
        {
            panes.Add(new Pane(
            [
                SecondDisk with { Label = "Read", Unit = ChartUnit.Throughput, Read = s => s.Resources.SecondaryDiskReadBytesPerSecond },
                SecondDisk with { Label = "Write", Unit = ChartUnit.Throughput, Read = s => s.Resources.SecondaryDiskWriteBytesPerSecond, Dash = DashStyle.Dash }
            ], "Disk I/O", 2));
            panes.Add(new Pane(
                [SecondDisk with { Unit = ChartUnit.Latency, Read = s => s.Resources.SecondaryDiskResponseSeconds * 1000 }], "Latency", 2));
        }
        panes.AddRange(series.Where(line => line.Resource != focus).Select(line => new Pane([line], line.Label)));
        return panes.Where(pane => pane.Lines.Length > 0).ToArray();
    }

    private bool HasReadings(Series series) => _samples.Any(sample => Value(series, sample) is not null);

    private double LabelGutter(Pane[] panes, IBrush labels)
    {
        if (Mode == HistoryChartMode.Overview) return Math.Ceiling(Label("100%", labels).Width + 12);

        var required = panes.SelectMany(pane =>
        {
            if (pane.SideLabel is { } label) return new[] { label, RangeText(pane) };
            var axis = Axis(pane);
            return new[] { FormatAxis(axis.Unit, axis.Minimum), FormatAxis(axis.Unit, axis.Maximum) };
        });
        return Math.Ceiling(required.Max(text => Label(text, labels).Width) + 12);
    }

    private void DrawProcessorGrid(DrawingContext context, Series[] series, Pen grid, IBrush labels, double height)
    {
        var count = series.Length;
        var columns = Math.Clamp((int)Math.Ceiling(Math.Sqrt(count * Bounds.Width / height / 2)), 1, count);
        var rows = (count + columns - 1) / columns;
        var tileWidth = Bounds.Width / columns;
        var tileHeight = height / rows;
        var sample = Selected ?? _samples[^1];
        var selected = SelectedIndex();

        for (var index = 0; index < count; index++)
        {
            var line = series[index];
            var tile = new Rect(index % columns * tileWidth, index / columns * tileHeight, tileWidth, tileHeight);
            using var tileClip = context.PushClip(tile);
            context.DrawRectangle(null, grid, tile.Deflate(1));
            var label = Label(line.Label, Brush(line.BrushKey), tileHeight < 35 ? 9 : 11);
            if (tileHeight >= label.Height + 8)
                context.DrawText(label, new Point(tile.X + 5, tile.Y + 2));
            if (tileWidth >= 100 && tileHeight >= 33 && Value(line, sample) is { } reading)
            {
                var value = Label(ChartAxes.Format(ChartUnit.Percent, reading), labels, 10);
                context.DrawText(value, new Point(tile.Right - value.Width - 5, tile.Y + 2));
            }

            var top = Math.Min(label.Height + 4, tileHeight * .42);
            var plot = new Rect(tile.X + 4, tile.Y + top, Math.Max(0, tileWidth - 8), Math.Max(0, tileHeight - top - 4));
            if (plot.Width < 4 || plot.Height < 3) continue;
            if (Focusable) _processorReadingPlots.Add(new ReadingPlot(plot, line));
            using var translate = context.PushTransform(Matrix.CreateTranslation(plot.X, plot.Y));
            using var clip = context.PushClip(new Rect(plot.Size));
            var middle = Y(.5, plot.Height);
            context.DrawLine(grid, new Point(0, middle), new Point(plot.Width, middle));
            DrawLine(context, line, 0, 100, plot.Width, plot.Height);
            DrawSelection(context, selected, plot.Width, plot.Height);
        }
    }

    private IEnumerable<Series> GetSeries()
    {
        IEnumerable<Series> PresentOverview() => Overview.Where(line => line.Resource is not (ChartResource.SecondDisk or ChartResource.Gpu) ||
            _samples.Any(sample => Value(line, sample) is not null));
        return Mode switch
        {
            HistoryChartMode.Cpu => [Cpu],
            HistoryChartMode.Memory => [Memory],
            HistoryChartMode.DiskActivity => [Disk, SecondDisk],
            HistoryChartMode.DiskThroughput =>
            [
                Disk with { Unit = ChartUnit.Throughput, Read = s => s.Resources.DiskBytesPerSecond },
                SecondDisk with { Unit = ChartUnit.Throughput, Read = s => s.Resources.SecondaryDiskBytesPerSecond }
            ],
            HistoryChartMode.DiskLatency =>
            [
                Disk with { Unit = ChartUnit.Latency, Read = s => s.Resources.DiskResponseSeconds * 1000 },
                SecondDisk with { Unit = ChartUnit.Latency, Read = s => s.Resources.SecondaryDiskResponseSeconds * 1000 }
            ],
            HistoryChartMode.Network => [Receive with { Label = "Receive" }, Send],
            HistoryChartMode.Temperatures => Temperatures,
            HistoryChartMode.LogicalProcessors => LogicalProcessors(),
            HistoryChartMode.FocusNetwork => PresentOverview().Where(line => line != Receive).Concat([Receive with { Label = "Receive" }, Send]),
            HistoryChartMode.FocusDisk2 => PresentOverview().Where(line => line != SecondDisk).Append(SecondDisk),
            HistoryChartMode.FocusCpu => PresentOverview().Concat(Temperatures.Where(line => line.Resource == ChartResource.Cpu && HasReadings(line))),
            HistoryChartMode.FocusGpu => PresentOverview().Where(line => line != Gpu).Append(Gpu)
                .Concat(Temperatures.Where(line => line.Resource == ChartResource.Gpu && HasReadings(line))),
            _ => PresentOverview()
        };
    }

    private IEnumerable<Series> LogicalProcessors()
    {
        var count = Selected?.LogicalProcessorPercents?.Count ??
            _samples.LastOrDefault(sample => !sample.IsGap && sample.LogicalProcessorPercents is not null)?.LogicalProcessorPercents?.Count ?? 0;
        return Enumerable.Range(0, count).Select(index => Cpu with
        {
            Label = $"CPU {index + 1}", PerProcessor = true,
            Read = sample => sample.LogicalProcessorPercents is { } readings && index < readings.Count ? readings[index] : null
        });
    }

    private (ChartUnit Unit, double Minimum, double Maximum) Axis(Pane pane)
    {
        if (Mode == HistoryChartMode.Overview || pane.Lines.Any(line => line.Unit == ChartUnit.Percent))
            return (ChartUnit.Percent, 0, 100);
        var unit = pane.Lines[0].Unit;
        if (unit != ChartUnit.Temperature) return (unit, 0, Maximum(pane.Lines, unit));

        var (minimum, maximum) = TemperatureRange(pane.Lines);
        return (unit, minimum, maximum);
    }

    private (double Minimum, double Maximum) TemperatureRange(IEnumerable<Series> lines)
    {
        var observed = lines.SelectMany(line => _samples.Select(sample => Value(line, sample))).ToArray();
        return TemperatureDisplay.Bounds(observed.Min() ?? 0, observed.Max() ?? 100, TemperatureUnit);
    }

    private string RangeText(Pane pane)
    {
        var axis = Axis(pane);
        var minimum = axis.Unit == ChartUnit.Temperature
            ? TemperatureDisplay.FromCelsius(axis.Minimum, TemperatureUnit) : axis.Minimum;
        return $"{minimum:0.##}–{FormatAxis(axis.Unit, axis.Maximum)}";
    }

    private void DrawPane(DrawingContext context, Pane pane, Rect bounds, Pen grid, IBrush labels)
    {
        if (bounds.Height < 3) return;
        var side = pane.SideLabel is not null;
        var inset = side ? Math.Min(3, bounds.Height / 8) : 8;
        var plot = bounds.Deflate(new Thickness(0, inset));
        if (plot.Height < 3) return;

        var axis = Axis(pane);
        var scales = pane.Lines.GroupBy(line => line.Unit).ToDictionary(group => group.Key, group => group.Key switch
        {
            var unit when unit == axis.Unit => (axis.Minimum, axis.Maximum),
            ChartUnit.Temperature => TemperatureRange(group),
            _ => (0d, Maximum(group, group.Key))
        });
        using var translation = context.PushTransform(Matrix.CreateTranslation(plot.X, plot.Y));
        using (context.PushClip(new Rect(plot.Size)))
        {
            for (var tick = 0; tick <= 4; tick++)
            {
                var x = plot.Width * tick / 4;
                context.DrawLine(grid, new Point(x, 0), new Point(x, plot.Height));
            }
            if (side)
                context.DrawLine(grid, new Point(0, 1), new Point(plot.Width, 1));
            else
            {
                var divisions = plot.Height < 64 ? 2 : 4;
                for (var tick = 0; tick <= divisions; tick++)
                {
                    var y = Y(tick / (double)divisions, plot.Height);
                    context.DrawLine(grid, new Point(0, y), new Point(plot.Width, y));
                }
            }

            if (Mode == HistoryChartMode.Heatmap)
                DrawHeatmap(context, pane.Lines[0], plot.Width, plot.Height);
            else
            {
                var fill = !side && (Mode != HistoryChartMode.Overview || pane.Lines.Length <= 2);
                if (fill)
                    foreach (var line in pane.Lines)
                    {
                        var (min, max) = scales[line.Unit];
                        DrawLine(context, line, min, max, plot.Width, plot.Height, fillOnly: true);
                    }
                foreach (var line in pane.Lines)
                {
                    var (min, max) = scales[line.Unit];
                    DrawLine(context, line, min, max, plot.Width, plot.Height);
                }
            }

            DrawSelection(context, SelectedIndex(), plot.Width, plot.Height);
        }

        if (side)
        {
            var name = Label(pane.SideLabel!, Brush(pane.Lines[0].BrushKey), bounds.Height < 14 ? 9 : 11);
            if (bounds.Height >= name.Height)
            {
                var hasRange = bounds.Height >= 32;
                context.DrawText(name, new Point(-name.Width - 7, plot.Height / 2 - (hasRange ? 13 : name.Height / 2)));
                if (hasRange) DrawRightLabel(context, RangeText(pane), labels, -7, plot.Height / 2 + 1, 10);
                else if (pane.Weight > 1) DrawRightLabel(context, RangeText(pane), labels, plot.Width - 4, 0, 10);
            }
        }
        else
        {
            var divisions = plot.Height < 64 ? 2 : 4;
            for (var tick = 0; tick <= divisions; tick++)
            {
                var fraction = tick / (double)divisions;
                var value = axis.Minimum + (axis.Maximum - axis.Minimum) * fraction;
                DrawRightLabel(context, FormatAxis(axis.Unit, value), labels, -6, Y(fraction, plot.Height) - 7, 12);
            }
        }

        if (axis.Unit != ChartUnit.Temperature && scales.TryGetValue(ChartUnit.Temperature, out var temperatures))
        {
            var brush = Brush("MonitorTemperature");
            var divisions = plot.Height < 40 ? 1 : 2;
            for (var tick = 0; tick <= divisions; tick++)
            {
                var fraction = tick / (double)divisions;
                var value = temperatures.Item1 + (temperatures.Item2 - temperatures.Item1) * fraction;
                context.DrawText(Label(FormatAxis(ChartUnit.Temperature, value), brush, 11),
                    new Point(plot.Width + 6, Y(fraction, plot.Height) - 7));
            }
        }

        if (Mode == HistoryChartMode.Overview && scales.TryGetValue(ChartUnit.Throughput, out var network))
            DrawRightLabel(context, $"Network: {ChartAxes.Format(ChartUnit.Throughput, network.Item2)}", labels, plot.Width - 4, 2, 11);

        var showLegend = Mode == HistoryChartMode.Temperatures ||
            (pane.Lines.Length == 2 && FocusResource(Mode) != ChartResource.None);
        if (showLegend && plot.Width >= 175 && plot.Height >= 15)
            DrawSeriesLegend(context, pane.Lines);

        if (plot.Height >= 24 && !pane.Lines.Any(HasReadings))
            context.DrawText(Label("No readings available", labels, 10), new Point(6, plot.Height / 2 - 6));
    }

    private void DrawSeriesLegend(DrawingContext context, Series[] lines)
    {
        var x = 6d;
        foreach (var line in lines)
        {
            var brush = Brush(line.BrushKey);
            var text = Label(line.Label, brush, 10);
            context.DrawLine(new Pen(brush, 1.5, line.Dash), new Point(x, 8), new Point(x + 14, 8));
            context.DrawText(text, new Point(x + 18, 1));
            x += text.Width + 29;
        }
    }

    private void DrawRightLabel(DrawingContext context, string value, IBrush brush, double right, double y, double size)
    {
        var text = Label(value, brush, size);
        context.DrawText(text, new Point(right - text.Width, y));
    }

    private double TimeX(DateTimeOffset timestamp, double width)
    {
        var start = WindowStart ?? _samples[0].Timestamp;
        var end = WindowEnd ?? _samples[^1].Timestamp;
        return end > start ? (timestamp - start) / (end - start) * width : width;
    }

    private int SelectedIndex()
    {
        if (Selected is not { } selected) return -1;
        for (var index = 0; index < _samples.Count; index++)
            if (SampleKey.Of(_samples[index]) == SampleKey.Of(selected)) return index;
        return -1;
    }

    private void DrawSelection(DrawingContext context, int index, double width, double height)
    {
        if (index < 0) return;
        var x = X(index, width);
        context.DrawLine(new Pen(Brush("MonitorText"), 1, DashStyle.Dash), new Point(x, 0), new Point(x, height));
    }

    private void DrawTimeAxis(DrawingContext context, IBrush labels, double left, double width)
    {
        var start = WindowStart ?? _samples[0].Timestamp;
        var end = WindowEnd ?? _samples[^1].Timestamp;
        var step = ChartAxes.TimeTickStep(width);
        for (var tick = 0; tick <= 4; tick += step)
        {
            if (start == end && tick != 4) continue;
            var text = Label(ChartAxes.ResourceTimeLabel(start, end, tick, LiveTimeAxis), labels);
            var x = left + width * tick / 4 - text.Width / 2;
            context.DrawText(text, new Point(Math.Clamp(x, 0, Math.Max(0, Bounds.Width - text.Width)), Bounds.Height - 18));
        }
    }

    private double Maximum(IEnumerable<Series> series, ChartUnit unit)
    {
        if (unit == ChartUnit.Percent) return 100;
        var peak = series.SelectMany(line => _samples.Select(sample => Value(line, sample))).Max() ?? 0;
        return ChartAxes.NiceMaximum(unit, peak);
    }

    private static double? Value(Series series, MonitorSample sample) =>
        !sample.IsGap && series.Read(sample) is { } value && double.IsFinite(value) ? value : null;

    private void DrawHeatmap(DrawingContext context, Series series, double width, double height)
    {
        var brush = Brush(series.BrushKey);
        var maximum = Maximum([series], series.Unit);
        var span = (WindowEnd ?? _samples[^1].Timestamp) - (WindowStart ?? _samples[0].Timestamp);
        var columns = Math.Max(1, (int)Math.Min(width, Math.Ceiling(span.TotalSeconds)));
        var cell = width / columns;
        var readings = new double?[columns];
        for (var index = 0; index < _samples.Count; index++)
        {
            if (Value(series, _samples[index]) is not { } reading) continue;
            var column = Math.Clamp((int)(X(index, width) / cell), 0, columns - 1);
            readings[column] = Math.Max(readings[column] ?? reading, reading);
        }
        for (var column = 0; column < columns; column++)
        {
            if (readings[column] is not { } reading) continue;
            using var opacity = context.PushOpacity(0.08 + 0.075 * Math.Ceiling(12 * Math.Clamp(reading / maximum, 0, 1)));
            context.DrawRectangle(brush, null, new Rect(column * cell, 1, cell, Math.Max(1, height - 2)));
        }
    }

    private void DrawLine(DrawingContext context, Series series, double minimum, double maximum, double width, double height,
        bool fillOnly = false)
    {
        var brush = Brush(series.BrushKey);
        var geometry = new StreamGeometry();
        var area = fillOnly ? new StreamGeometry() : null;
        using (var path = geometry.Open())
        using (var fill = area?.Open())
        {
            Point? previous = null;
            string? device = null;

            void EndSegment(Point last)
            {
                path.EndFigure(false);
                fill?.LineTo(new Point(last.X, height));
                fill?.EndFigure(true);
            }

            for (var i = 0; i < _samples.Count; i++)
            {
                var sample = _samples[i];
                if (Value(series, sample) is not { } reading)
                {
                    if (previous is { } last) EndSegment(last);
                    previous = null;
                    continue;
                }

                var point = new Point(X(i, width), Y((reading - minimum) / (maximum - minimum), height));
                var currentDevice = series.Device?.Invoke(sample);
                var continues = previous is not null && device == currentDevice &&
                    sample.Timestamp - _samples[i - 1].Timestamp <= TimeSpan.FromSeconds(3) &&
                    (!series.PerProcessor || sample.LogicalProcessorPercents?.Count == _samples[i - 1].LogicalProcessorPercents?.Count);
                if (!continues)
                {
                    if (previous is { } last) EndSegment(last);
                    path.BeginFigure(point, false);
                    fill?.BeginFigure(new Point(point.X, height), true);
                    if (!fillOnly) context.DrawEllipse(brush, null, point, 1.25, 1.25);
                }
                else
                {
                    path.LineTo(point);
                }
                fill?.LineTo(point);
                previous = point;
                device = currentDevice;
            }
            if (previous is { } final) EndSegment(final);
        }
        if (area is not null)
        {
            using var opacity = context.PushOpacity(0.08);
            context.DrawGeometry(brush, null, area);
            return;
        }
        var pattern = this.TryFindResource("MonitorSeriesPatterns", ActualThemeVariant, out var enabled) && enabled is true
            ? series.Resource switch
            {
                ChartResource.Memory => DashStyle.Dash,
                ChartResource.Disk => DashStyle.Dot,
                ChartResource.SecondDisk => DashStyle.DashDot,
                ChartResource.Network => DashStyle.DashDotDot,
                ChartResource.Gpu => new DashStyle([5, 2, 1, 2, 1, 3], 0),
                _ => null
            }
            : null;
        context.DrawGeometry(null, new Pen(brush, 1.5, series.Dash ?? pattern), geometry);
    }

    private double X(int index, double width)
    {
        if (WindowStart is { } start && WindowEnd is { } end && end > start)
            return width * Math.Clamp((_samples[index].Timestamp - start) / (end - start), 0, 1);

        var first = _samples[0].MonotonicTimestamp;
        var span = _samples[^1].MonotonicTimestamp - first;
        var fraction = span > 0 ? (_samples[index].MonotonicTimestamp - first) / (double)span :
            _samples.Count == 1 ? 1 : index / (double)(_samples.Count - 1);
        return width * Math.Clamp(fraction, 0, 1);
    }

    private IBrush Brush(string resource) => this.TryFindResource(resource, ActualThemeVariant, out var value) && value is IBrush brush
        ? brush : Brushes.Gray;

    private FormattedText Label(string text, IBrush brush, double size = 12) =>
        ChartAxes.Text(text, brush, ChartAxes.Typeface(this), size);

    private static double Y(double fraction, double height) =>
        height - 1 - Math.Clamp(fraction, 0, 1) * (height - 2);
}
