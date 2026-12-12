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
        bool includeNames, CancellationToken cancellationToken, string? captureFolder = null,
        IReadOnlyList<MonitorSample>? sessionSamples = null)
    {
        ValidateCaptureFolder(incidentUtc, incidentPath, captureFolder);
        if (incidentPath is not null)
            return SummarizeIncident(incidentPath, incidentUtc, includeNames);

        return await (incidentUtc is { } time
            ? SummarizeHistoryAsync(time, includeNames, cancellationToken, captureFolder, sessionSamples)
            : SummarizeLiveAsync(includeNames, cancellationToken));
    }

    private static void ValidateCaptureFolder(DateTimeOffset? incidentUtc, string? incidentPath, string? captureFolder)
    {
        if (captureFolder is null) return;
        if (incidentUtc is null || incidentPath is not null || !Path.IsPathFullyQualified(captureFolder) ||
            !Directory.Exists(captureFolder))
            throw new ArgumentException("captureFolder requires an existing absolute folder and incidentUtc, without incidentPath.");
    }

    private static object SummarizeIncident(string incidentPath, DateTimeOffset? incidentUtc, bool includeNames)
    {
        var recording = IncidentRecording.Load(LinuxSavedReports.IncidentPath(incidentPath));
        var center = incidentUtc ?? recording.Observations.ElementAtOrDefault(recording.SelectedIndex)?.Sample.Timestamp;
        var samples = recording.Observations.Select(row => row.Sample);
        var points = center is { } time ? SamplesNear(samples, time) : samples.ToArray();
        return new { Source = "incident", IncidentUtc = center, Detail = Summarize(points, includeNames) };
    }

    private static async Task<object> SummarizeLiveAsync(bool includeNames, CancellationToken cancellationToken)
    {
        var window = await LinuxLiveReports.SampleAsync(5, cancellationToken);
        return new { Source = "live", Detail = Summarize(window.Samples, includeNames) };
    }

    private static async Task<object> SummarizeHistoryAsync(DateTimeOffset time, bool includeNames,
        CancellationToken cancellationToken, string? captureFolder, IReadOnlyList<MonitorSample>? sessionSamples)
    {
        if (time < DateTimeOffset.UtcNow.AddDays(-90) || time > DateTimeOffset.UtcNow.AddSeconds(15))
            throw new ArgumentException("Diagnosis timestamp must be within the past 90 days.");

        var checkpoint = LinuxSavedReports.ReadCheckpoint();
        var pointsNearTime = SamplesNear((checkpoint?.Observations ?? []).Select(row => row.Sample), time);
        var automaticCapture = FindCapture(time, cancellationToken, captureFolder);
        var minute = new DateTimeOffset(time.UtcTicks - time.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero);
        var context = await LinuxSavedReports.TrendAsync(minute, minute.AddMinutes(1),
            [ResourceTrendMetric.Cpu, ResourceTrendMetric.MemoryPercent, ResourceTrendMetric.PrimaryDiskLatency,
                ResourceTrendMetric.SecondaryDiskLatency, ResourceTrendMetric.Gpu], cancellationToken, includeNames: includeNames);
        return new
        {
            Source = "desktopHistory", IncidentUtc = time, Detail = Summarize(pointsNearTime, includeNames),
            SessionContext = SummarizeIfObserved(sessionSamples, includeNames),
            CaptureContext = SummarizeIfObserved(automaticCapture, includeNames),
            MinuteContext = context,
            Note = "Minute peaks can occur outside the detailed sample window."
        };
    }

    public static async Task<object> FailureAsync(string symptom, DateTimeOffset? incidentUtc, string? incidentPath,
        string? application, bool includeNames, CancellationToken token, string? captureFolder = null,
        Func<DateTimeOffset, IReadOnlyList<MonitorSample>>? sessionSamples = null)
    {
        ValidateCaptureFolder(incidentUtc, incidentPath, captureFolder);

        if (incidentPath is not null)
            return DescribePortableFailure(symptom, incidentUtc, incidentPath, includeNames);

        var evidence = await LinuxFailureJournal.DiagnoseAsync(symptom, incidentUtc, application, token);
        return await DescribeJournalFailureAsync(symptom, incidentUtc, includeNames, token, captureFolder, sessionSamples, evidence);
    }

    private static object DescribePortableFailure(string symptom, DateTimeOffset? time, string path, bool includeNames) => new
    {
        // A portable bundle may originate on another host or boot.
        Status = "unavailable", Symptom = symptom, Finding = "undetermined",
        JournalCoverage = new { Complete = false, Reason = "incidentHasNoJournalEvidence" },
        ResourceContext = SummarizeIncident(path, time, includeNames)
    };

    internal static async Task<object> DescribeJournalFailureAsync(string symptom, DateTimeOffset? incidentUtc,
        bool includeNames, CancellationToken token, string? captureFolder,
        Func<DateTimeOffset, IReadOnlyList<MonitorSample>>? sessionSamples, LinuxFailureJournal.FailureSearch evidence)
    {
        var time = incidentUtc ?? evidence.Groups.FirstOrDefault()?.LastUtc;
        var (context, error) = await ReadFailureContextAsync(time, includeNames, token, captureFolder, sessionSamples);
        return new
        {
            evidence.Status, Symptom = symptom, IncidentUtc = time,
            Finding = FailureFinding(symptom, evidence.Groups.Length),
            Journal = LinuxFailureJournal.Project(evidence, includeNames),
            ResourceContext = context, ResourceContextError = error
        };
    }

    private static string FailureFinding(string symptom, int groups) => groups == 0 ? "undetermined" :
        symptom == "freeze" ? "watchdogTimeoutObserved" : "coredumpRecorded";

    private static async Task<(object? Context, string? Error)> ReadFailureContextAsync(DateTimeOffset? time,
        bool includeNames, CancellationToken token, string? captureFolder,
        Func<DateTimeOffset, IReadOnlyList<MonitorSample>>? sessionSamples)
    {
        if (time is not { } center) return (null, null);
        try
        {
            var context = await SlowdownAsync(center, null, includeNames, token, captureFolder, sessionSamples?.Invoke(center));
            return (context, null);
        }
        catch (Exception ex) when (IsSavedEvidenceError(ex))
        {
            return (null, "savedResourceEvidenceUnavailable");
        }
    }

    private static bool IsSavedEvidenceError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException;

    private static MonitorSample[] FindCapture(DateTimeOffset time, CancellationToken token, string? folder)
    {
        foreach (var file in LinuxSavedReports.RecentIncidentFiles(folder)
            .Where(file => (new DateTimeOffset(file.LastWriteTimeUtc) - time).Duration() <= TimeSpan.FromMinutes(15))
            .OrderBy(file => (new DateTimeOffset(file.LastWriteTimeUtc) - time).Duration()).Take(4))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var points = SamplesNear(IncidentRecording.Load(file.FullName).Observations.Select(row => row.Sample), time);
                if (points.Length != 0) return points;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
        }
        return [];
    }

    private static MonitorSample[] SamplesNear(IEnumerable<MonitorSample> samples, DateTimeOffset time) =>
        samples.Where(sample => (sample.Timestamp - time).Duration() <= TimeSpan.FromSeconds(15)).ToArray();

    private static object? SummarizeIfObserved(IReadOnlyList<MonitorSample>? samples, bool includeNames) =>
        samples is { Count: > 0 } ? Summarize(samples, includeNames) : null;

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
