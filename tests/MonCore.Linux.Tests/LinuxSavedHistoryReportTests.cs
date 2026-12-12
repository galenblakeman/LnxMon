using System.Diagnostics;
using System.Text.Json;
using MonCore.Linux;
using MonCore.Monitoring;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

public sealed class LinuxSavedHistoryReportTests
{
    [Test]
    public void TrendMetricNamesAreTrimmedAndCaseInsensitive()
    {
        Assert.That(LinuxSavedReports.ParseMetrics(" cpu, MEMORYBYTES , Receive "),
            Is.EqualTo(new[] { ResourceTrendMetric.Cpu, ResourceTrendMetric.MemoryBytes, ResourceTrendMetric.Receive }));
    }

    [TestCase("")]
    [TestCase("Cpu,")]
    [TestCase("0")]
    [TestCase("Cpu,cpu")]
    [TestCase("Cpu,MemoryBytes,MemoryPercent,PrimaryDiskActive,PrimaryDiskRead,PrimaryDiskWrite,SecondaryDiskActive,SecondaryDiskRead,SecondaryDiskWrite,Receive,Send,Gpu,CpuTemperature,GpuTemperature,PrimaryDiskTemperature,SecondaryDiskTemperature,CpuPerformanceLimited")]
    public void TrendMetricNamesRejectInvalidDuplicateOrOversizedLists(string text)
    {
        Assert.Throws<ArgumentException>(() => LinuxSavedReports.ParseMetrics(text));
    }

    [TestCase("2026-12-11T15:20:30Z")]
    [TestCase("2026-12-11T09:20:30-06:00")]
    [TestCase("2026-12-11T20:50:30+05:30")]
    public void TimestampWithExplicitOffsetNormalizesToUtc(string text)
    {
        var instant = LinuxSavedReports.ParseInstant(text);

        Assert.That(instant, Is.EqualTo(new DateTimeOffset(2026, 12, 11, 15, 20, 30, TimeSpan.Zero)));
        Assert.That(instant.Offset, Is.EqualTo(TimeSpan.Zero));
    }

    [TestCase("2026-12-11")]
    [TestCase("2026-12-11T15:20:30.123")]
    [TestCase("2026-02-30T15:20:30Z")]
    public void TimestampRejectsMissingOffsetAndInvalidDates(string text)
    {
        Assert.Throws<ArgumentException>(() => LinuxSavedReports.ParseInstant(text));
    }

    [Test]
    public async Task RecorderCoverageUsesReadingsFromCompletedMinutesAndRetainsArchiveBounds()
    {
        var folder = Directory.CreateTempSubdirectory("lnxmon-recorder-status-");
        try
        {
            var path = Path.Combine(folder.FullName, "trends.json.gz");
            var now = DateTimeOffset.UtcNow;
            var minute = new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero);
            ResourceTrendBucket[] buckets =
            [
                CpuBucket(minute.AddHours(-2), 60),
                CpuBucket(minute.AddMinutes(-5), 30),
                new(minute.AddMinutes(-4), new Dictionary<ResourceTrendMetric, ResourceTrendValue>()),
                CpuBucket(minute.AddMinutes(-3), 40)
            ];
            await ResourceTrendArchive.SaveAsync(path, new(3, minute, buckets), CancellationToken.None);
            var report = JsonSerializer.SerializeToElement(
                await LinuxSavedReports.RecorderStatusAsync(path, CancellationToken.None));

            Assert.That(report.GetProperty("Status").GetString(), Is.EqualTo("ok"));
            Assert.That(report.GetProperty("RetainedStartUtc").GetDateTimeOffset(), Is.EqualTo(minute.AddHours(-2)));
            Assert.That(report.GetProperty("RetainedEndUtc").GetDateTimeOffset(), Is.EqualTo(minute.AddMinutes(-2)));
            Assert.That(report.GetProperty("LastObservedUtc").GetDateTimeOffset(), Is.EqualTo(minute.AddMinutes(-3)));
            Assert.That(report.GetProperty("HasRecentObservations").GetBoolean(), Is.False);
            Assert.That(report.GetProperty("CpuCoverage").GetDouble(), Is.EqualTo(70d / 3600).Within(0.000001));
            Assert.That(report.GetProperty("RecentCpuObservedSeconds").GetDouble(), Is.EqualTo(70));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Test]
    public void DetailedHistoryUsesExclusiveEndAndPreservesGapsAcrossPages()
    {
        var folder = Directory.CreateTempSubdirectory("lnxmon-history-report-");
        try
        {
            var path = Path.Combine(folder.FullName, "history.lnxincident");
            var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
            IncidentObservation Observation(int offset, bool gap = false) =>
                new(new MonitorSample(start.AddSeconds(offset), 70, [], 0,
                    MonotonicTimestamp: (offset + 10) * Stopwatch.Frequency)
                    { IsGap = gap, IntervalSeconds = gap ? 0 : 1 }, null, [], [], []);
            new IncidentRecording(IncidentRecording.CurrentVersion, Stopwatch.Frequency,
                [Observation(-1), Observation(0), Observation(1, true), Observation(2), Observation(3)], CaptureMetric.Cpu, 1)
                .Save(path);
            JsonElement Page(int offset) => JsonSerializer.SerializeToElement(LinuxSavedReports.DetailedHistory(
                start, start.AddSeconds(3), "cpu", offset, 2, 5, path, metric: CaptureMetric.Cpu));
            var first = Page(0);
            var second = Page(first.GetProperty("NextOffset").GetInt32());

            Assert.That(first.GetProperty("Status").GetString(), Is.EqualTo("ok"));
            Assert.That(first.GetProperty("Matched").GetInt32(), Is.EqualTo(3));
            Assert.That(first.GetProperty("ObservedSeconds").GetDouble(), Is.EqualTo(2));
            Assert.That(first.GetProperty("RetainedStartUtc").GetDateTimeOffset(), Is.EqualTo(start.AddSeconds(-1)));
            Assert.That(first.GetProperty("RetainedEndUtc").GetDateTimeOffset(), Is.EqualTo(start.AddSeconds(3)));
            Assert.That(first.GetProperty("Samples")[0].GetProperty("MetricValue").GetDouble(), Is.EqualTo(70));
            Assert.That(first.GetProperty("Samples")[1].GetProperty("MetricValue").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(second.GetProperty("HasMore").GetBoolean(), Is.False);
            Assert.That(second.GetProperty("NextOffset").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(second.GetProperty("Samples").GetArrayLength(), Is.EqualTo(1));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Test]
    public async Task SavedStatusDistinguishesMissingAndCorruptRecordings()
    {
        var folder = Directory.CreateTempSubdirectory("lnxmon-status-missing-");
        try
        {
            var path = Path.Combine(folder.FullName, "missing");
            var now = DateTimeOffset.UtcNow;
            async Task<string?> RecorderStatus() => JsonSerializer.SerializeToElement(
                await LinuxSavedReports.RecorderStatusAsync(path, CancellationToken.None)).GetProperty("Status").GetString();
            string? HistoryStatus() => JsonSerializer.SerializeToElement(
                LinuxSavedReports.DetailedHistory(now.AddMinutes(-1), now, "cpu", 0, 5, 5, path)).GetProperty("Status").GetString();

            Assert.That(await RecorderStatus(), Is.EqualTo("notObserved"));
            Assert.That(HistoryStatus(), Is.EqualTo("notObserved"));
            await File.WriteAllTextAsync(path, "corrupt");
            Assert.That(await RecorderStatus(), Is.EqualTo("unavailable"));
            Assert.That(HistoryStatus(), Is.EqualTo("unavailable"));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static ResourceTrendBucket CpuBucket(DateTimeOffset minute, double seconds) =>
        new(minute, new Dictionary<ResourceTrendMetric, ResourceTrendValue>
        {
            [ResourceTrendMetric.Cpu] = new(30 * seconds, seconds, 20, 45, "", ResourceTrendBreak.None)
        });
}
