using System.Net.NetworkInformation;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MonCore.Linux;
using MonCore.Monitoring;

namespace LnxMon;

public partial class MainWindow
{
    private sealed record TrendMetric(string Label, ResourceTrendMetric? Metric, ChartUnit Unit, string Brush);

    private static readonly TrendMetric[] TrendMetrics =
    [
        new("CPU %", ResourceTrendMetric.Cpu, ChartUnit.Percent, "MonitorCpu"),
        new("Memory %", ResourceTrendMetric.MemoryPercent, ChartUnit.Percent, "MonitorMemory"),
        new("Disk 1 activity %", ResourceTrendMetric.PrimaryDiskActive, ChartUnit.Percent, "MonitorDisk"),
        new("Disk 2 activity %", ResourceTrendMetric.SecondaryDiskActive, ChartUnit.Percent, "MonitorSecondDisk"),
        new("Disk 1 latency ms", ResourceTrendMetric.PrimaryDiskLatency, ChartUnit.Latency, "MonitorDisk"),
        new("Disk 2 latency ms", ResourceTrendMetric.SecondaryDiskLatency, ChartUnit.Latency, "MonitorSecondDisk"),
        new("Disk 1 read B/s", ResourceTrendMetric.PrimaryDiskRead, ChartUnit.Throughput, "MonitorDisk"),
        new("Disk 1 write B/s", ResourceTrendMetric.PrimaryDiskWrite, ChartUnit.Throughput, "MonitorDisk"),
        new("Disk 2 read B/s", ResourceTrendMetric.SecondaryDiskRead, ChartUnit.Throughput, "MonitorSecondDisk"),
        new("Disk 2 write B/s", ResourceTrendMetric.SecondaryDiskWrite, ChartUnit.Throughput, "MonitorSecondDisk"),
        new("Receive B/s", ResourceTrendMetric.Receive, ChartUnit.Throughput, "MonitorNetwork"),
        new("Send B/s", ResourceTrendMetric.Send, ChartUnit.Throughput, "MonitorNetwork"),
        new("CPU temperature", ResourceTrendMetric.CpuTemperature, ChartUnit.Temperature, "MonitorTemperature"),
        new("GPU %", ResourceTrendMetric.Gpu, ChartUnit.Percent, "MonitorGpu"),
        new("GPU temperature", ResourceTrendMetric.GpuTemperature, ChartUnit.Temperature, "MonitorTemperature"),
        new("Disk 1 temperature", ResourceTrendMetric.PrimaryDiskTemperature, ChartUnit.Temperature, "MonitorDisk"),
        new("Disk 2 temperature", ResourceTrendMetric.SecondaryDiskTemperature, ChartUnit.Temperature, "MonitorSecondDisk"),
        new("ICMP latency ms", null, ChartUnit.Latency, "MonitorNetwork")
    ];

    private static readonly TimeSpan[] TrendRanges =
        [TimeSpan.FromHours(1), TimeSpan.FromDays(1), TimeSpan.FromDays(7)];
    private ResourceTrendArchive? _trends;
    private ResourceTrendArchive? _backgroundTrends;
    private DateTime? _backgroundCheckpoint;
    private string? _backgroundTrendError;
    private bool _loadingBackgroundTrends;
    private bool BackgroundTrendsSelected => TrendSourceBox.SelectedIndex == 1;
    private ResourceTrendArchive? SelectedTrends => BackgroundTrendsSelected ? _backgroundTrends : _trends;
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
        TrendSourceBox.ItemsSource = new[] { "Desktop session", "Background" };
        TrendSourceBox.SelectedIndex = 0;
        TrendSourceBox.SelectionChanged += async (_, _) =>
        {
            TrendProbeControls.IsVisible = !BackgroundTrendsSelected;
            UpdateTrendMetricLabels();
            RefreshTrendControls();
            await RefreshBackgroundTrendsAsync();
        };
        var refresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        refresh.Tick += async (_, _) => await RefreshBackgroundTrendsAsync();
        refresh.Start();
        Closed += (_, _) => refresh.Stop();
        TrendMetricBox.SelectionChanged += (_, _) => ShowTrends();
        TrendRangeBox.SelectionChanged += (_, _) => ShowTrends();
        HistoryTabs.SelectionChanged += async (_, e) =>
        {
            if (e.Source != HistoryTabs || _historyWindow is null) return;
            if (TrendsVisible)
            {
                ShowTrends();
                await RefreshBackgroundTrendsAsync();
            }
            else if (HistoryTabs.SelectedItem == RecentTab) ShowHistory();
        };
        ProbeButton.Click += async (_, _) => await ToggleProbeAsync();
        ExportTrendButton.Click += async (_, _) => await ExportTrendsAsync();
    }

    private async Task RefreshBackgroundTrendsAsync()
    {
        if (!TrendsVisible || !BackgroundTrendsSelected || _loadingBackgroundTrends || _stopping.IsCancellationRequested) return;
        _loadingBackgroundTrends = true;
        var path = LinuxBackgroundCollection.TrendPath;
        try
        {
            var info = new FileInfo(path);
            DateTime? checkpoint = info.Exists ? info.LastWriteTimeUtc : null;
            if (checkpoint == _backgroundCheckpoint && _backgroundTrendError is null) return;
            var archive = checkpoint is null ? null :
                await Task.Run(() => ResourceTrendArchive.LoadAsync(path, _stopping.Token));
            info.Refresh();
            if (checkpoint != (info.Exists ? info.LastWriteTimeUtc : (DateTime?)null)) return;
            _backgroundTrends = archive;
            _backgroundCheckpoint = checkpoint;
            _backgroundTrendError = null;
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        catch (Exception error) when (IsArchiveFileError(error) || error is System.Text.Json.JsonException)
        {
            _backgroundTrendError = $"Background trends unavailable. {error.Message}";
        }
        finally
        {
            _loadingBackgroundTrends = false;
            if (TrendsVisible && BackgroundTrendsSelected && !_stopping.IsCancellationRequested) ShowTrends();
        }
    }

    private static bool IsTemperatureMetric(ResourceTrendMetric? metric) =>
        metric is ResourceTrendMetric.CpuTemperature or ResourceTrendMetric.GpuTemperature or
            ResourceTrendMetric.PrimaryDiskTemperature or ResourceTrendMetric.SecondaryDiskTemperature;

    private string TrendMetricLabel(TrendMetric metric) =>
        IsTemperatureMetric(metric.Metric) ? $"{metric.Label} {TemperatureDisplay.Symbol(_appearance.Temperature)}" : metric.Label;

    private void UpdateTrendMetricLabels()
    {
        var metrics = BackgroundTrendsSelected ? TrendMetrics[..^1] : TrendMetrics;
        var selected = TrendMetricBox.SelectedIndex;
        TrendMetricBox.ItemsSource = metrics.Select(TrendMetricLabel).ToArray();
        TrendMetricBox.SelectedIndex = selected >= 0 && selected < metrics.Length ? selected : 0;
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
        await RecoverTrendArchiveAsync(_trendArchiveGeneration);
    }

    private async Task RecoverTrendArchiveAsync(int generation)
    {
        try
        {
            var loaded = await ResourceTrendArchive.LoadAsync(_trendPath, _stopping.Token);
            RestoreTrendArchive(loaded, generation);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        catch (Exception ex) when (IsArchiveFileError(ex))
        {
            RestoreTrendArchive(new ResourceTrendArchive(), generation, $"Trend load failed: {ex.Message}");
        }
    }

    private void RestoreTrendArchive(ResourceTrendArchive archive, int generation, string? error = null)
    {
        if (generation != _trendArchiveGeneration) return;
        _trends = archive;
        if (error is not null) _trendError = error;
    }

    private static bool IsArchiveFileError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException;

    private void RecordTrends(MonitorSample sample)
    {
        if (_trends is null) return;
        _trends.Add(AttachPendingProbe(sample));
        var now = Environment.TickCount64;
        if (TrendsVisible && now - _lastTrendRefresh >= 5_000) ShowTrends();
        CheckpointTrends(now);
    }

    private MonitorSample AttachPendingProbe(MonitorSample sample)
    {
        if (_pendingProbe is not { } probe) return sample;
        _pendingProbe = null;
        return sample with { Resources = sample.Resources with { NetworkProbe = probe } };
    }

    private void CheckpointTrends(long now)
    {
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
        catch (Exception ex) when (IsArchiveFileError(ex))
        {
            ReportTrendSaveFailure(ex, generation);
        }
    }

    private void ReportTrendSaveFailure(Exception error, int generation)
    {
        if (generation != _trendArchiveGeneration) return;
        _trendError = $"Trend save failed: {error.Message}";
        if (TrendsVisible) ShowTrends();
    }

    private sealed record TrendRow(string Time, string Average, string Minimum, string Maximum, string Observed, string Detail, bool IsEvent = false);

    private void StepTrendEvent(bool previous)
    {
        var step = previous ? -1 : 1;
        var selected = TrendList.SelectedIndex;
        if (selected < 0 && previous) selected = TrendList.ItemCount;
        if (FindTrendEvent(selected + step, step) is not { } match) return;
        TrendList.SelectedIndex = match.Index;
        TrendList.ScrollIntoView(match.Row);
    }

    private (int Index, TrendRow Row)? FindTrendEvent(int start, int step)
    {
        var count = TrendList.ItemCount;
        for (var index = start; index >= 0 && index < count; index += step)
        {
            if (TrendList.Items[index] is TrendRow { IsEvent: true } row) return (index, row);
        }
        return null;
    }

    private void ShowTrends()
    {
        if (TrendMetricBox.SelectedIndex < 0 || TrendRangeBox.SelectedIndex < 0) return;
        _lastTrendRefresh = Environment.TickCount64;
        var end = DateTimeOffset.UtcNow;
        var duration = TrendRanges[TrendRangeBox.SelectedIndex];
        var buckets = SelectedTrends?.GetBuckets(end, duration) ?? [];
        var metric = TrendMetrics[TrendMetricBox.SelectedIndex];
        var start = end - duration;
        var rows = new List<TrendRow>();
        TrendPlot.Update(BuildTrendSeries(metric, buckets, start, duration, rows), start, end, metric.Unit,
            _appearance.Temperature);
        ShowTrendRows(metric, rows);
    }

    private IReadOnlyList<TrendSeries> BuildTrendSeries(TrendMetric metric, IReadOnlyList<ResourceTrendBucket> buckets,
        DateTimeOffset start, TimeSpan duration, List<TrendRow> rows)
    {
        var points = new List<TrendPoint>();
        var sends = metric.Metric == ResourceTrendMetric.Receive ? new List<TrendPoint>() : null;
        foreach (var bucket in buckets)
        {
            var offset = (bucket.StartUtc - start).TotalSeconds / duration.TotalSeconds;
            var time = bucket.StartUtc.ToLocalTime().ToString("g");
            if (metric.Metric is { } key)
                AddResourceTrends(bucket, key, metric.Unit, offset, time, points, sends, rows);
            else
                AddProbeTrends(bucket, offset, time, points, rows);
        }

        return CreateTrendSeries(metric, points, sends);
    }

    private IReadOnlyList<TrendSeries> CreateTrendSeries(TrendMetric metric, List<TrendPoint> points, List<TrendPoint>? sends)
    {
        if (sends is null)
            return [new TrendSeries(TrendMetricLabel(metric), metric.Brush, points)];
        return [new TrendSeries("Receive", metric.Brush, points),
            new TrendSeries("Send", "MonitorMemory", sends, DashStyle.Dash)];
    }

    private void AddResourceTrends(ResourceTrendBucket bucket, ResourceTrendMetric key, ChartUnit unit, double offset,
        string time, List<TrendPoint> points, List<TrendPoint>? sends, List<TrendRow> rows)
    {
        if (sends is not null && bucket.Values.TryGetValue(ResourceTrendMetric.Send, out var send))
            sends.Add(ToTrendPoint(offset, send));
        if (bucket.Values.TryGetValue(key, out var value))
            AddResourceTrend(offset, time, unit, value, points, rows);
    }

    private void AddResourceTrend(double offset, string time, ChartUnit unit, ResourceTrendValue value,
        List<TrendPoint> points, List<TrendRow> rows)
    {
        points.Add(ToTrendPoint(offset, value));
        if (value.IsBreak)
            rows.Add(new TrendRow(time, "—", "—", "—", "—", value.Break.ToString(), IsEvent: true));
        else if (value.Average is { } average)
            rows.Add(new TrendRow(time, ChartAxes.Format(unit, average, _appearance.Temperature),
                ChartAxes.Format(unit, value.Minimum, _appearance.Temperature),
                ChartAxes.Format(unit, value.Maximum, _appearance.Temperature), $"{value.ObservedSeconds:0.#} s", value.DeviceLabel ?? ""));
    }

    private static void AddProbeTrends(ResourceTrendBucket bucket, double offset, string time,
        List<TrendPoint> points, List<TrendRow> rows)
    {
        if (bucket.NetworkProbes is not { } probes) return;
        foreach (var probe in probes)
        {
            rows.Add(new TrendRow(time,
                FormatProbeLatency(probe.AverageRoundTripMilliseconds, "0.##"),
                "—", FormatProbeLatency(probe.PeakRoundTripMilliseconds), $"{probe.Replies} replies",
                $"{probe.Target} · {probe.Timeouts} timeouts · {probe.Unavailable} unavailable"));
        }
        if (probes.Length == 1)
            points.Add(new TrendPoint(offset, probes[0].AverageRoundTripMilliseconds, probes[0].Target));
    }

    private static string FormatProbeLatency<T>(T? value, string? format = null) where T : struct, IFormattable =>
        value is { } latency ? $"{latency.ToString(format, null)} ms" : "—";

    private void ShowTrendRows(TrendMetric metric, List<TrendRow> rows)
    {
        TrendLegend.Text = metric.Metric is null
            ? "Lines show minute averages for a single probe target."
            : "Lines show minute averages. Shading shows each minute’s minimum and maximum.";
        rows.Reverse();
        TrendList.ItemsSource = rows;
        TrendStatusText.Text = TrendStatus(rows.Count);
    }

    private string? TrendStatus(int rowCount) =>
        Environment.TickCount64 < _trendExportResultUntil ? _trendExportResult :
            BackgroundTrendsSelected ? _backgroundTrendError ?? (rowCount == 0 ? "No observed minutes" :
                $"Checkpoint {_backgroundCheckpoint?.ToLocalTime():g}") :
            _trendError ?? (!_historyPreferences.KeepTrends ? "Resource trends are off in Preferences." :
                rowCount == 0 ? "No observed minutes" : "One-minute observations");

    private static TrendPoint ToTrendPoint(double offset, ResourceTrendValue value) => value.IsBreak
        ? new TrendPoint(offset, null, value.DeviceId)
        : new TrendPoint(offset, value.Average, value.DeviceId, value.Minimum, value.Maximum, value.ObservedSeconds >= 59.5);

    private async Task ExportTrendsAsync()
    {
        if (TrendExportSnapshot() is not { } snapshot) return;
        var path = await PickTrendExportPathAsync(snapshot.Metric);
        if (path is not null) await WriteTrendExportAsync(path, snapshot.Buckets, snapshot.Metric);
    }

    private (IReadOnlyList<ResourceTrendBucket> Buckets, ResourceTrendMetric? Metric)? TrendExportSnapshot()
    {
        if (SelectedTrends is not { } archive || TrendMetricBox.SelectedIndex < 0 || TrendRangeBox.SelectedIndex < 0) return null;
        var metric = TrendMetrics[TrendMetricBox.SelectedIndex].Metric;
        var buckets = archive.GetBuckets(DateTimeOffset.UtcNow, TrendRanges[TrendRangeBox.SelectedIndex]);
        return (buckets, metric);
    }

    private async Task<string?> PickTrendExportPathAsync(ResourceTrendMetric? metric)
    {
        var file = await (_historyWindow ?? this).StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export trend minutes",
            SuggestedFileName = TrendExportFileName(metric),
            DefaultExtension = "csv",
            FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }]
        });
        if (file is null) return null;
        var path = file.TryGetLocalPath();
        if (path is null) SetTrendExportResult("Choose a local file for export.");
        return path;
    }

    private static string TrendExportFileName(ResourceTrendMetric? metric) =>
        $"LnxMon-Trend-{metric?.ToString() ?? "ICMP"}-{DateTime.Now:yyyyMMdd-HHmmss}.csv";

    private async Task WriteTrendExportAsync(string path, IReadOnlyList<ResourceTrendBucket> buckets, ResourceTrendMetric? metric)
    {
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
        if (CanStartProbe() && ProbeTarget() is { } target)
            await RunProbeAsync(target);
    }

    private bool CanStartProbe() => OperatingSystem.IsLinux() && !_stopping.IsCancellationRequested && _historyPreferences.KeepTrends;

    private string? ProbeTarget()
    {
        var target = ProbeTargetBox.Text?.Trim() ?? "";
        if (NetworkProbeReading.IsValidTarget(target)) return target;
        ProbeStatusText.Text = "Enter a valid hostname or IP address.";
        return null;
    }

    private async Task RunProbeAsync(string target)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
        _probe = cancellation;
        MonitorButton.SetLabel(ProbeButton, MonitorIcon.Stop, "Stop probe");
        ProbeTargetBox.IsEnabled = false;
        try { await ObserveProbeAsync(target, cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            _probe = null;
            MonitorButton.SetLabel(ProbeButton, MonitorIcon.Play, "Start probe");
            ProbeTargetBox.IsEnabled = true;
        }
    }

    private async Task ObserveProbeAsync(string target, CancellationToken token)
    {
        using var ping = new Ping();
        while (!token.IsCancellationRequested)
        {
            ProbeStatusText.Text = $"Probing {target}…";
            var reading = await ProbeAsync(ping, target, token);
            _pendingProbe = reading;
            ProbeStatusText.Text = ProbeReadingStatus(target, reading);
            await Task.Delay(TimeSpan.FromSeconds(5), token);
        }
    }

    private static string ProbeReadingStatus(string target, NetworkProbeReading reading) =>
        reading.Outcome == NetworkProbeOutcome.Reply
            ? $"{target} · {reading.RoundTripMilliseconds} ms"
            : $"{target} · {reading.Outcome}";

    private static async Task<NetworkProbeReading> ProbeAsync(Ping ping, string target, CancellationToken token)
    {
        try
        {
            var reply = await ping.SendPingAsync(target, TimeSpan.FromSeconds(2), cancellationToken: token);
            return ProbeReading(target, reply);
        }
        catch (Exception ex) when (IsProbeFailure(ex))
        {
            return new(target, NetworkProbeOutcome.Unavailable, null);
        }
    }

    private static NetworkProbeReading ProbeReading(string target, PingReply reply) => reply.Status switch
    {
        IPStatus.Success => new(target, NetworkProbeOutcome.Reply, reply.RoundtripTime),
        IPStatus.TimedOut => new(target, NetworkProbeOutcome.Timeout, null),
        _ => new(target, NetworkProbeOutcome.Unavailable, null)
    };

    private static bool IsProbeFailure(Exception error) =>
        error is PingException or ArgumentException or PlatformNotSupportedException;
}
