using System.Net.NetworkInformation;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using MonCore.Linux;
using MonCore.Monitoring;

namespace LnxMon;

public partial class MainWindow
{
    private static readonly (string Label, ResourceTrendMetric? Metric)[] TrendMetrics =
    [
        ("CPU %", ResourceTrendMetric.Cpu), ("Memory %", ResourceTrendMetric.MemoryPercent),
        ("Disk 1 activity %", ResourceTrendMetric.PrimaryDiskActive),
        ("Disk 2 activity %", ResourceTrendMetric.SecondaryDiskActive),
        ("Disk 1 latency ms", ResourceTrendMetric.PrimaryDiskLatency),
        ("Disk 2 latency ms", ResourceTrendMetric.SecondaryDiskLatency),
        ("Disk 1 read B/s", ResourceTrendMetric.PrimaryDiskRead),
        ("Disk 1 write B/s", ResourceTrendMetric.PrimaryDiskWrite),
        ("Disk 2 read B/s", ResourceTrendMetric.SecondaryDiskRead),
        ("Disk 2 write B/s", ResourceTrendMetric.SecondaryDiskWrite),
        ("Receive B/s", ResourceTrendMetric.Receive), ("Send B/s", ResourceTrendMetric.Send),
        ("CPU temperature", ResourceTrendMetric.CpuTemperature),
        ("GPU %", ResourceTrendMetric.Gpu),
        ("GPU temperature", ResourceTrendMetric.GpuTemperature),
        ("Disk 1 temperature", ResourceTrendMetric.PrimaryDiskTemperature),
        ("Disk 2 temperature", ResourceTrendMetric.SecondaryDiskTemperature),
        ("ICMP latency ms", null)
    ];

    private static readonly TimeSpan[] TrendRanges =
        [TimeSpan.FromHours(1), TimeSpan.FromDays(1), TimeSpan.FromDays(7)];
    private ResourceTrendArchive? _trends;
    private readonly string _trendPath = LinuxUsageArchiveStore.StatePath("trends.json.gz");
    private Task _trendSaveTask = Task.CompletedTask;
    private long _lastTrendSave = Environment.TickCount64;
    private long _lastTrendRefresh;
    private string? _trendExportResult;
    private long _trendExportResultUntil;
    private string? _trendError;
    private CancellationTokenSource? _probe;
    private NetworkProbeReading? _pendingProbe;

    private void InitializeTrends()
    {
        UpdateTrendMetricLabels();
        TrendRangeBox.ItemsSource = new[] { "Last hour", "Last 24 hours", "Last 7 days" };
        TrendRangeBox.SelectedIndex = 0;
        TrendMetricBox.SelectionChanged += (_, _) => ShowTrends();
        TrendRangeBox.SelectionChanged += (_, _) => ShowTrends();
        HistoryTabs.SelectionChanged += (_, e) =>
        {
            if (e.Source != HistoryTabs || _historyWindow is null) return;
            if (TrendsVisible) ShowTrends();
            else if (HistoryTabs.SelectedItem == RecentTab) ShowHistory();
        };
        ProbeButton.Click += async (_, _) => await ToggleProbeAsync();
        ExportTrendButton.Click += async (_, _) => await ExportTrendsAsync();
    }

    private static bool IsTemperatureMetric(ResourceTrendMetric? metric) =>
        metric is ResourceTrendMetric.CpuTemperature or ResourceTrendMetric.GpuTemperature or
            ResourceTrendMetric.PrimaryDiskTemperature or ResourceTrendMetric.SecondaryDiskTemperature;

    private string TrendMetricLabel((string Label, ResourceTrendMetric? Metric) metric) =>
        IsTemperatureMetric(metric.Metric) ? $"{metric.Label} {TemperatureDisplay.Symbol(_appearance.Temperature)}" : metric.Label;

    private void UpdateTrendMetricLabels()
    {
        var selected = Math.Max(0, TrendMetricBox.SelectedIndex);
        TrendMetricBox.ItemsSource = TrendMetrics.Select(TrendMetricLabel).ToArray();
        TrendMetricBox.SelectedIndex = selected;
    }

    private bool TrendsVisible => _historyWindow is not null && HistoryTabs.SelectedItem == TrendsTab;

    private async Task LoadTrendsAsync()
    {
        RefreshTrendControls();
        if (!_historyPreferences.KeepTrends)
        {
            await ClearTrendArchiveAsync();
            return;
        }
        var generation = _trendArchiveGeneration;
        try
        {
            var loaded = await ResourceTrendArchive.LoadAsync(_trendPath, _stopping.Token);
            if (generation == _trendArchiveGeneration) _trends = loaded;
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if (generation != _trendArchiveGeneration) return;
            _trends = new ResourceTrendArchive();
            _trendError = $"Trend load failed: {ex.Message}";
        }
    }

    private void RecordTrends(MonitorSample sample)
    {
        if (_trends is null) return;
        if (_pendingProbe is { } probe)
        {
            sample = sample with { Resources = sample.Resources with { NetworkProbe = probe } };
            _pendingProbe = null;
        }
        _trends.Add(sample);
        var now = Environment.TickCount64;
        if (TrendsVisible && now - _lastTrendRefresh >= 5_000) ShowTrends();
        if (now - _lastTrendSave < 60_000 || !_trendSaveTask.IsCompleted) return;
        _lastTrendSave = now;
        _ = SaveTrendsAsync();
    }

    private async Task SaveTrendsAsync()
    {
        if (_trends is not null && _session?.HasLiveSample == true)
        {
            var state = _trends.Snapshot();
            if (state.Buckets.Length > 0)
                _trendSaveTask = WriteTrendsAsync(_trendSaveTask, state, _trendArchiveGeneration);
        }
        await _trendSaveTask;
    }

    private async Task WriteTrendsAsync(Task previous, ResourceTrendArchiveState state, int generation)
    {
        try
        {
            await previous;
            if (generation != _trendArchiveGeneration) return;
            await Task.Run(() => ResourceTrendArchive.SaveAsync(_trendPath, state));
            if (generation == _trendArchiveGeneration) _trendError = null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            if (generation != _trendArchiveGeneration) return;
            _trendError = $"Trend save failed: {ex.Message}";
            if (TrendsVisible) ShowTrends();
        }
    }

    private sealed record TrendRow(string Time, string Average, string Minimum, string Maximum, string Observed, string Detail, bool IsEvent = false);

    private void StepTrendEvent(bool previous)
    {
        var count = TrendList.ItemCount;
        var step = previous ? -1 : 1;
        var selected = TrendList.SelectedIndex;
        if (selected < 0 && previous) selected = count;
        for (var index = selected + step; index >= 0 && index < count; index += step)
        {
            if (TrendList.Items[index] is not TrendRow { IsEvent: true } row) continue;
            TrendList.SelectedIndex = index;
            TrendList.ScrollIntoView(row);
            return;
        }
    }

    private void ShowTrends()
    {
        if (TrendMetricBox.SelectedIndex < 0 || TrendRangeBox.SelectedIndex < 0) return;
        _lastTrendRefresh = Environment.TickCount64;
        var end = DateTimeOffset.UtcNow;
        var duration = TrendRanges[TrendRangeBox.SelectedIndex];
        var buckets = _trends?.GetBuckets(end, duration) ?? [];
        var metric = TrendMetrics[TrendMetricBox.SelectedIndex].Metric;
        var unit = metric switch
        {
            ResourceTrendMetric.Cpu or ResourceTrendMetric.MemoryPercent or ResourceTrendMetric.PrimaryDiskActive or
                ResourceTrendMetric.SecondaryDiskActive or ResourceTrendMetric.Gpu => ChartUnit.Percent,
            ResourceTrendMetric.CpuTemperature or ResourceTrendMetric.GpuTemperature or
                ResourceTrendMetric.PrimaryDiskTemperature or ResourceTrendMetric.SecondaryDiskTemperature => ChartUnit.Temperature,
            ResourceTrendMetric.PrimaryDiskLatency or ResourceTrendMetric.SecondaryDiskLatency or null => ChartUnit.Latency,
            _ => ChartUnit.Throughput
        };
        var rows = new List<TrendRow>();
        var points = new List<TrendPoint>();
        var sends = metric == ResourceTrendMetric.Receive ? new List<TrendPoint>() : null;
        var start = end - duration;
        foreach (var bucket in buckets)
        {
            var offset = (bucket.StartUtc - start).TotalSeconds / duration.TotalSeconds;
            var time = bucket.StartUtc.ToLocalTime().ToString("g");
            if (sends is not null && bucket.Values.TryGetValue(ResourceTrendMetric.Send, out var send))
                sends.Add(ToTrendPoint(offset, send));
            if (metric is { } key && bucket.Values.TryGetValue(key, out var value))
            {
                points.Add(ToTrendPoint(offset, value));
                if (value.Average is { } average && !value.IsBreak)
                    rows.Add(new TrendRow(time, ChartAxes.Format(unit, average, _appearance.Temperature),
                        ChartAxes.Format(unit, value.Minimum, _appearance.Temperature),
                        ChartAxes.Format(unit, value.Maximum, _appearance.Temperature), $"{value.ObservedSeconds:0.#} s", value.DeviceLabel ?? ""));
                else if (value.IsBreak) rows.Add(new TrendRow(time, "—", "—", "—", "—", value.Break.ToString(), IsEvent: true));
            }
            else if (metric is null && bucket.NetworkProbes is { } probes)
            {
                foreach (var probe in probes)
                    rows.Add(new TrendRow(time,
                        probe.AverageRoundTripMilliseconds is { } latency ? $"{latency:0.##} ms" : "—",
                        "—", probe.PeakRoundTripMilliseconds is { } peak ? $"{peak} ms" : "—", $"{probe.Replies} replies",
                        $"{probe.Target} · {probe.Timeouts} timeouts · {probe.Unavailable} unavailable"));
                if (probes.Length == 1)
                    points.Add(new TrendPoint(offset, probes[0].AverageRoundTripMilliseconds, probes[0].Target));
            }
        }
        var brush = metric switch
        {
            ResourceTrendMetric.Cpu => "MonitorCpu",
            ResourceTrendMetric.MemoryPercent => "MonitorMemory",
            ResourceTrendMetric.PrimaryDiskActive or ResourceTrendMetric.PrimaryDiskLatency or
                ResourceTrendMetric.PrimaryDiskRead or ResourceTrendMetric.PrimaryDiskWrite or
                ResourceTrendMetric.PrimaryDiskTemperature => "MonitorDisk",
            ResourceTrendMetric.SecondaryDiskActive or ResourceTrendMetric.SecondaryDiskLatency or
                ResourceTrendMetric.SecondaryDiskRead or ResourceTrendMetric.SecondaryDiskWrite or
                ResourceTrendMetric.SecondaryDiskTemperature => "MonitorSecondDisk",
            ResourceTrendMetric.Gpu => "MonitorGpu",
            ResourceTrendMetric.CpuTemperature or ResourceTrendMetric.GpuTemperature => "MonitorTemperature",
            _ => "MonitorNetwork"
        };
        var primary = new TrendSeries(sends is null ? TrendMetricLabel(TrendMetrics[TrendMetricBox.SelectedIndex]) : "Receive", brush, points);
        IReadOnlyList<TrendSeries> series = sends is null ? [primary] :
            [primary, new TrendSeries("Send", "MonitorMemory", sends, DashStyle.Dash)];
        TrendPlot.Update(series, start, end, unit, _appearance.Temperature);
        TrendLegend.Text = metric is null
            ? "Lines show minute averages for a single probe target."
            : "Lines show minute averages. Shading shows each minute’s minimum and maximum.";
        rows.Reverse();
        TrendList.ItemsSource = rows;
        TrendStatusText.Text = Environment.TickCount64 < _trendExportResultUntil ? _trendExportResult :
            _trendError ?? (!_historyPreferences.KeepTrends ? "Resource trends are off in Preferences." :
                rows.Count == 0 ? "No observed minutes" : "One-minute observations");
    }

    private static TrendPoint ToTrendPoint(double offset, ResourceTrendValue value) => value.IsBreak
        ? new TrendPoint(offset, null, value.DeviceId)
        : new TrendPoint(offset, value.Average, value.DeviceId, value.Minimum, value.Maximum, value.ObservedSeconds >= 59.5);

    private async Task ExportTrendsAsync()
    {
        if (_trends is null || TrendMetricBox.SelectedIndex < 0 || TrendRangeBox.SelectedIndex < 0) return;
        var metric = TrendMetrics[TrendMetricBox.SelectedIndex].Metric;
        var buckets = _trends.GetBuckets(DateTimeOffset.UtcNow, TrendRanges[TrendRangeBox.SelectedIndex]);
        var file = await (_historyWindow ?? this).StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export trend minutes",
            SuggestedFileName = $"LnxMon-Trend-{metric?.ToString() ?? "ICMP"}-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            DefaultExtension = "csv",
            FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }]
        });
        if (file is null) return;
        var path = file.TryGetLocalPath();
        if (path is null)
        {
            SetTrendExportResult("Choose a local file for export.");
            return;
        }
        try
        {
            await Task.Run(() => LinuxTrendCsv.Write(path, buckets, metric));
            SetTrendExportResult($"Exported {Path.GetFileName(path)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetTrendExportResult($"Trend export failed: {ex.Message}");
        }
    }

    private void SetTrendExportResult(string result)
    {
        _trendExportResult = result;
        _trendExportResultUntil = Environment.TickCount64 + 8_000;
        TrendStatusText.Text = result;
    }

    private async Task ToggleProbeAsync()
    {
        if (_probe is { } active)
        {
            active.Cancel();
            return;
        }
        if (!OperatingSystem.IsLinux() || _stopping.IsCancellationRequested || !_historyPreferences.KeepTrends) return;
        var target = ProbeTargetBox.Text?.Trim() ?? "";
        if (!NetworkProbeReading.IsValidTarget(target))
        {
            ProbeStatusText.Text = "Enter a valid hostname or IP address.";
            return;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        _probe = cancellation;
        MonitorButton.SetLabel(ProbeButton, MonitorIcon.Stop, "Stop probe");
        ProbeTargetBox.IsEnabled = false;
        try
        {
            using var ping = new Ping();
            while (!cancellation.IsCancellationRequested)
            {
                ProbeStatusText.Text = $"Probing {target}…";
                var reading = await ProbeAsync(ping, target, cancellation.Token);
                _pendingProbe = reading;
                ProbeStatusText.Text = reading.Outcome == NetworkProbeOutcome.Reply
                    ? $"{target} · {reading.RoundTripMilliseconds} ms"
                    : $"{target} · {reading.Outcome}";
                await Task.Delay(TimeSpan.FromSeconds(5), cancellation.Token);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            _probe = null;
            MonitorButton.SetLabel(ProbeButton, MonitorIcon.Play, "Start probe");
            ProbeTargetBox.IsEnabled = true;
        }
    }

    private static async Task<NetworkProbeReading> ProbeAsync(Ping ping, string target, CancellationToken token)
    {
        try
        {
            var reply = await ping.SendPingAsync(target, TimeSpan.FromSeconds(2), cancellationToken: token);
            return reply.Status switch
            {
                IPStatus.Success => new(target, NetworkProbeOutcome.Reply, reply.RoundtripTime),
                IPStatus.TimedOut => new(target, NetworkProbeOutcome.Timeout, null),
                _ => new(target, NetworkProbeOutcome.Unavailable, null)
            };
        }
        catch (Exception ex) when (ex is PingException or ArgumentException or PlatformNotSupportedException)
        {
            return new(target, NetworkProbeOutcome.Unavailable, null);
        }
    }
}
