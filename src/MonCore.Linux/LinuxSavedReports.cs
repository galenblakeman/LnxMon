using System.Globalization;
using MonCore.Monitoring;

namespace MonCore.Linux;

public static class LinuxSavedReports
{
    public static async Task<object> UsageAsync(DateOnly? start, DateOnly? end, int limit, CancellationToken token,
        string? path = null)
    {
        var store = new LinuxUsageArchiveStore(path);
        var archive = await store.LoadAsync(token);
        var last = end ?? archive.CalendarDate(DateTimeOffset.UtcNow);
        var first = start ?? last;
        if (last < first || last.DayNumber - first.DayNumber >= 35)
            throw new ArgumentException("Usage dates must be ordered and span at most 35 calendar days.");

        var (period, observedSeconds) = archive.Query(first, last);
        return new
        {
            Source = "desktopUsage", Available = archive.RetainedDates.Item1 is not null,
            StartDate = first, EndDate = last, archive.TimeZoneId, ObservedSeconds = observedSeconds,
            period.Complete, period.MachineBusyTicks, period.NotAttributedTicks,
            Matched = period.Apps.Count,
            Apps = period.Apps.OrderByDescending(app => app.CpuTicks).Take(limit).Select(app => new
            {
                app.Name, app.CpuTicks, app.IoBytes, app.GpuSeconds, app.Lifetimes
            }).ToArray()
        };
    }

    public static async Task<object> TrendAsync(DateTimeOffset start, DateTimeOffset end,
        ResourceTrendMetric[] metrics, CancellationToken token, string? path = null, bool includeNames = true)
    {
        ValidateWindow(start, end, TimeSpan.FromDays(7));
        if (start.UtcTicks % TimeSpan.TicksPerMinute != 0 || end.UtcTicks % TimeSpan.TicksPerMinute != 0)
            throw new ArgumentException("Trend bounds must align to UTC minutes.");
        var (archive, _) = await ReadTrendsAsync(path, token);
        var buckets = archive?.GetBuckets(end, end - start)
            .Where(bucket => bucket.StartUtc >= start && bucket.StartUtc < end).ToArray() ?? [];

        return new
        {
            Source = "desktopTrends", StartUtc = start, EndUtc = end, ObservedMinutes = buckets.Length,
            Metrics = metrics.Select(metric =>
            {
                var values = buckets.Select(bucket => bucket.Values.GetValueOrDefault(metric))
                    .OfType<ResourceTrendValue>().Where(value => !value.IsBreak && value.ObservedSeconds > 0).ToArray();
                var observed = values.Sum(value => value.ObservedSeconds);
                var labels = values.Select(value => value.DeviceLabel).Where(label => !string.IsNullOrEmpty(label))
                    .Distinct(StringComparer.Ordinal).ToArray();
                var mixedTargets = values.Select(value => value.DeviceId).Distinct(StringComparer.Ordinal).Skip(1).Any();
                return new
                {
                    Metric = metric.ToString(), ObservedSeconds = observed,
                    Average = observed > 0 && !mixedTargets ? values.Sum(value => value.WeightedSum) / observed : (double?)null,
                    Peak = values.Select(value => (double?)value.Maximum).Max(),
                    MixedTargets = mixedTargets, Devices = includeNames ? labels : []
                };
            }).ToArray()
        };
    }

    public static async Task<object> RecorderStatusAsync(string? path, CancellationToken token)
    {
        var (archive, written) = await ReadTrendsAsync(path, token);
        var now = DateTimeOffset.UtcNow;
        var buckets = archive?.Snapshot().Buckets ?? [];
        var observed = buckets.Where(bucket => bucket.Values.TryGetValue(ResourceTrendMetric.Cpu, out var value) &&
            !value.IsBreak && value.ObservedSeconds > 0).ToArray();
        var last = observed.LastOrDefault()?.StartUtc;
        return new
        {
            Source = "desktopTrends", Available = written is not null,
            ArchiveWrittenUtc = written, FirstObservedUtc = observed.FirstOrDefault()?.StartUtc,
            LastObservedUtc = last, HasRecentObservations = last >= now.AddMinutes(-2),
            RecentCpuObservedSeconds = observed.Where(bucket => bucket.StartUtc >= now.AddHours(-1))
                .Sum(bucket => bucket.Values[ResourceTrendMetric.Cpu].ObservedSeconds)
        };
    }

    private static async Task<(ResourceTrendArchive? Archive, DateTimeOffset? Written)> ReadTrendsAsync(string? path,
        CancellationToken token)
    {
        path ??= LinuxUsageArchiveStore.StatePath("trends.json.gz");
        try
        {
            var archive = await ResourceTrendArchive.LoadAsync(path, token);
            return (archive, File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null);
        }
        catch (FileNotFoundException) { return (null, null); }
        catch (DirectoryNotFoundException) { return (null, null); }
    }

    public static object DetailedHistory(DateTimeOffset start, DateTimeOffset end, string sort, int offset, int limit,
        int top, string? path = null)
    {
        ValidateWindow(start, end, TimeSpan.FromHours(1));
        var recording = ReadCheckpoint(path);
        var observations = recording?.Observations ?? [];
        var samples = observations.Select(observation => observation.Sample)
            .Where(sample => sample.Timestamp >= start && sample.Timestamp < end).ToArray();
        return new
        {
            Source = "desktopHistory", StartUtc = start, EndUtc = end,
            RetainedStartUtc = observations.Length == 0 ? (DateTimeOffset?)null : observations.Min(row => row.Sample.Timestamp),
            RetainedEndUtc = observations.Length == 0 ? (DateTimeOffset?)null : observations.Max(row => row.Sample.Timestamp),
            ObservedSeconds = samples.Sum(sample => sample.IntervalSeconds), Matched = samples.Length,
            Offset = offset, HasMore = samples.Length > offset + limit,
            Samples = samples.Skip(offset).Take(limit).Select(sample => new
            {
                System = LinuxLiveReports.Resources(sample), sample.CompactedProcesses,
                Processes = LinuxLiveReports.Processes(sample, sort, top)
            }).ToArray()
        };
    }

    internal static IncidentRecording? ReadCheckpoint(string? path = null)
    {
        path ??= new LinuxLiveHistoryStore().Path;
        try { return IncidentRecording.Load(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public static object Incident(string path, int offset, int limit, int top)
    {
        var incident = IncidentRecording.Load(IncidentPath(path));
        return new
        {
            Summary = IncidentSummary(incident), Offset = offset, HasMore = incident.Observations.Length > offset + limit,
            Samples = incident.Observations.Skip(offset).Take(limit).Select(row => new
            {
                System = LinuxLiveReports.Resources(row.Sample), row.Sample.CompactedProcesses,
                Processes = LinuxLiveReports.Processes(row.Sample, "cpu", top)
            }).ToArray()
        };
    }

    public static object CompareIncidents(string first, string second)
    {
        var a = IncidentRecording.Load(IncidentPath(first));
        var b = IncidentRecording.Load(IncidentPath(second));
        double? Peak(IncidentRecording incident, Func<MonitorSample, double?> metric) =>
            incident.Observations.Select(row => metric(row.Sample)).Max();
        return new
        {
            First = IncidentSummary(a), Second = IncidentSummary(b),
            Delta = new
            {
                PeakCpuPercentagePoints = Peak(b, sample => sample.TotalCpuPercent) - Peak(a, sample => sample.TotalCpuPercent),
                PeakMemoryPercentagePoints = Peak(b, sample => sample.Resources.MemoryPercent) -
                    Peak(a, sample => sample.Resources.MemoryPercent)
            }
        };
    }

    public static object ListIncidents(string? folder, int limit)
    {
        var candidates = RecentIncidentFiles(folder).ToArray();
        return new
        {
            Candidates = candidates.Length, Truncated = candidates.Length > limit || candidates.Length == 256,
            Incidents = candidates.Take(limit).Select(file => new { FileName = file.Name, ModifiedUtc = file.LastWriteTimeUtc }).ToArray()
        };
    }

    internal static IEnumerable<FileInfo> RecentIncidentFiles(string? folder = null)
    {
        folder ??= LinuxUsageArchiveStore.StatePath("captures");
        if (!Path.IsPathFullyQualified(folder)) throw new ArgumentException("Provide an absolute local incident directory.");
        if (!Directory.Exists(folder)) return [];
        return new DirectoryInfo(folder).EnumerateFiles("*.lnxincident",
            new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive, AttributesToSkip = FileAttributes.ReparsePoint })
            .Take(256).OrderByDescending(file => file.LastWriteTimeUtc);
    }

    private static object IncidentSummary(IncidentRecording incident)
    {
        var samples = incident.Observations.Select(observation => observation.Sample).ToArray();
        var selected = samples.ElementAtOrDefault(incident.SelectedIndex);
        return new
        {
            incident.Version, Metric = incident.Metric.ToString(), incident.SelectedIndex,
            Observations = samples.Length, ObservedSeconds = samples.Sum(sample => sample.IntervalSeconds),
            FirstUtc = samples.FirstOrDefault()?.Timestamp, LastUtc = samples.LastOrDefault()?.Timestamp,
            PeakCpuPercent = samples.Select(sample => sample.TotalCpuPercent).Max(),
            PeakMemoryPercent = samples.Select(sample => sample.Resources.MemoryPercent).Max(),
            Selection = selected is null ? null : LinuxLiveReports.Resources(selected),
            Trigger = incident.Trigger is { } trigger ? new
            {
                Metric = trigger.Metric.ToString(), trigger.HoldSeconds, trigger.Threshold, trigger.Value
            } : null
        };
    }

    public static string IncidentPath(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !string.Equals(Path.GetExtension(path), ".lnxincident", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Provide an absolute local .lnxincident path.");
        return Path.GetFullPath(path);
    }

    public static DateOnly ParseDate(string text) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date : throw new ArgumentException("Calendar dates must use yyyy-MM-dd.");

    public static DateTimeOffset ParseInstant(string text)
    {
        if (text.Length >= 20 && (text.EndsWith('Z') || text[^6] is '+' or '-') &&
            DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var instant))
            return instant.ToUniversalTime();
        throw new ArgumentException("Timestamps must include a UTC offset or Z.");
    }

    public static ResourceTrendMetric[] ParseMetrics(string text)
    {
        var names = text.Split(',', StringSplitOptions.TrimEntries);
        if (names.Length > 16 || names.Any(name =>
                !Enum.GetNames<ResourceTrendMetric>().Contains(name, StringComparer.OrdinalIgnoreCase)))
            throw new ArgumentException("Specify 1–16 resource trend metric names separated by commas.");
        var metrics = names.Select(name => Enum.Parse<ResourceTrendMetric>(name, ignoreCase: true)).ToArray();
        if (metrics.Distinct().Count() != metrics.Length) throw new ArgumentException("Trend metrics must be distinct.");
        return metrics;
    }

    private static void ValidateWindow(DateTimeOffset start, DateTimeOffset end, TimeSpan maximum)
    {
        if (end <= start || end - start > maximum)
            throw new ArgumentException($"End must be after start and within {maximum.TotalHours:G} hours.");
    }
}
