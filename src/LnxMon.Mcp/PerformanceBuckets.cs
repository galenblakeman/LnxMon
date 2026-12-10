using MonCore.Linux;
using MonCore.Monitoring;

internal static class PerformanceBuckets
{
    private static readonly (string Name, Func<MonitorSample, LinuxProcessReading?, double?> Read,
        Func<MonitorSample, string?>? Target)[] Metrics =
    [
        ("cpuPercent", (s, _) => s.TotalCpuPercent, null),
        ("memoryPercent", (s, _) => s.Resources.MemoryPercent, null),
        ("usedMemoryBytes", (s, _) => s.Resources.UsedMemoryBytes, null),
        ("diskActivePercent", (s, _) => s.Resources.DiskActivePercent, s => s.Resources.DiskName),
        ("diskReadBytesPerSecond", (s, _) => s.Resources.DiskReadBytesPerSecond, s => s.Resources.DiskName),
        ("diskWriteBytesPerSecond", (s, _) => s.Resources.DiskWriteBytesPerSecond, s => s.Resources.DiskName),
        ("diskResponseSeconds", (s, _) => s.Resources.DiskResponseSeconds, s => s.Resources.DiskName),
        ("secondaryDiskActivePercent", (s, _) => s.Resources.SecondaryDiskActivePercent, s => s.Resources.SecondaryDiskName),
        ("secondaryDiskReadBytesPerSecond", (s, _) => s.Resources.SecondaryDiskReadBytesPerSecond, s => s.Resources.SecondaryDiskName),
        ("secondaryDiskWriteBytesPerSecond", (s, _) => s.Resources.SecondaryDiskWriteBytesPerSecond, s => s.Resources.SecondaryDiskName),
        ("secondaryDiskResponseSeconds", (s, _) => s.Resources.SecondaryDiskResponseSeconds, s => s.Resources.SecondaryDiskName),
        ("receiveBytesPerSecond", (s, _) => s.Resources.ReceiveBytesPerSecond, s => s.Resources.NetworkId),
        ("sendBytesPerSecond", (s, _) => s.Resources.SendBytesPerSecond, s => s.Resources.NetworkId),
        ("gpuPercent", (s, _) => s.Resources.GpuPercent, s => s.Resources.GpuId),
        ("processCpuPercent", (_, p) => p?.CpuPercent, null),
        ("processResidentBytes", (_, p) => p?.ResidentBytes, null),
        ("processIoBytesPerSecond", (_, p) => p?.IoBytesPerSecond, null),
        ("processGpuPercent", (s, p) => p?.GpuPercent, s => s.Resources.GpuId),
        ("processThreads", (_, p) => p?.ThreadCount, null),
        ("processHandles", (_, p) => p?.HandleCount, null)
    ];

    public static object Report(LinuxLiveWindow window, int duration, int interval, int? pid, long? token, string? domain)
    {
        var first = window.Samples[0];
        var baseline = pid is { } id ? LinuxLiveReports.FindProcess(first, id, token, domain) : null;
        var points = window.Samples.Skip(1).Select(sample => new Point(sample,
            baseline is null ? null : LinuxLiveReports.FindProcess(sample, baseline.Pid, baseline.StartToken, baseline.Domain)))
            .ToArray();
        var status = pid is null ? "ok" : baseline is not null ? "ok" :
            token is not null && first.Processes.Any(process => process.ProcessId == pid)
                ? "identityMismatch" : "notObserved";
        var previous = first;
        var buckets = new List<object>();
        foreach (var bucket in points.Chunk(interval))
        {
            var last = bucket[^1];
            var elapsed = (last.Sample.MonotonicTimestamp - previous.MonotonicTimestamp) /
                (double)System.Diagnostics.Stopwatch.Frequency;
            buckets.Add(new
            {
                System = LinuxLiveReports.Resources(last.Sample),
                last.Process,
                StartUtc = previous.Timestamp,
                EndUtc = last.Sample.Timestamp,
                Metrics = Summarize(bucket, elapsed)
            });
            previous = last.Sample;
        }

        return new
        {
            StartedAt = first.Timestamp, EndedAt = window.Latest.Timestamp,
            Status = status,
            InitialTargets = Targets(first),
            FinalTargets = Targets(window.Latest),
            TargetsChanged = window.Samples.Select(TargetIds).Distinct().Skip(1).Any(),
            RequestedSeconds = duration, OutputIntervalSeconds = interval,
            ObservedSeconds = points.Where(point => point.Valid).Sum(point => point.Sample.IntervalSeconds),
            Error = window.Error?.ToString(),
            Summary = Summarize(points, duration),
            Samples = buckets
        };
    }

    private static (string Disk, string SecondaryDisk, string Network, string Gpu) TargetIds(MonitorSample sample) =>
        (sample.Resources.DiskName, sample.Resources.SecondaryDiskName, sample.Resources.NetworkId, sample.Resources.GpuId);

    private static object Targets(MonitorSample sample)
    {
        var (disk, secondaryDisk, network, gpu) = TargetIds(sample);
        return new { Disk = disk, SecondaryDisk = secondaryDisk, Network = network, Gpu = gpu };
    }

    private static Dictionary<string, MetricSummary> Summarize(Point[] points, double seconds) =>
        Metrics.ToDictionary(metric => metric.Name, metric =>
        {
            var readings = points.Where(point => point.Valid)
                .Select(point => (Value: metric.Read(point.Sample, point.Process),
                    Seconds: point.Sample.IntervalSeconds, Target: metric.Target?.Invoke(point.Sample)))
                .Where(reading => reading.Value is { } value && double.IsFinite(value)).ToArray();
            var observed = readings.Sum(reading => reading.Seconds);
            var targetsChanged = metric.Target is not null &&
                readings.Select(reading => reading.Target).Distinct(StringComparer.Ordinal).Skip(1).Any();
            return new MetricSummary(readings.Min(reading => reading.Value),
                observed > 0 && !targetsChanged ? readings.Sum(reading => reading.Value!.Value * reading.Seconds) / observed : null,
                readings.Max(reading => reading.Value), readings.Length, observed,
                seconds > 0 ? Math.Min(1, observed / seconds) : 0, targetsChanged);
        });

    private sealed record Point(MonitorSample Sample, LinuxProcessReading? Process)
    {
        public bool Valid => !Sample.IsGap && double.IsFinite(Sample.IntervalSeconds) && Sample.IntervalSeconds > 0;
    }

    private sealed record MetricSummary(double? Minimum, double? Average, double? Maximum,
        int ValidCount, double ObservedSeconds, double Coverage, bool TargetsChanged);
}
