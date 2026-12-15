using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using MonCore.Monitoring;

namespace LnxMon;

public sealed partial class ResourceHistoryChart
{
    private const string NoSample = "No sample in this interval";
    private readonly record struct ReadingPlot(Rect Bounds, Series? Processor = null);

    private Rect _readingPlot;
    private readonly List<ReadingPlot> _processorReadingPlots = [];
    private Series[] _readingDetails = [];
    private Flyout? _readingFlyout;

    private void ClearReadingPlots()
    {
        _readingPlot = default;
        _processorReadingPlots.Clear();
        _readingDetails = [];
    }

    private ReadingPlot? ReadingPlotAt(Point point)
    {
        if (_readingPlot.Width > 0 && _readingPlot.Contains(point)) return new ReadingPlot(_readingPlot);
        foreach (var plot in _processorReadingPlots)
            if (plot.Bounds.Contains(point)) return plot;
        return null;
    }

    private MonitorSample? SampleAt(double position, Rect plot)
    {
        if (_samples.Count == 0) return null;

        var x = position - plot.X;
        var distance = ReadingHitTolerance(plot.Width);
        MonitorSample? nearest = null;
        for (var index = 0; index < _samples.Count; index++)
        {
            var offset = Math.Abs(X(index, plot.Width) - x);
            if (!IsCloserReading(offset, distance, nearest)) continue;
            nearest = _samples[index];
            distance = offset;
        }
        return nearest;
    }

    private static bool IsCloserReading(double offset, double distance, MonitorSample? nearest) =>
        !(offset > distance || (nearest is not null && offset == distance));

    private double ReadingHitTolerance(double plotWidth)
    {
        var duration = ChartWindowSpan();
        return duration.TotalSeconds > 0 ? plotWidth * 2 / duration.TotalSeconds : plotWidth;
    }

    private void ShowReading(MonitorSample? sample, Series? processor)
    {
        _readingFlyout ??= new Flyout
        {
            Placement = PlacementMode.Pointer,
            OverlayDismissEventPassThrough = true
        };
        _readingFlyout.Hide();
        _readingFlyout.Content = CreateReadingCard(sample, processor);
        _readingFlyout.ShowAt(this);
    }

    internal Control CreateInlineReading(MonitorSample sample)
    {
        var readings = new List<string> { $"Snapshot · {sample.Timestamp.ToLocalTime():G}" };
        if (sample.IsGap)
            readings.Add(NoSample);
        else
            PopulateReadings(sample, null, readings, grid: null);
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        var copy = CreateReadingFooter(readings, canCopy: true, compact: true);
        Grid.SetColumn(copy, 1);
        row.Children.Add(Caption(string.Join("  ·  ", readings.Select(reading => reading.ReplaceLineEndings("  ")))));
        row.Children.Add(copy);
        return row;
    }

    private Control CreateReadingCard(MonitorSample? sample, Series? processor)
    {
        var card = new StackPanel { Spacing = 8, MaxWidth = 340 };
        var report = new List<string>();
        AddReadingHeading(card, report, sample);
        if (sample is null || sample.IsGap)
        {
            card.Children.Add(Caption(NoSample));
            report.Add(NoSample);
        }
        else
        {
            var grid = new UniformGrid { Columns = 2 };
            PopulateReadings(sample, processor, report, grid);
            card.Children.Add(grid);
        }
        card.Children.Add(CreateReadingFooter(report, sample is not null));
        return card;
    }

    private static void AddReadingHeading(StackPanel card, List<string> report, MonitorSample? sample)
    {
        card.Children.Add(new TextBlock
        {
            Text = sample is null ? "Chart readings" : $"Snapshot · {sample.Timestamp.ToLocalTime():T}",
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        if (sample is not null)
        {
            card.Children.Add(Caption(sample.Timestamp.ToLocalTime().ToString("D")));
            report.Add($"LnxMon Snapshot · {sample.Timestamp.ToLocalTime():G}");
        }
    }

    private void PopulateReadings(MonitorSample sample, Series? processor, List<string> report, UniformGrid? grid)
    {
        var resources = sample.Resources;
        AddReading("CPU", Percent(sample.TotalCpuPercent), "MonitorCpu",
            WithTemperature(resources.CpuClockMhz is { } mhz ? MainWindow.CpuSpeed(mhz / 1000) : null,
                resources.CpuTemperature?.Celsius));
        AddReading("Memory", Percent(resources.MemoryPercent), "MonitorMemory",
            resources.UsedMemoryBytes is null && resources.TotalMemoryBytes is null
                ? null : MainWindow.MemorySubtitle(resources));
        var gpuTemperature = resources.GpuThermals.FirstOrDefault()?.TemperatureCelsius;
        AddReading("GPU", Percent(resources.GpuPercent), "MonitorGpu",
            gpuTemperature is { } celsius ? TemperatureDisplay.Format(celsius, TemperatureUnit)
                : string.IsNullOrWhiteSpace(resources.GpuName) ? null : resources.GpuName);
        AddReading(Device("Network", resources.NetworkName), Rate(TotalNetworkRate()), "MonitorNetwork",
            NetworkReadingDetail(resources));
        AddReading(Device("Disk", resources.DiskName), Percent(resources.DiskActivePercent), "MonitorDisk",
            WithTemperature(DiskReadingRate(resources.DiskBytesPerSecond), resources.DiskTemperatureCelsius));
        if (!string.IsNullOrWhiteSpace(resources.SecondaryDiskName))
            AddReading(Device("Disk", resources.SecondaryDiskName), Percent(resources.SecondaryDiskActivePercent),
                "MonitorSecondDisk", WithTemperature(DiskReadingRate(resources.SecondaryDiskBytesPerSecond),
                    resources.SecondaryDiskTemperatureCelsius));
        if (processor is not null) AddSeries(processor);
        var details = grid is null
            ? GetSeries().Where(line => (VisibleResources & line.Resource) != 0 && HasReadingDetail(line))
            : _readingDetails;
        foreach (var detail in details)
        {
            // Observed temperatures are already shown with their resource readings above.
            if (detail.Unit == ChartUnit.Temperature && Value(detail, sample) is not null &&
                (detail.Resource != ChartResource.SecondDisk || !string.IsNullOrWhiteSpace(resources.SecondaryDiskName)))
                continue;
            AddSeries(detail);
        }

        double? TotalNetworkRate() => resources is { ReceiveBytesPerSecond: { } receive, SendBytesPerSecond: { } send }
            ? receive + send : resources.ReceiveBytesPerSecond ?? resources.SendBytesPerSecond;

        void AddSeries(Series series) =>
            AddReading(series.Label,
                Value(series, sample) is { } value ? FormatAxis(series.Unit, value) : "Unavailable",
                series.BrushKey);

        void AddReading(string label, string value, string accent, string? detail = null)
        {
            report.Add(detail is null ? $"{label}: {value}" : $"{label}: {value}{Environment.NewLine}{detail}");
            if (grid is null) return;
            var tile = new StackPanel { Spacing = 2, Margin = new Thickness(0, 0, 12, 6) };
            tile.Children.Add(Caption(label));
            var number = new TextBlock
            {
                Text = value,
                FontSize = value == "Unavailable" ? 13 : 20,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap
            };
            number.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable(accent));
            tile.Children.Add(number);
            if (detail is not null) tile.Children.Add(Caption(detail));
            grid.Children.Add(tile);
        }

    }

    private static bool IsReadingClipboardError(Exception error) =>
        error is InvalidOperationException or IOException or TimeoutException;

    private Control CreateReadingFooter(List<string> report, bool canCopy, bool compact = false)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        var copy = new Button { Content = "Copy Snapshot", IsEnabled = canCopy && clipboard is not null };
        copy.Classes.Add("monitorControl");
        var status = Caption("");
        status.IsVisible = false;
        copy.Click += async (_, _) =>
        {
            if (clipboard is null) return;
            try
            {
                await clipboard.SetTextAsync(string.Join(Environment.NewLine, report));
                status.Text = "Snapshot copied.";
            }
            catch (Exception ex) when (IsReadingClipboardError(ex))
            {
                status.Text = "Could not copy the snapshot.";
            }
            status.IsVisible = true;
        };
        if (compact) return new StackPanel { Spacing = 4, Children = { copy, status } };
        var live = new Button { Content = "Return to live" };
        live.Classes.Add("monitorControl");
        live.Click += (_, _) =>
        {
            _readingFlyout?.Hide();
            LiveRequested?.Invoke();
            Focus();
        };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { copy, live } };
        var footer = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(0, 7, 0, 0),
            Child = new StackPanel { Spacing = 4, Children = { actions, status } }
        };
        footer.Bind(Border.BorderBrushProperty, this.GetResourceObservable("MonitorDivider"));
        return footer;
    }

    private static string NetworkReadingDetail(ResourceSample resources) =>
        $"↓ {Rate(resources.ReceiveBytesPerSecond)}   ↑ {Rate(resources.SendBytesPerSecond)}" +
        (resources.NetworkPercent is { } utilization ? $"\n{Percent(utilization)} of link" : "");

    private string? WithTemperature(string? reading, double? celsius)
    {
        if (celsius is null) return reading;
        var temperature = TemperatureDisplay.Format(celsius, TemperatureUnit);
        return reading is null ? temperature : $"{reading} · {temperature}";
    }

    private static string? DiskReadingRate(double? value) => value is { } rate ? MainWindow.Rate(rate) : null;

    private static TextBlock Caption(string text) => new()
    {
        Text = text, FontSize = 11, TextWrapping = TextWrapping.Wrap
    };

    private static string Percent(double? value) => value is { } number ? $"{number:0.0}%" : "Unavailable";
    private static string Rate(double? value) => value is { } number ? ChartAxes.Format(ChartUnit.Throughput, number) : "Unavailable";
    private static string Device(string label, string name) => string.IsNullOrWhiteSpace(name) ? label : $"{label} ({name})";
}
