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
        var duration = (WindowEnd ?? _samples[^1].Timestamp) - (WindowStart ?? _samples[0].Timestamp);
        var distance = duration.TotalSeconds > 0
            ? plot.Width * 2 / duration.TotalSeconds
            : plot.Width;
        MonitorSample? nearest = null;
        for (var index = 0; index < _samples.Count; index++)
        {
            var offset = Math.Abs(X(index, plot.Width) - x);
            if (offset > distance || (nearest is not null && offset == distance)) continue;
            nearest = _samples[index];
            distance = offset;
        }
        return nearest;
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

    private Control CreateReadingCard(MonitorSample? sample, Series? processor)
    {
        var card = new StackPanel { Spacing = 8, MaxWidth = 340 };
        var report = new List<string>();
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

        if (sample is null || sample.IsGap)
        {
            card.Children.Add(Caption(NoSample));
            report.Add(NoSample);
            AddActions();
            return card;
        }

        var resources = sample.Resources;
        var readings = new UniformGrid { Columns = 2 };
        card.Children.Add(readings);
        AddReading("CPU", Percent(sample.TotalCpuPercent), "MonitorCpu");
        AddReading("Memory", Percent(resources.MemoryPercent), "MonitorMemory");
        AddReading("GPU", Percent(resources.GpuPercent), "MonitorGpu");
        AddReading(Device("Network", resources.NetworkName), Rate(TotalNetworkRate()), "MonitorNetwork",
            $"↓ {Rate(resources.ReceiveBytesPerSecond)}   ↑ {Rate(resources.SendBytesPerSecond)}" +
            (resources.NetworkPercent is { } utilization ? $"\n{Percent(utilization)} of link" : ""));
        AddReading(Device("Disk", resources.DiskName), Percent(resources.DiskActivePercent), "MonitorDisk",
            resources.DiskBytesPerSecond is { } diskRate ? Rate(diskRate) : null);
        if (!string.IsNullOrWhiteSpace(resources.SecondaryDiskName))
            AddReading(Device("Disk", resources.SecondaryDiskName), Percent(resources.SecondaryDiskActivePercent),
                "MonitorSecondDisk", resources.SecondaryDiskBytesPerSecond is { } secondDiskRate ? Rate(secondDiskRate) : null);
        if (processor is not null) AddSeries(processor);
        foreach (var detail in _readingDetails) AddSeries(detail);
        AddActions();
        return card;

        void AddActions()
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            var copy = new Button { Content = "Copy Snapshot", IsEnabled = sample is not null && clipboard is not null };
            copy.Classes.Add("monitorControl");
            var live = new Button { Content = "Return to live" };
            live.Classes.Add("monitorControl");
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
                catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException)
                {
                    status.Text = "Could not copy the snapshot.";
                }
                status.IsVisible = true;
            };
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
            card.Children.Add(footer);
        }

        double? TotalNetworkRate() => resources is { ReceiveBytesPerSecond: { } receive, SendBytesPerSecond: { } send }
            ? receive + send : resources.ReceiveBytesPerSecond ?? resources.SendBytesPerSecond;

        void AddSeries(Series series) =>
            AddReading(series.Label,
                Value(series, sample) is { } value ? FormatAxis(series.Unit, value) : "Unavailable",
                series.BrushKey);

        void AddReading(string label, string value, string accent, string? detail = null)
        {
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
            readings.Children.Add(tile);
            report.Add(detail is null ? $"{label}: {value}" : $"{label}: {value}{Environment.NewLine}{detail}");
        }

        static TextBlock Caption(string text) => new()
        {
            Text = text, FontSize = 11, TextWrapping = TextWrapping.Wrap
        };

        static string Percent(double? value) => value is { } number ? $"{number:0.0}%" : "Unavailable";
        static string Rate(double? value) => value is { } number ? ChartAxes.Format(ChartUnit.Throughput, number) : "Unavailable";
        static string Device(string label, string name) => string.IsNullOrWhiteSpace(name) ? label : $"{label} ({name})";
    }
}
