using System.Globalization;
using MonCore.Monitoring;

namespace MonCore.Linux;

public static class LinuxSavedReports
{
    public static async Task<object> UsageAsync(DateOnly? start, DateOnly? end, int limit, CancellationToken token,
        string? path = null, string? filter = null, string sort = "cpu-time")
    {
        var store = new LinuxUsageArchiveStore(path);
        var (archive, failed) = await ReadArchive(() => store.LoadAsync(token));
        return UsageReport(archive ?? new UsageArchive(), failed, start, end, limit, filter, sort);
    }

    private static object UsageReport(UsageArchive archive, bool failed, DateOnly? start, DateOnly? end, int limit,
        string? filter, string sort)
    {
        var last = end ?? archive.CalendarDate(DateTimeOffset.UtcNow);
        var first = start ?? last;
        ValidateUsageRange(first, last);

        var (period, observedSeconds) = archive.Query(first, last);
        var apps = LinuxLiveReports.FilterUsageApps(period.Apps, filter);
        var ranked = LinuxLiveReports.RankUsageApps(apps, sort);
        return new
        {
            Source = "desktopUsage", Available = archive.RetainedDates.Item1 is not null,
            Status = failed ? "unavailable" : observedSeconds > 0 ? "ok" : "notObserved",
            RetainedStartDate = archive.RetainedDates.Item1, RetainedEndDate = archive.RetainedDates.Item2,
            StartDate = first, EndDate = last, archive.TimeZoneId,
            SinceUtc = period.Since.ToUniversalTime(), UntilUtc = period.Latest.ToUniversalTime(),
            ObservedSeconds = observedSeconds,
            period.Complete, period.MachineBusyTicks, period.NotAttributedTicks,
            Matched = apps.Length,
            Apps = ranked.Take(limit).Select(app => new
            {
                app.Name, app.CpuTicks, app.IoBytes, app.GpuSeconds, app.Lifetimes,
                LastActiveUtc = app.LastActive?.Timestamp
            }).ToArray()
        };
    }

    private static void ValidateUsageRange(DateOnly first, DateOnly last)
    {
        if (last == DateOnly.MaxValue || last < first || last.DayNumber - first.DayNumber >= 35)
            throw new ArgumentException("Usage dates must be ordered and span at most 35 calendar days.");
    }

    public static async Task<object> TrendAsync(DateTimeOffset start, DateTimeOffset end,
        ResourceTrendMetric[] metrics, CancellationToken token, string? path = null, bool includeNames = true, string source = "desktopTrends")
    {
        ValidateWindow(start, end, TimeSpan.FromDays(7));
        if (start.UtcTicks % TimeSpan.TicksPerMinute != 0 || end.UtcTicks % TimeSpan.TicksPerMinute != 0)
            throw new ArgumentException("Trend bounds must align to UTC minutes.");
        var (archive, _, failed) = await ReadTrendsAsync(path, token);
        var buckets = archive?.GetBuckets(end, end - start)
            .Where(bucket => bucket.StartUtc >= start && bucket.StartUtc < end).ToArray() ?? [];

        return new
        {
            Source = source, StartUtc = start, EndUtc = end, ObservedMinutes = buckets.Length,
            Status = failed ? "unavailable" : buckets.Any(bucket => metrics.Any(metric =>
                bucket.Values.TryGetValue(metric, out var value) && !value.IsBreak && value.ObservedSeconds > 0))
                ? "ok" : "notObserved",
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
                    Metric = metric.ToString(), ObservedSeconds = observed, Coverage = Math.Min(1, observed / (end - start).TotalSeconds),
                    Average = observed > 0 && !mixedTargets ? values.Sum(value => value.WeightedSum) / observed : (double?)null,
                    Peak = values.Select(value => (double?)value.Maximum).Max(),
                    MixedTargets = mixedTargets, Devices = includeNames ? labels : []
                };
            }).ToArray()
        };
    }

    public static async Task<object> TrendPageAsync(ResourceTrendMetric metric, int hours, DateTimeOffset? endUtc,
        DateTimeOffset? beforeUtc, int limit, CancellationToken token, string? path = null)
    {
        var window = ValidateTrendWindow(hours, endUtc, beforeUtc, limit);
        var (archive, _, failed) = await ReadTrendsAsync(path, token);
        return BuildTrendPage(metric, hours, limit, window, archive?.Snapshot().Buckets ?? [], failed);
    }

    private readonly record struct TrendWindow(DateTimeOffset Start, DateTimeOffset End, DateTimeOffset Cursor);

    private static TrendWindow ValidateTrendWindow(int hours, DateTimeOffset? endUtc, DateTimeOffset? beforeUtc, int limit)
    {
        var ticks = (endUtc ?? DateTimeOffset.UtcNow).UtcTicks;
        const long minute = TimeSpan.TicksPerMinute;
        ticks += (minute - ticks % minute) % minute;
        if (hours is < 1 or > 168 || limit is < 1 or > 240 ||
            ticks > DateTimeOffset.MaxValue.UtcTicks || ticks < hours * TimeSpan.TicksPerHour)
            throw new ArgumentException("Invalid trend window or page size.");
        var end = new DateTimeOffset(ticks, TimeSpan.Zero);
        var start = end.AddHours(-hours);
        var cursor = beforeUtc ?? end;
        if (cursor <= start || cursor > end || cursor.UtcTicks % minute != 0)
            throw new ArgumentException("beforeUtc must be a UTC minute within the requested window.");
        return new TrendWindow(start, end, cursor);
    }

    private static object BuildTrendPage(ResourceTrendMetric metric, int hours, int limit, TrendWindow window,
        ResourceTrendBucket[] buckets, bool failed)
    {
        var matches = buckets.Where(bucket => bucket.StartUtc >= window.Start && bucket.StartUtc < window.End &&
            bucket.Values.ContainsKey(metric)).Select(bucket => (MinuteUtc: bucket.StartUtc, Value: bucket.Values[metric])).ToArray();
        var peakOnly = ResourceTrendArchive.IsThermal(metric);
        var summary = SummarizeTrendWindow(matches, peakOnly);
        var page = matches.Where(point => point.MinuteUtc < window.Cursor).TakeLast(limit + 1).ToArray();
        var points = page.TakeLast(limit).Select(point => ProjectTrendPoint(point, peakOnly)).ToArray();
        return new
        {
            Status = SavedReportStatus(failed, summary.Seconds > 0),
            Source = "desktopTrends", Metric = metric.ToString(), Unit = TrendUnit(metric),
            Aggregation = peakOnly ? "minutePeak" : "weightedAverage", SinceUtc = window.Start, UntilUtc = window.End,
            RetainedFirstMinuteUtc = buckets.FirstOrDefault()?.StartUtc,
            RetainedLastMinuteUtc = buckets.LastOrDefault()?.StartUtc,
            ObservedSeconds = summary.Seconds, Coverage = Math.Min(1, summary.Seconds / (hours * 3600d)),
            summary.WeightedAverage, summary.TargetsChanged, summary.Peak,
            NextBeforeUtc = page.Length > limit ? points[0].MinuteUtc : (DateTimeOffset?)null,
            Points = points
        };
    }

    private static (double Seconds, bool TargetsChanged, double? WeightedAverage, TrendPoint? Peak) SummarizeTrendWindow(
        (DateTimeOffset MinuteUtc, ResourceTrendValue Value)[] matches, bool peakOnly)
    {
        var readable = matches.Where(point => point.Value.Average is not null).ToArray();
        var seconds = readable.Sum(point => point.Value.ObservedSeconds);
        var changed = matches.Any(point => point.Value.Break == ResourceTrendBreak.ResourceChanged) ||
            readable.Select(point => point.Value.DeviceId).Distinct(StringComparer.Ordinal).Skip(1).Any();
        var average = seconds > 0 && !peakOnly && !changed
            ? readable.Sum(point => point.Value.WeightedSum) / seconds : (double?)null;
        var peak = readable.OrderByDescending(point => point.Value.Maximum).ThenByDescending(point => point.MinuteUtc)
            .Take(1).Select(point => ProjectTrendPoint(point, peakOnly)).FirstOrDefault();
        return (seconds, changed, average, peak);
    }

    private static TrendPoint ProjectTrendPoint((DateTimeOffset MinuteUtc, ResourceTrendValue Value) point, bool peakOnly)
    {
        var value = point.Value;
        var available = value.Average is not null;
        return new(point.MinuteUtc, peakOnly ? null : value.Average, available ? value.Minimum : null,
            available ? value.Maximum : null, available ? value.ObservedSeconds : 0,
            available && value.PeakUtcTicks is { } peak ? new DateTimeOffset(peak, TimeSpan.Zero) : null,
            value.DeviceLabel, value.Break.ToString());
    }

    private sealed record TrendPoint(DateTimeOffset MinuteUtc, double? Average, double? Minimum, double? Peak,
        double ObservedSeconds, DateTimeOffset? PeakUtc, string DeviceLabel, string Continuity);

    private static string TrendUnit(ResourceTrendMetric metric) => metric switch
    {
        ResourceTrendMetric.MemoryBytes => "bytes",
        ResourceTrendMetric.PagingReadsPerSecond => "readsPerSecond",
        ResourceTrendMetric.PrimaryDiskRead or ResourceTrendMetric.PrimaryDiskWrite or
            ResourceTrendMetric.SecondaryDiskRead or ResourceTrendMetric.SecondaryDiskWrite or
            ResourceTrendMetric.Receive or ResourceTrendMetric.Send => "bytesPerSecond",
        ResourceTrendMetric.CpuPerformanceLimited or ResourceTrendMetric.GpuThermalLimited => "indicator",
        _ when ResourceTrendArchive.IsTemperature(metric) => "celsius",
        _ when ResourceTrendArchive.IsDiskLatency(metric) => "milliseconds",
        _ => "percent"
    };

    public static async Task<object> RecorderStatusAsync(string? path, CancellationToken token)
    {
        var (archive, written, failed) = await ReadTrendsAsync(path, token);
        var now = DateTimeOffset.UtcNow;
        return SummarizeRecorder(archive?.Snapshot().Buckets ?? [], written, failed, now);
    }

    private static object SummarizeRecorder(IReadOnlyList<ResourceTrendBucket> buckets, DateTimeOffset? written, bool failed,
        DateTimeOffset now)
    {
        var observed = buckets.Where(HasCpuObservation).ToArray();
        var last = observed.LastOrDefault()?.StartUtc;
        var hourEnd = CompletedMinute(now);
        var hourStart = hourEnd.AddHours(-1);
        return new
        {
            Source = "desktopTrends", Available = written is not null,
            Status = SavedReportStatus(failed, last is not null),
            RetainedStartUtc = buckets.FirstOrDefault()?.StartUtc, RetainedEndUtc = buckets.LastOrDefault()?.StartUtc.AddMinutes(1),
            ArchiveWrittenUtc = written, FirstObservedUtc = observed.FirstOrDefault()?.StartUtc,
            LastObservedUtc = last, HasRecentObservations = last >= now.AddMinutes(-2),
            CoverageStartUtc = hourStart, CoverageEndUtc = hourEnd,
            CpuCoverage = Math.Clamp(CompletedHourCpuSeconds(observed, hourStart, hourEnd) / 3600, 0, 1),
            RecentCpuObservedSeconds = observed.Where(bucket => bucket.StartUtc >= now.AddHours(-1)).Sum(CpuSeconds)
        };
    }

    private static bool HasCpuObservation(ResourceTrendBucket bucket) =>
        bucket.Values.TryGetValue(ResourceTrendMetric.Cpu, out var value) && !value.IsBreak && value.ObservedSeconds > 0;

    private static DateTimeOffset CompletedMinute(DateTimeOffset now) =>
        new(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero);

    private static double CompletedHourCpuSeconds(ResourceTrendBucket[] observed, DateTimeOffset start, DateTimeOffset end) =>
        observed.Where(bucket => bucket.StartUtc >= start && bucket.StartUtc < end).Sum(CpuSeconds);

    private static double CpuSeconds(ResourceTrendBucket bucket) => bucket.Values[ResourceTrendMetric.Cpu].ObservedSeconds;

    private static string SavedReportStatus(bool failed, bool observed) => failed ? "unavailable" : observed ? "ok" : "notObserved";

    private static async Task<(ResourceTrendArchive? Archive, DateTimeOffset? Written, bool Failed)> ReadTrendsAsync(
        string? path, CancellationToken token)
    {
        path ??= LinuxUsageArchiveStore.StatePath("trends.json.gz");
        async Task<ResourceTrendArchive> Load() => await ResourceTrendArchive.LoadAsync(path, token);
        var (archive, failed) = await ReadArchive(Load);
        return (archive, archive is not null && File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null, failed);
    }

    private static async Task<(T? Archive, bool Failed)> ReadArchive<T>(Func<Task<T>> load) where T : class
    {
        try { return (await load(), false); }
        catch (FileNotFoundException) { return (null, false); }
        catch (DirectoryNotFoundException) { return (null, false); }
        catch (Exception ex) when (IsArchiveReadError(ex)) { return (null, true); }
    }

    private static bool IsArchiveReadError(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException
            or ArgumentException or TimeZoneNotFoundException or InvalidTimeZoneException or OverflowException;

    public static object DetailedHistory(DateTimeOffset start, DateTimeOffset end, string sort, int offset, int limit,
        int top, string? path = null, string source = "desktopHistory", CaptureMetric? metric = null)
    {
        ValidateWindow(start, end, TimeSpan.FromHours(1));
        var (recording, failed) = LoadDetailedHistory(path);
        var observations = recording?.Observations ?? [];
        var samples = observations.Select(observation => observation.Sample)
            .Where(sample => sample.Timestamp >= start && sample.Timestamp < end).ToArray();
        var (retainedStart, retainedEnd) = ObservationBounds(observations);
        var hasMore = samples.Length > offset + limit;
        return new
        {
            Source = source, StartUtc = start, EndUtc = end,
            Status = SavedReportStatus(failed, samples.Length != 0),
            Metric = metric?.ToString(), ProcessSort = sort,
            RetainedStartUtc = retainedStart, RetainedEndUtc = retainedEnd,
            ObservedSeconds = samples.Sum(sample => sample.IntervalSeconds), Matched = samples.Length,
            Offset = offset, HasMore = hasMore, NextOffset = hasMore ? (int?)offset + limit : null,
            Samples = samples.Skip(offset).Take(limit).Select(sample => DetailedSample(sample, metric, sort, top)).ToArray()
        };
    }

    private static (IncidentRecording? Recording, bool Failed) LoadDetailedHistory(string? path)
    {
        try { return (ReadCheckpoint(path), false); }
        catch (Exception ex) when (IsArchiveReadError(ex)) { return (null, true); }
    }

    private static (DateTimeOffset? Start, DateTimeOffset? End) ObservationBounds(IncidentObservation[] observations)
    {
        if (observations.Length == 0) return (null, null);
        return (observations.Min(row => row.Sample.Timestamp), observations.Max(row => row.Sample.Timestamp));
    }

    private static object DetailedSample(MonitorSample sample, CaptureMetric? metric, string sort, int top) => new
    {
        System = LinuxLiveReports.Resources(sample), sample.CompactedProcesses,
        MetricValue = metric is { } resource && !sample.IsGap ? CaptureRules.Value(resource, sample) : null,
        Processes = LinuxLiveReports.Processes(sample, sort, top)
    };

    internal static IncidentRecording? ReadCheckpoint(string? path = null)
    {
        path ??= new LinuxLiveHistoryStore().Path;
        try { return IncidentRecording.Load(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public static object Incident(string path, int offset, int limit, int top, int? selectedIndex = null,
        DateTimeOffset? at = null, bool peak = false, bool centerOnSelection = false)
    {
        var incident = IncidentRecording.Load(IncidentPath(path));
        if (selectedIndex is not null || at is not null || peak)
        {
            var index = SelectIncidentObservation(incident, selectedIndex, at, peak);
            incident = incident with { SelectedIndex = index };
            offset = index;
            limit = 1;
        }
        if (centerOnSelection)
            offset = Math.Clamp(incident.SelectedIndex - limit / 2, 0, Math.Max(0, incident.Observations.Length - limit));
        var hasMore = incident.Observations.Length > offset + limit;
        return new
        {
            incident.SelectedIndex,
            SelectedUtc = incident.Observations.ElementAtOrDefault(incident.SelectedIndex)?.Sample.Timestamp,
            EventsAvailable = false,
            NextEventOffset = (int?)null,
            Summary = IncidentSummary(incident), Offset = offset, HasMore = hasMore,
            NextStartIndex = hasMore ? (int?)offset + limit : null,
            Samples = incident.Observations.Skip(offset).Take(limit).Select(row => IncidentSample(row, top)).ToArray()
        };
    }

    private static int SelectIncidentObservation(IncidentRecording incident, int? selectedIndex, DateTimeOffset? at,
        bool peak)
    {
        var points = incident.Observations;
        if (points.Length == 0) throw new ArgumentException("The incident has no observations.");
        if (peak) selectedIndex = IncidentPeakIndex(incident);
        if (at is { } instant) selectedIndex = NearestIncidentIndex(points, instant);
        if (selectedIndex is not { } index || index < 0 || index >= points.Length)
            throw new ArgumentException("The observation index is outside the incident.");
        return index;
    }

    private static int IncidentPeakIndex(IncidentRecording incident) =>
        incident.Observations.Select((row, index) => (Index: index, Value: CaptureRules.Value(incident.Metric, row.Sample)))
            .Where(item => item.Value is not null).OrderByDescending(item => item.Value)
            .Select(item => (int?)item.Index).FirstOrDefault() ?? incident.SelectedIndex;

    private static int NearestIncidentIndex(IEnumerable<IncidentObservation> points, DateTimeOffset instant)
    {
        var nearest = points.Select((row, index) => (Index: index, Distance: (row.Sample.Timestamp - instant).Duration()))
            .MinBy(item => item.Distance);
        if (nearest.Distance > TimeSpan.FromSeconds(2))
            throw new ArgumentException("No observation within two seconds of --at.");
        return nearest.Index;
    }

    private static object IncidentSample(IncidentObservation row, int top) => new
    {
        System = LinuxLiveReports.Resources(row.Sample), row.Sample.CompactedProcesses,
        Processes = LinuxLiveReports.Processes(row.Sample, "cpu", top),
        Traffic = row.Network?.Processes.OrderByDescending(process => process.ReceiveBytesPerSecond)
            .Take(top).Select(process => new
            {
                Pid = process.ProcessId, StartToken = process.Identity.StartToken,
                Domain = process.Identity.Domain.ToString(), process.ReceivedBytes, process.SentBytes,
                process.ReceiveBytesPerSecond, process.SendBytesPerSecond
            }).ToArray(),
        TrafficQuality = row.Network?.Quality.ToString(),
        Started = row.Started?.Take(top).Select(LinuxLiveReports.Process).ToArray(),
        Stopped = row.Stopped?.Take(top).Select(LinuxLiveReports.Process).ToArray()
    };

    public static object CompareIncidents(string first, string second, CaptureMetric? metric = null)
    {
        var a = IncidentRecording.Load(IncidentPath(first));
        var b = IncidentRecording.Load(IncidentPath(second));
        var selected = metric ?? SharedIncidentMetric(a, b);
        var left = CompareSide(a, selected);
        var right = CompareSide(b, selected);
        return new
        {
            First = IncidentSummary(a), Second = IncidentSummary(b),
            Metric = selected?.ToString(),
            FirstMetric = left, SecondMetric = right,
            AverageChange = Difference(right?.Average, left?.Average),
            PeakChange = Difference(right?.Peak, left?.Peak),
            Delta = new
            {
                PeakCpuPercentagePoints = PeakChange(a, b, sample => sample.TotalCpuPercent),
                PeakMemoryPercentagePoints = PeakChange(a, b, sample => sample.Resources.MemoryPercent)
            }
        };
    }

    private static CaptureMetric? SharedIncidentMetric(IncidentRecording left, IncidentRecording right) =>
        left.Metric == right.Metric ? left.Metric : null;

    private static double? Difference(double? right, double? left) =>
        right is { } current && left is { } previous ? current - previous : null;

    private static double? PeakChange(IncidentRecording left, IncidentRecording right, Func<MonitorSample, double?> read)
    {
        double? Peak(IncidentRecording incident) => incident.Observations.Select(row => read(row.Sample)).Max();
        return Difference(Peak(right), Peak(left));
    }

    private static IncidentMetricSide? CompareSide(IncidentRecording incident, CaptureMetric? metric)
    {
        if (metric is not { } selectedMetric) return null;
        var samples = incident.Observations.Select(row => row.Sample).ToArray();
        var selected = samples.ElementAtOrDefault(incident.SelectedIndex);
        if (selected is null) return null;
        var readings = samples.Where(sample => !sample.IsGap)
            .Select(sample => (sample.Timestamp, Value: CaptureRules.Value(selectedMetric, sample)))
            .Where(reading => reading.Value is { } value && double.IsFinite(value)).ToArray();
        var maximum = readings.Length == 0 ? default : readings.MaxBy(reading => reading.Value);
        var windows = IncidentTimeline.Compare(samples, selected, selectedMetric);
        return new(selected.Timestamp, readings.Length, readings.Average(reading => reading.Value), maximum.Value,
            maximum.Value is null ? null : maximum.Timestamp, windows.Before, windows.During, windows.After);
    }

    private sealed record IncidentMetricSide(DateTimeOffset SelectedUtc, int ObservedCount, double? Average,
        double? Peak, DateTimeOffset? PeakUtc, IncidentTimeline.Reading Before, IncidentTimeline.Reading During,
        IncidentTimeline.Reading After);

    public static object ListIncidents(string? folder, int limit, bool automaticOnly = false)
    {
        var candidates = RecentIncidentFiles(folder, automaticOnly).ToArray();
        return new
        {
            Status = folder is not null && !Directory.Exists(folder) ? "unavailable" : "ok",
            Candidates = candidates.Length, Truncated = candidates.Length > limit || candidates.Length == 256,
            Incidents = candidates.Take(limit).Select(file => new { FileName = file.Name, ModifiedUtc = file.LastWriteTimeUtc }).ToArray()
        };
    }

    internal static IEnumerable<FileInfo> RecentIncidentFiles(string? folder = null, bool automaticOnly = false)
    {
        folder ??= LinuxUsageArchiveStore.StatePath("captures");
        if (!Path.IsPathFullyQualified(folder)) throw new ArgumentException("Provide an absolute local incident directory.");
        if (!Directory.Exists(folder)) return [];
        return new DirectoryInfo(folder).EnumerateFiles(automaticOnly ? "Auto-*.lnxincident" : "*.lnxincident",
            new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive, AttributesToSkip = FileAttributes.ReparsePoint })
            .OrderByDescending(file => file.LastWriteTimeUtc).Take(256);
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
