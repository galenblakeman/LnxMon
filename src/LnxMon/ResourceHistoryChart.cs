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
    private (double X, bool Continues)[] _processorTimeline = [];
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

    public bool ShowPointerReading { get; set; } = true;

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
        if (TryOpenReadingAt(e.GetPosition(this))) e.Handled = true;
    }

    private bool TryOpenReadingAt(Point point)
    {
        if (ReadingPlotAt(point) is not { } plot) return false;
        var sample = SampleAt(point.X, plot.Bounds);
        if (sample is not null) SnapshotRequested?.Invoke(sample);
        if (ShowPointerReading) ShowReading(sample, plot.Processor);
        return true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || !Focusable) return;
        if (HandleChartKey(e.Key, e.KeyModifiers)) e.Handled = true;
    }

    private bool HandleChartKey(Key key, KeyModifiers modifiers)
    {
        if (modifiers == KeyModifiers.Control) return RequestChartMarker(key);
        if (modifiers != KeyModifiers.None) return false;
        if (key == Key.End)
        {
            LiveRequested?.Invoke();
            return true;
        }
        return RequestChartSample(key);
    }

    private bool RequestChartMarker(Key key)
    {
        if (key is not (Key.Left or Key.Right)) return false;
        MarkerRequested?.Invoke(key == Key.Left);
        return true;
    }

    private bool RequestChartSample(Key key)
    {
        if (_samples.Count == 0 || !ChartNavigationKey(key)) return false;
        var index = ChartNavigationIndex(key);
        SampleRequested?.Invoke(_samples[index]);
        return true;
    }

    private static bool ChartNavigationKey(Key key) => key is Key.Left or Key.Right or Key.Home;

    private int ChartNavigationIndex(Key key)
    {
        if (key == Key.Home) return 0;
        var index = SelectedIndex();
        if (index < 0) index = _samples.Count - 1;
        var step = key == Key.Left ? -1 : 1;
        return Math.Clamp(index + step, 0, _samples.Count - 1);
    }

    private sealed record Series(ChartResource Resource, string Label, string BrushKey, Func<MonitorSample, double?> Read,
        ChartUnit Unit = ChartUnit.Percent, Func<MonitorSample, string>? Device = null,
        IDashStyle? Dash = null, bool PerProcessor = false)
    {
        public string? ReadDevice(MonitorSample sample) => Device?.Invoke(sample);
    }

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

    private static readonly Dictionary<HistoryChartMode, ChartResource> FocusResources = new()
    {
        [HistoryChartMode.FocusCpu] = ChartResource.Cpu,
        [HistoryChartMode.FocusMemory] = ChartResource.Memory,
        [HistoryChartMode.FocusDisk] = ChartResource.Disk,
        [HistoryChartMode.FocusDisk2] = ChartResource.SecondDisk,
        [HistoryChartMode.FocusNetwork] = ChartResource.Network,
        [HistoryChartMode.FocusGpu] = ChartResource.Gpu
    };

    internal static ChartResource FocusResource(HistoryChartMode mode) =>
        FocusResources.GetValueOrDefault(mode, ChartResource.None);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        ClearReadingPlots();
        if (Focusable) context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));
        var height = Bounds.Height - 24;
        if (Bounds.Width < 100 || height < 12 || _samples.Count == 0) return;

        DrawResourceSeries(context, height);
    }

    private void DrawResourceSeries(DrawingContext context, double height)
    {
        var grid = new Pen(Brush("MonitorDivider"), 0.8);
        var labels = Brush("MonitorText");
        var series = GetSeries().Where(line => (VisibleResources & line.Resource) != 0).ToArray();
        if (series.Length == 0 || !series.Any(HasReadings))
        {
            context.DrawText(Label(EmptyChartText(series.Length), labels), new Point(8, 8));
            return;
        }

        if (Mode == HistoryChartMode.LogicalProcessors)
        {
            DrawProcessorGrid(context, series, grid, labels, height);
            DrawTimeAxis(context, labels, 4, Bounds.Width - 8);
            return;
        }

        DrawTimeChart(context, GetPanes(ReadableSeries(series)), grid, labels, height);
    }

    private string EmptyChartText(int seriesCount)
    {
        if (Mode == HistoryChartMode.LogicalProcessors && VisibleResources.HasFlag(ChartResource.Cpu))
            return "Logical processor readings unavailable";
        return seriesCount == 0 ? "No resources selected" : "No readings available";
    }

    private Series[] ReadableSeries(Series[] series) =>
        Mode == HistoryChartMode.Temperatures ? series.Where(HasReadings).ToArray() : series;

    private void DrawTimeChart(DrawingContext context, Pane[] panes, Pen grid, IBrush labels, double height)
    {
        var gutter = LabelGutter(panes, labels);
        var width = Bounds.Width - gutter - RightGutter(panes[0], labels);
        // Short overlays have no clear space above the traces for the rate scale.
        if (SeparateNetworkLegend && panes[0].Lines.Contains(Receive) && HasReadings(Receive))
        {
            var legend = Label(NetworkLegend(Maximum([Receive], ChartUnit.Throughput)), labels, 11);
            width -= legend.Width + 8;
            context.DrawText(legend, new Point(gutter + width + 8, (height - legend.Height) / 2));
        }
        if (width < 60) return;

        StoreReadingPlot(panes, new Rect(gutter, 0, width, height));
        DrawChartPanes(context, panes, new Rect(gutter, 0, width, height), grid, labels);
        DrawChartMarkers(context, gutter, width);
        DrawTimeAxis(context, labels, gutter, width);
    }

    private double RightGutter(Pane pane, IBrush labels)
    {
        var temperature = pane.Lines.FirstOrDefault(line => line.Unit == ChartUnit.Temperature);
        return temperature is not null && pane.Lines.Any(line => line.Unit == ChartUnit.Percent)
            ? Math.Ceiling(Label(FormatAxis(ChartUnit.Temperature, TemperatureRange([temperature]).Maximum), labels).Width + 12)
            : 12;
    }

    private void StoreReadingPlot(Pane[] panes, Rect plot)
    {
        if (!Focusable) return;
        _readingPlot = plot;
        _readingDetails = panes.SelectMany(pane => pane.Lines).Where(HasReadingDetail).ToArray();
    }

    private static bool HasReadingDetail(Series line) =>
        line.Unit is ChartUnit.Temperature or ChartUnit.Latency || IsDiskThroughput(line);

    private static bool IsDiskThroughput(Series line) =>
        line.Unit == ChartUnit.Throughput && line.Label is "Read" or "Write";

    private void DrawChartPanes(DrawingContext context, Pane[] panes, Rect bounds, Pen grid, IBrush labels)
    {
        var focused = FocusResource(Mode) != ChartResource.None && panes.Length > 1;
        if (focused)
        {
            var primaryHeight = Math.Floor(bounds.Height * 0.55);
            var spacing = Math.Min(5, bounds.Height * 0.04);
            DrawPane(context, panes[0], new Rect(bounds.X, bounds.Y, bounds.Width, primaryHeight), grid, labels);
            DrawWeightedPanes(context, panes.AsSpan(1),
                new Rect(bounds.X, bounds.Y + primaryHeight + spacing, bounds.Width, bounds.Height - primaryHeight - spacing),
                grid, labels);
            return;
        }
        DrawWeightedPanes(context, panes, bounds, grid, labels);
    }

    private void DrawWeightedPanes(DrawingContext context, ReadOnlySpan<Pane> panes, Rect bounds, Pen grid, IBrush labels)
    {
        var totalWeight = 0;
        foreach (var pane in panes) totalWeight = checked(totalWeight + pane.Weight);
        var top = bounds.Y;
        foreach (var pane in panes)
        {
            var height = bounds.Height * pane.Weight / totalWeight;
            DrawPane(context, pane, new Rect(bounds.X, top, bounds.Width, height), grid, labels);
            top += height;
        }
    }

    private void DrawChartMarkers(DrawingContext context, double gutter, double width)
    {
        foreach (var marker in Markers)
        {
            if (marker.Timestamp < _samples[0].Timestamp || marker.Timestamp > _samples[^1].Timestamp) continue;
            var x = gutter + TimeX(marker.Timestamp, width);
            context.DrawLine(new Pen(Brush("MonitorTemperature"), 2), new Point(x, 0), new Point(x, 8));
        }
    }

    private Pane[] GetPanes(Series[] series)
    {
        if (Mode is HistoryChartMode.SmallMultiples or HistoryChartMode.Heatmap)
            return series.Select(line => new Pane([line], line.Label)).ToArray();

        var focus = FocusResource(Mode);
        if (focus == ChartResource.None) return [new Pane(series)];

        var panes = new List<Pane> { new(series.Where(line => line.Resource == focus).ToArray()) };
        AddFocusedDiskPanes(panes, focus);
        panes.AddRange(series.Where(line => line.Resource != focus).Select(line => new Pane([line], line.Label)));
        return panes.Where(pane => pane.Lines.Length > 0).ToArray();
    }

    private static void AddFocusedDiskPanes(List<Pane> panes, ChartResource focus)
    {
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
        var plotWidth = tileWidth - 8;
        if (plotWidth >= 4 && _samples.Count > plotWidth)
            PrepareProcessorTimeline(plotWidth);

        for (var index = 0; index < count; index++)
        {
            var tile = new Rect(index % columns * tileWidth, index / columns * tileHeight, tileWidth, tileHeight);
            DrawProcessorTile(context, series[index], tile, grid, labels, sample, selected);
        }
    }

    private void PrepareProcessorTimeline(double width)
    {
        if (_processorTimeline.Length < _samples.Count)
            Array.Resize(ref _processorTimeline, Math.Max(_processorTimeline.Length * 2, _samples.Count));
        _processorTimeline[0] = (X(0, width), false);
        for (var index = 1; index < _samples.Count; index++)
        {
            var current = _samples[index];
            var previous = _samples[index - 1];
            _processorTimeline[index] = (X(index, width),
                current.Timestamp - previous.Timestamp <= TimeSpan.FromSeconds(3) &&
                HasSameProcessorCount(current, previous));
        }
    }

    private void DrawProcessorTile(DrawingContext context, Series line, Rect tile, Pen grid, IBrush labels,
        MonitorSample sample, int selected)
    {
        using var tileClip = context.PushClip(tile);
        context.DrawRectangle(null, grid, tile.Deflate(1));
        var label = Label(line.Label, Brush(line.BrushKey), tile.Height < 35 ? 9 : 11);
        DrawProcessorLabel(context, line, tile, labels, sample, label);
        var top = Math.Min(label.Height + 4, tile.Height * .42);
        var plot = new Rect(tile.X + 4, tile.Y + top, Math.Max(0, tile.Width - 8), Math.Max(0, tile.Height - top - 4));
        if (plot.Width < 4 || plot.Height < 3) return;

        if (Focusable) _processorReadingPlots.Add(new ReadingPlot(plot, line));
        DrawProcessorPlot(context, line, plot, grid, selected);
    }

    private void DrawProcessorLabel(DrawingContext context, Series line, Rect tile, IBrush labels, MonitorSample sample,
        FormattedText label)
    {
        if (tile.Height >= label.Height + 8)
            context.DrawText(label, new Point(tile.X + 5, tile.Y + 2));
        if (tile.Width >= 100 && tile.Height >= 33 && Value(line, sample) is { } reading)
        {
            var value = Label(ChartAxes.Format(ChartUnit.Percent, reading), labels, 10);
            context.DrawText(value, new Point(tile.Right - value.Width - 5, tile.Y + 2));
        }
    }

    private void DrawProcessorPlot(DrawingContext context, Series line, Rect plot, Pen grid, int selected)
    {
        using var translate = context.PushTransform(Matrix.CreateTranslation(plot.X, plot.Y));
        using var clip = context.PushClip(new Rect(plot.Size));
        var middle = Y(.5, plot.Height);
        context.DrawLine(grid, new Point(0, middle), new Point(plot.Width, middle));
        DrawLine(context, line, 0, 100, plot.Width, plot.Height);
        DrawSelection(context, selected, plot.Width, plot.Height);
    }

    private static readonly Series[] NetworkSeries = [Receive with { Label = "Receive" }, Send];

    private static readonly Dictionary<HistoryChartMode, Series[]> FixedSeries = new()
    {
        [HistoryChartMode.Cpu] = [Cpu],
        [HistoryChartMode.Memory] = [Memory],
        [HistoryChartMode.DiskActivity] = [Disk, SecondDisk],
        [HistoryChartMode.DiskThroughput] =
        [
            Disk with { Unit = ChartUnit.Throughput, Read = sample => sample.Resources.DiskBytesPerSecond },
            SecondDisk with { Unit = ChartUnit.Throughput, Read = sample => sample.Resources.SecondaryDiskBytesPerSecond }
        ],
        [HistoryChartMode.DiskLatency] =
        [
            Disk with { Unit = ChartUnit.Latency, Read = sample => sample.Resources.DiskResponseSeconds * 1000 },
            SecondDisk with { Unit = ChartUnit.Latency, Read = sample => sample.Resources.SecondaryDiskResponseSeconds * 1000 }
        ],
        [HistoryChartMode.Network] = NetworkSeries,
        [HistoryChartMode.Temperatures] = Temperatures
    };

    private IEnumerable<Series> GetSeries()
    {
        if (FixedSeries.TryGetValue(Mode, out var series)) return series;
        if (Mode == HistoryChartMode.LogicalProcessors) return LogicalProcessors();
        return FocusedOverview();
    }

    internal string OverviewLegend() => string.Join(" · ", Overview
        .Where(line => (VisibleResources & line.Resource) != 0 && HasReadings(line))
        .Select(line => line.Resource == ChartResource.Network ? "Network receive (separate rate scale)" : $"{line.Label} (%)"));

    private IEnumerable<Series> FocusedOverview()
    {
        var present = Overview.Where(line => line.Resource is not (ChartResource.SecondDisk or ChartResource.Gpu) || HasReadings(line));
        return Mode switch
        {
            HistoryChartMode.FocusNetwork => present.Where(line => line != Receive).Concat(NetworkSeries),
            HistoryChartMode.FocusDisk2 => present.Where(line => line != SecondDisk).Append(SecondDisk),
            HistoryChartMode.FocusCpu => present.Concat(ObservedTemperatures(ChartResource.Cpu)),
            HistoryChartMode.FocusGpu => present.Where(line => line != Gpu).Append(Gpu).Concat(ObservedTemperatures(ChartResource.Gpu)),
            _ => present
        };
    }

    private IEnumerable<Series> ObservedTemperatures(ChartResource resource) =>
        Temperatures.Where(line => line.Resource == resource && HasReadings(line));

    private IEnumerable<Series> LogicalProcessors()
    {
        var count = ProcessorCount(Selected) ?? ProcessorCount(_samples.LastOrDefault(HasProcessorReadings)) ?? 0;
        return Enumerable.Range(0, count).Select(index => Cpu with
        {
            Label = $"CPU {index + 1}", PerProcessor = true,
            Read = sample => ReadLogicalProcessor(sample, index)
        });
    }

    private static int? ProcessorCount(MonitorSample? sample) => sample?.LogicalProcessorPercents?.Count;

    private static bool HasProcessorReadings(MonitorSample sample) => !sample.IsGap && sample.LogicalProcessorPercents is not null;

    private static double? ReadLogicalProcessor(MonitorSample sample, int index) =>
        sample.LogicalProcessorPercents is { } readings && index < readings.Count ? readings[index] : null;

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
        var minimum = double.PositiveInfinity;
        var maximum = double.NegativeInfinity;
        foreach (var line in lines)
        {
            foreach (var sample in _samples)
            {
                if (Value(line, sample) is not { } reading) continue;
                minimum = Math.Min(minimum, reading);
                maximum = Math.Max(maximum, reading);
            }
        }
        return double.IsPositiveInfinity(minimum)
            ? TemperatureDisplay.Bounds(0, 100, TemperatureUnit)
            : TemperatureDisplay.Bounds(minimum, maximum, TemperatureUnit);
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
        var scales = PaneScales(pane, axis);
        using var translation = context.PushTransform(Matrix.CreateTranslation(plot.X, plot.Y));
        using (context.PushClip(new Rect(plot.Size)))
        {
            DrawPaneGrid(context, plot.Size, grid, side);
            DrawPaneSeries(context, pane, plot.Size, side, scales);
            DrawSelection(context, SelectedIndex(), plot.Width, plot.Height);
        }

        DrawPaneLabels(context, pane, bounds, plot, axis, scales, labels);
        DrawPaneAnnotations(context, pane, plot.Size, scales, labels);
    }

    private Dictionary<ChartUnit, (double Minimum, double Maximum)> PaneScales(Pane pane,
        (ChartUnit Unit, double Minimum, double Maximum) axis) =>
        pane.Lines.GroupBy(line => line.Unit).ToDictionary(group => group.Key, group => group.Key switch
        {
            var unit when unit == axis.Unit => (axis.Minimum, axis.Maximum),
            ChartUnit.Temperature => TemperatureRange(group),
            _ => (0d, Maximum(group, group.Key))
        });

    private static int PaneDivisions(double height) => height < 34 ? 1 : height < 64 ? 2 : 4;

    private static void DrawPaneGrid(DrawingContext context, Size size, Pen grid, bool side)
    {
        for (var tick = 0; tick <= 4; tick++)
        {
            var x = size.Width * tick / 4;
            context.DrawLine(grid, new Point(x, 0), new Point(x, size.Height));
        }
        if (side)
        {
            context.DrawLine(grid, new Point(0, 1), new Point(size.Width, 1));
            return;
        }
        var divisions = PaneDivisions(size.Height);
        for (var tick = 0; tick <= divisions; tick++)
        {
            var y = Y(tick / (double)divisions, size.Height);
            context.DrawLine(grid, new Point(0, y), new Point(size.Width, y));
        }
    }

    private void DrawPaneSeries(DrawingContext context, Pane pane, Size size, bool side,
        Dictionary<ChartUnit, (double Minimum, double Maximum)> scales)
    {
        if (Mode == HistoryChartMode.Heatmap)
        {
            DrawHeatmap(context, pane.Lines[0], size.Width, size.Height);
            return;
        }

        if (!side && (Mode != HistoryChartMode.Overview || pane.Lines.Length <= 2))
            DrawPaneLines(context, pane.Lines, size, scales, fillOnly: true);
        DrawPaneLines(context, pane.Lines, size, scales, fillOnly: false);
    }

    private void DrawPaneLines(DrawingContext context, Series[] lines, Size size,
        Dictionary<ChartUnit, (double Minimum, double Maximum)> scales, bool fillOnly)
    {
        foreach (var line in lines)
        {
            var (minimum, maximum) = scales[line.Unit];
            DrawLine(context, line, minimum, maximum, size.Width, size.Height, fillOnly);
        }
    }

    private void DrawPaneLabels(DrawingContext context, Pane pane, Rect bounds, Rect plot,
        (ChartUnit Unit, double Minimum, double Maximum) axis,
        Dictionary<ChartUnit, (double Minimum, double Maximum)> scales, IBrush labels)
    {
        if (pane.SideLabel is { } sideLabel)
            DrawPaneSideLabel(context, pane, sideLabel, bounds.Height, plot.Size, labels);
        else
            DrawPaneAxis(context, plot.Size, axis, labels);

        if (axis.Unit != ChartUnit.Temperature && scales.TryGetValue(ChartUnit.Temperature, out var temperatures))
            DrawTemperatureAxis(context, plot.Size, temperatures);
    }

    private void DrawPaneSideLabel(DrawingContext context, Pane pane, string sideLabel, double boundsHeight, Size plot, IBrush labels)
    {
        var name = Label(sideLabel, Brush(pane.Lines[0].BrushKey), boundsHeight < 14 ? 9 : 11);
        if (boundsHeight < name.Height) return;

        var hasRange = boundsHeight >= 32;
        context.DrawText(name, new Point(-name.Width - 7, plot.Height / 2 - (hasRange ? 13 : name.Height / 2)));
        DrawPaneSideRange(context, pane, plot, labels, hasRange);
    }

    private void DrawPaneSideRange(DrawingContext context, Pane pane, Size plot, IBrush labels, bool hasRange)
    {
        if (hasRange) DrawRightLabel(context, RangeText(pane), labels, -7, plot.Height / 2 + 1, 10);
        else if (pane.Weight > 1) DrawRightLabel(context, RangeText(pane), labels, plot.Width - 4, 0, 10);
    }

    private void DrawPaneAxis(DrawingContext context, Size plot,
        (ChartUnit Unit, double Minimum, double Maximum) axis, IBrush labels)
    {
        var divisions = PaneDivisions(plot.Height);
        for (var tick = 0; tick <= divisions; tick++)
        {
            var fraction = tick / (double)divisions;
            var value = axis.Minimum + (axis.Maximum - axis.Minimum) * fraction;
            DrawRightLabel(context, FormatAxis(axis.Unit, value), labels, -6, Y(fraction, plot.Height) - 7, 12);
        }
    }

    private void DrawTemperatureAxis(DrawingContext context, Size plot, (double Minimum, double Maximum) temperatures)
    {
        var brush = Brush("MonitorTemperature");
        var divisions = plot.Height < 40 ? 1 : 2;
        for (var tick = 0; tick <= divisions; tick++)
        {
            var fraction = tick / (double)divisions;
            var value = temperatures.Minimum + (temperatures.Maximum - temperatures.Minimum) * fraction;
            context.DrawText(Label(FormatAxis(ChartUnit.Temperature, value), brush, 11),
                new Point(plot.Width + 6, Y(fraction, plot.Height) - 7));
        }
    }

    private void DrawPaneAnnotations(DrawingContext context, Pane pane, Size plot,
        Dictionary<ChartUnit, (double Minimum, double Maximum)> scales, IBrush labels)
    {
        DrawOverviewNetworkLegend(context, plot, scales, labels);
        if (ShowPaneLegend(pane, plot))
            DrawSeriesLegend(context, pane.Lines);

        if (plot.Height >= 24 && !pane.Lines.Any(HasReadings))
            context.DrawText(Label("No readings available", labels, 10), new Point(6, plot.Height / 2 - 6));
    }

    private bool SeparateNetworkLegend => Mode == HistoryChartMode.Overview && Bounds.Height < 74 && Bounds.Width >= 360;

    private static string NetworkLegend(double maximum) =>
        $"Network max: {ChartAxes.Format(ChartUnit.Throughput, maximum)}";

    private void DrawOverviewNetworkLegend(DrawingContext context, Size plot,
        Dictionary<ChartUnit, (double Minimum, double Maximum)> scales, IBrush labels)
    {
        if (!SeparateNetworkLegend && Mode == HistoryChartMode.Overview && scales.TryGetValue(ChartUnit.Throughput, out var network) && HasReadings(Receive))
            DrawRightLabel(context, NetworkLegend(network.Maximum), labels, plot.Width - 4, 2, 11);
    }

    private bool ShowPaneLegend(Pane pane, Size plot) =>
        plot.Width >= 175 && plot.Height >= 15 && HasPaneLegend(pane);

    private bool HasPaneLegend(Pane pane) => Mode == HistoryChartMode.Temperatures ||
        (pane.Lines.Length == 2 && FocusResource(Mode) != ChartResource.None);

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
        var firstTick = start == end ? 4 : 0;
        for (var tick = firstTick; tick <= 4; tick += step)
        {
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
        var span = ChartWindowSpan();
        var columns = Math.Max(1, (int)Math.Min(width, Math.Ceiling(span.TotalSeconds)));
        var cell = width / columns;
        var readings = BinHeatmapReadings(series, width, cell, columns);
        for (var column = 0; column < columns; column++)
        {
            if (readings[column] is not { } reading) continue;
            using var opacity = context.PushOpacity(0.08 + 0.075 * Math.Ceiling(12 * Math.Clamp(reading / maximum, 0, 1)));
            context.DrawRectangle(brush, null, new Rect(column * cell, 1, cell, Math.Max(1, height - 2)));
        }
    }

    private TimeSpan ChartWindowSpan() =>
        (WindowEnd ?? _samples[^1].Timestamp) - (WindowStart ?? _samples[0].Timestamp);

    private double?[] BinHeatmapReadings(Series series, double width, double cell, int columns)
    {
        var readings = new double?[columns];
        for (var index = 0; index < _samples.Count; index++)
        {
            if (Value(series, _samples[index]) is not { } reading) continue;
            var column = Math.Clamp((int)(X(index, width) / cell), 0, columns - 1);
            readings[column] = Math.Max(readings[column] ?? reading, reading);
        }
        return readings;
    }

    private void DrawLine(DrawingContext context, Series series, double minimum, double maximum, double width, double height,
        bool fillOnly = false)
    {
        var brush = Brush(series.BrushKey);
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
            TraceSeries(context, series, new Size(width, height), minimum, maximum, brush, path, fillOnly);

        if (fillOnly)
        {
            using var opacity = context.PushOpacity(0.08);
            context.DrawGeometry(brush, null, geometry);
            return;
        }
        var pattern = SeriesPattern(series.Resource);
        context.DrawGeometry(null, new Pen(brush, 1.5, series.Dash ?? pattern), geometry);
    }

    private static readonly Dictionary<ChartResource, IDashStyle> SeriesPatterns = new()
    {
        [ChartResource.Memory] = DashStyle.Dash,
        [ChartResource.Disk] = DashStyle.Dot,
        [ChartResource.SecondDisk] = DashStyle.DashDot,
        [ChartResource.Network] = DashStyle.DashDotDot,
        [ChartResource.Gpu] = new DashStyle([5, 2, 1, 2, 1, 3], 0)
    };

    private IDashStyle? SeriesPattern(ChartResource resource) =>
        this.TryFindResource("MonitorSeriesPatterns", ActualThemeVariant, out var enabled) && enabled is true
            ? SeriesPatterns.GetValueOrDefault(resource) : null;

    private void TraceSeries(DrawingContext context, Series series, Size plot, double minimum, double maximum,
        IBrush brush, StreamGeometryContext path, bool fillOnly)
    {
        Point? previous = null;
        string? device = null;
        var column = new ProcessorColumn();
        var reduce = series.PerProcessor && _samples.Count > plot.Width;
        for (var i = 0; i < _samples.Count; i++)
        {
            var sample = _samples[i];
            if (Value(series, sample) is not { } reading)
            {
                EndSegment();
                previous = null;
                continue;
            }

            var x = reduce ? _processorTimeline[i].X : X(i, plot.Width);
            var point = new Point(x, Y((reading - minimum) / (maximum - minimum), plot.Height));
            var currentDevice = reduce ? null : series.ReadDevice(sample);
            var continues = reduce ? previous is not null && _processorTimeline[i].Continues
                : ContinuesSeries(series, i, previous, device, currentDevice);
            if (!continues)
            {
                EndSegment();
                path.BeginFigure(fillOnly ? new Point(point.X, plot.Height) : point, fillOnly);
                if (!fillOnly) context.DrawEllipse(brush, null, point, 1.25, 1.25);
                else path.LineTo(point);
            }
            else if (reduce) column.Add(path, point);
            else path.LineTo(point);
            previous = point;
            device = currentDevice;
        }
        EndSegment();

        void EndSegment()
        {
            if (previous is not { } last) return;
            column.Flush(path);
            if (fillOnly) path.LineTo(new Point(last.X, plot.Height));
            path.EndFigure(fillOnly);
        }
    }

    // Keep each column's endpoints and extrema in sample order, within one continuous segment.
    private struct ProcessorColumn
    {
        private Point _first, _last, _low, _high;
        private int _count, _lowIndex, _highIndex;

        public void Add(StreamGeometryContext path, Point point)
        {
            if (_count > 0 && (int)_last.X != (int)point.X) Flush(path);
            if (_count == 0)
            {
                _first = _low = _high = point;
                _lowIndex = _highIndex = 0;
            }
            if (point.Y < _low.Y)
            {
                _low = point;
                _lowIndex = _count;
            }
            if (point.Y > _high.Y)
            {
                _high = point;
                _highIndex = _count;
            }
            _last = point;
            _count++;
        }

        public void Flush(StreamGeometryContext path)
        {
            if (_count == 0) return;
            path.LineTo(_first);
            if (_lowIndex < _highIndex)
            {
                WriteInterior(path, _low, _lowIndex);
                WriteInterior(path, _high, _highIndex);
            }
            else
            {
                WriteInterior(path, _high, _highIndex);
                WriteInterior(path, _low, _lowIndex);
            }
            if (_count > 1) path.LineTo(_last);
            _count = 0;
        }

        private readonly void WriteInterior(StreamGeometryContext path, Point point, int index)
        {
            if (index > 0 && index < _count - 1) path.LineTo(point);
        }
    }

    private bool ContinuesSeries(Series series, int index, Point? previousPoint, string? previousDevice, string? currentDevice)
    {
        if (previousPoint is null) return false;
        var sample = _samples[index];
        var previous = _samples[index - 1];
        return previousDevice == currentDevice && sample.Timestamp - previous.Timestamp <= TimeSpan.FromSeconds(3) &&
            (!series.PerProcessor || HasSameProcessorCount(sample, previous));
    }

    private static bool HasSameProcessorCount(MonitorSample sample, MonitorSample previous) =>
        sample.LogicalProcessorPercents?.Count == previous.LogicalProcessorPercents?.Count;

    private double X(int index, double width)
    {
        if (WindowStart is { } start && WindowEnd is { } end && end > start)
            return width * Math.Clamp((_samples[index].Timestamp - start) / (end - start), 0, 1);

        return width * Math.Clamp(SampleOrderFraction(index), 0, 1);
    }

    private double SampleOrderFraction(int index)
    {
        var first = _samples[0].MonotonicTimestamp;
        var span = _samples[^1].MonotonicTimestamp - first;
        if (span > 0) return (_samples[index].MonotonicTimestamp - first) / (double)span;
        return _samples.Count == 1 ? 1 : index / (double)(_samples.Count - 1);
    }

    private IBrush Brush(string resource) => this.TryFindResource(resource, ActualThemeVariant, out var value) && value is IBrush brush
        ? brush : Brushes.Gray;

    private FormattedText Label(string text, IBrush brush, double size = 12) =>
        ChartAxes.Text(text, brush, ChartAxes.Typeface(this), size);

    private static double Y(double fraction, double height) =>
        height - 1 - Math.Clamp(fraction, 0, 1) * (height - 2);
}
