using MonCore.Monitoring;

namespace MonCore.Linux;

public static class LinuxDiagnosis
{
    private sealed record Metric(string Name, string Unit, double Threshold, Func<MonitorSample, double?> Read,
        Func<ProcessUsage, double?>? ProcessReading = null);

    private static readonly Metric[] Metrics =
    [
        new("cpu", "percent", 85, sample => sample.TotalCpuPercent, process => process.ObservedCpuPercent),
        new("memory", "percent", 90, sample => sample.Resources.MemoryPercent, process => process.WorkingSetBytes),
        new("primaryDiskLatency", "milliseconds", 50, sample => sample.Resources.DiskResponseSeconds * 1000),
        new("secondaryDiskLatency", "milliseconds", 50, sample => sample.Resources.SecondaryDiskResponseSeconds * 1000),
        new("gpu", "percent", 95, sample => sample.Resources.GpuPercent, process => process.GpuPercent)
    ];

    public static async Task<object> SlowdownAsync(DateTimeOffset? incidentUtc, string? incidentPath,
        bool includeNames, CancellationToken cancellationToken)
    {
        if (incidentPath is not null)
        {
            var recording = IncidentRecording.Load(LinuxSavedReports.IncidentPath(incidentPath));
            var center = incidentUtc ?? recording.Observations.ElementAtOrDefault(recording.SelectedIndex)?.Sample.Timestamp;
            var points = recording.Observations.Select(row => row.Sample).Where(sample => center is null ||
                (sample.Timestamp - center.Value).Duration() <= TimeSpan.FromSeconds(15)).ToArray();
            return new { Source = "incident", IncidentUtc = center, Detail = Summarize(points, includeNames) };
        }

        if (incidentUtc is null)
        {
            var window = await LinuxLiveReports.SampleAsync(5, cancellationToken);
            return new { Source = "live", Detail = Summarize(window.Samples, includeNames) };
        }

        var time = incidentUtc.Value;
        if (time < DateTimeOffset.UtcNow.AddDays(-90) || time > DateTimeOffset.UtcNow.AddSeconds(15))
            throw new ArgumentException("Diagnosis timestamp must be within the past 90 days.");

        var pointsNearTime = (LinuxSavedReports.ReadCheckpoint()?.Observations ?? [])
            .Select(row => row.Sample).Where(sample => (sample.Timestamp - time).Duration() <= TimeSpan.FromSeconds(15)).ToArray();
        var automaticCapture = FindCapture(time, cancellationToken);
        var minute = new DateTimeOffset(time.UtcTicks - time.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero);
        var context = await LinuxSavedReports.TrendAsync(minute, minute.AddMinutes(1),
            [ResourceTrendMetric.Cpu, ResourceTrendMetric.MemoryPercent, ResourceTrendMetric.PrimaryDiskLatency,
                ResourceTrendMetric.SecondaryDiskLatency, ResourceTrendMetric.Gpu], cancellationToken, includeNames: includeNames);
        return new
        {
            Source = "desktopHistory", IncidentUtc = time, Detail = Summarize(pointsNearTime, includeNames),
            CaptureContext = automaticCapture.Length == 0 ? null : Summarize(automaticCapture, includeNames),
            MinuteContext = context,
            Note = "Minute peaks can occur outside the detailed sample window."
        };
    }

    private static MonitorSample[] FindCapture(DateTimeOffset time, CancellationToken token)
    {
        foreach (var file in LinuxSavedReports.RecentIncidentFiles()
            .Where(file => (new DateTimeOffset(file.LastWriteTimeUtc) - time).Duration() <= TimeSpan.FromMinutes(15))
            .OrderBy(file => (new DateTimeOffset(file.LastWriteTimeUtc) - time).Duration()).Take(4))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var points = IncidentRecording.Load(file.FullName).Observations.Select(row => row.Sample)
                    .Where(sample => (sample.Timestamp - time).Duration() <= TimeSpan.FromSeconds(15)).ToArray();
                if (points.Length != 0) return points;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
        }
        return [];
    }

    private static object Summarize(IReadOnlyList<MonitorSample> samples, bool includeNames)
    {
        return new
        {
            Observations = samples.Count, ObservedSeconds = samples.Sum(sample => sample.IntervalSeconds),
            FirstUtc = samples.FirstOrDefault()?.Timestamp, LastUtc = samples.LastOrDefault()?.Timestamp,
            Metrics = Metrics.Select(metric =>
            {
                var readings = samples.Select(sample => (Sample: sample, Value: metric.Read(sample)))
                    .Where(point => point.Value is not null).OrderByDescending(point => point.Value).ToArray();
                var peak = readings.FirstOrDefault();
                var leader = metric.ProcessReading is { } read && peak.Sample is { } sampleAtPeak
                    ? sampleAtPeak.Processes.Select(process => (process.Name, Reading: read(process)))
                        .Where(process => process.Reading > 0).OrderByDescending(process => process.Reading).FirstOrDefault()
                    : default;
                return new
                {
                    Metric = metric.Name, metric.Unit, metric.Threshold, AvailableReadings = readings.Length,
                    ElevatedReadings = readings.Count(point => point.Value >= metric.Threshold),
                    Peak = peak.Value, PeakUtc = peak.Sample?.Timestamp,
                    LeadingObservedProcess = leader.Reading is not null ? new
                    {
                        Name = includeNames ? leader.Name : null, Value = leader.Reading,
                        Unit = metric.Name == "memory" ? "residentBytes" : "percent"
                    } : null,
                    ProcessCoveragePartial = peak.Sample is null || peak.Sample.UnavailableProcesses > 0 ||
                        peak.Sample.CompactedProcesses > 0
                };
            }).ToArray()
        };
    }
}
