using System.Net.NetworkInformation;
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
        ("CPU temperature °C", ResourceTrendMetric.CpuTemperature),
        ("GPU %", ResourceTrendMetric.Gpu),
        ("GPU temperature °C", ResourceTrendMetric.GpuTemperature),
        ("ICMP latency ms", null)
    ];

    private static readonly TimeSpan[] TrendRanges =
        [TimeSpan.FromHours(1), TimeSpan.FromDays(1), TimeSpan.FromDays(7)];
    private ResourceTrendArchive? _trends;
    private readonly string _trendPath = LinuxUsageArchiveStore.StatePath("trends.json.gz");
    private Task _trendSaveTask = Task.CompletedTask;
    private long _lastTrendSave = Environment.TickCount64;
    private long _lastTrendRefresh;
    private string? _trendError;
    private CancellationTokenSource? _probe;
    private NetworkProbeReading? _pendingProbe;

    private void InitializeTrends()
    {
        TrendMetricBox.ItemsSource = TrendMetrics.Select(metric => metric.Label).ToArray();
        TrendMetricBox.SelectedIndex = 0;
        TrendRangeBox.ItemsSource = new[] { "Last hour", "Last 24 hours", "Last 7 days" };
        TrendRangeBox.SelectedIndex = 0;
        TrendMetricBox.SelectionChanged += (_, _) => ShowTrends();
        TrendRangeBox.SelectionChanged += (_, _) => ShowTrends();
        MainTabs.SelectionChanged += (_, e) =>
        {
            if (e.Source == MainTabs && MainTabs.SelectedItem == TrendsTab) ShowTrends();
        };
        ProbeButton.Click += async (_, _) => await ToggleProbeAsync();
    }

    private async Task LoadTrendsAsync()
    {
        try
        {
            _trends = await ResourceTrendArchive.LoadAsync(_trendPath, _stopping.Token);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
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
        if (MainTabs.SelectedItem == TrendsTab && now - _lastTrendRefresh >= 5_000) ShowTrends();
        if (now - _lastTrendSave < 60_000 || !_trendSaveTask.IsCompleted) return;
        _lastTrendSave = now;
        _ = SaveTrendsAsync();
    }

    private async Task SaveTrendsAsync()
    {
        if (_trends is null || _session?.HasLiveSample != true) return;
        var state = _trends.Snapshot();
        await _trendSaveTask;
        _trendSaveTask = WriteTrendsAsync(state);
        await _trendSaveTask;
    }

    private async Task WriteTrendsAsync(ResourceTrendArchiveState state)
    {
        try
        {
            await Task.Run(() => ResourceTrendArchive.SaveAsync(_trendPath, state));
            _trendError = null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            _trendError = $"Trend save failed: {ex.Message}";
            if (MainTabs.SelectedItem == TrendsTab) ShowTrends();
        }
    }

    private void ShowTrends()
    {
        if (_trends is null || TrendMetricBox.SelectedIndex < 0 || TrendRangeBox.SelectedIndex < 0) return;
        _lastTrendRefresh = Environment.TickCount64;
        var end = DateTimeOffset.UtcNow;
        var duration = TrendRanges[TrendRangeBox.SelectedIndex];
        var buckets = _trends.GetBuckets(end, duration);
        var metric = TrendMetrics[TrendMetricBox.SelectedIndex].Metric;
        var rows = new List<string>();
        var points = new List<TrendPoint>();
        var start = end - duration;
        foreach (var bucket in buckets)
        {
            var offset = (bucket.StartUtc - start).TotalSeconds / duration.TotalSeconds;
            var time = bucket.StartUtc.ToLocalTime();
            if (metric is { } key && bucket.Values.TryGetValue(key, out var value))
            {
                points.Add(new TrendPoint(offset, value.IsBreak ? null : value.Average, value.DeviceId));
                if (value.Average is { } average && !value.IsBreak)
                    rows.Add($"{time:g}   Avg {average:0.##}   Min {value.Minimum:0.##}   Max {value.Maximum:0.##}   {value.ObservedSeconds:0.#} s   {value.DeviceLabel}");
                else if (value.IsBreak) rows.Add($"{time:g}   {value.Break}");
            }
            else if (metric is null && bucket.NetworkProbes is { } probes)
            {
                foreach (var probe in probes)
                    rows.Add($"{time:g}   {probe.Target}   avg {probe.AverageRoundTripMilliseconds:0.##} ms   " +
                             $"{probe.Replies} replies · {probe.Timeouts} timeouts · {probe.Unavailable} unavailable");
                if (probes.Length == 1)
                    points.Add(new TrendPoint(offset, probes[0].AverageRoundTripMilliseconds, probes[0].Target));
            }
        }
        TrendPlot.Update(points, 60 / duration.TotalSeconds);
        rows.Reverse();
        TrendList.ItemsSource = rows;
        TrendStatusText.Text = _trendError ?? (rows.Count == 0 ? "No observed minutes" : "One-minute observations");
    }

    private async Task ToggleProbeAsync()
    {
        if (_probe is { } active)
        {
            active.Cancel();
            return;
        }
        if (!OperatingSystem.IsLinux() || _stopping.IsCancellationRequested) return;
        var target = ProbeTargetBox.Text?.Trim() ?? "";
        if (!NetworkProbeReading.IsValidTarget(target))
        {
            ProbeStatusText.Text = "Enter a valid hostname or IP address.";
            return;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        _probe = cancellation;
        ProbeButton.Content = "Stop probe";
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
            ProbeButton.Content = "Start probe";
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
