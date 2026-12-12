using System.Text.Json;
using MonCore.Linux;
using MonCore.Monitoring;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

[TestFixture]
public sealed class LinuxTrendPageTests
{
    [TestCase(ResourceTrendMetric.MemoryBytes, "bytes")]
    [TestCase(ResourceTrendMetric.PagingReadsPerSecond, "readsPerSecond")]
    [TestCase(ResourceTrendMetric.Send, "bytesPerSecond")]
    [TestCase(ResourceTrendMetric.GpuThermalLimited, "indicator")]
    [TestCase(ResourceTrendMetric.PrimaryDiskLatency, "milliseconds")]
    public async Task TrendUnitIsReportedEvenWhenNoArchiveExists(ResourceTrendMetric metric, string unit)
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.json.gz");
        var page = JsonSerializer.SerializeToElement(await LinuxSavedReports.TrendPageAsync(
            metric, 1, DateTimeOffset.UnixEpoch, null, 10, CancellationToken.None, path));
        Assert.That(page.GetProperty("Unit").GetString(), Is.EqualTo(unit));
        Assert.That(page.GetProperty("Status").GetString(), Is.EqualTo("notObserved"));
    }

    [TestCase(0, 10)]
    [TestCase(169, 10)]
    [TestCase(1, 0)]
    [TestCase(1, 241)]
    public void RejectsInvalidTrendWindowsAndPageSizes(int hours, int limit)
    {
        Assert.ThrowsAsync<ArgumentException>(() => LinuxSavedReports.TrendPageAsync(
            ResourceTrendMetric.Cpu, hours, DateTimeOffset.UnixEpoch, null, limit, CancellationToken.None));
    }

    [TestCase(-3600)]
    [TestCase(-1)]
    [TestCase(60)]
    public void RejectsCursorsOutsideTheWindowOrOffTheMinute(int seconds)
    {
        var end = DateTimeOffset.UnixEpoch;
        Assert.ThrowsAsync<ArgumentException>(() => LinuxSavedReports.TrendPageAsync(
            ResourceTrendMetric.Cpu, 1, end, end.AddSeconds(seconds), 10, CancellationToken.None));
    }

    [Test]
    public async Task ThermalPageReportsPeaksAcrossDeviceChangesWithoutAnAverage()
    {
        var folder = Directory.CreateTempSubdirectory("lnxmon-thermal-page-");
        try
        {
            var path = Path.Combine(folder.FullName, "thermal.json.gz");
            var minute = new DateTimeOffset(DateTimeOffset.UtcNow.Date.AddHours(-1), TimeSpan.Zero);
            var metric = ResourceTrendMetric.CpuTemperature;
            ResourceTrendBucket Bucket(int offset, string device, double temperature) =>
                new(minute.AddMinutes(offset), new Dictionary<ResourceTrendMetric, ResourceTrendValue>
                {
                    [metric] = new(temperature * 10, 10, temperature - 1, temperature, device, ResourceTrendBreak.None)
                    {
                        DeviceId = device, DeviceLabel = device,
                        PeakUtcTicks = minute.AddMinutes(offset).AddSeconds(5).UtcTicks
                    }
                });
            var end = minute.AddMinutes(2);
            await ResourceTrendArchive.SaveAsync(path, new(3, end, [Bucket(0, "sensor-a", 65), Bucket(1, "sensor-b", 75)]),
                CancellationToken.None);
            var page = JsonSerializer.SerializeToElement(await LinuxSavedReports.TrendPageAsync(
                metric, 1, end, null, 1, CancellationToken.None, path));
            var peak = page.GetProperty("Peak");
            Assert.That(page.GetProperty("Aggregation").GetString(), Is.EqualTo("minutePeak"));
            Assert.That(page.GetProperty("TargetsChanged").GetBoolean(), Is.True);
            Assert.That(page.GetProperty("WeightedAverage").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(peak.GetProperty("Average").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(peak.GetProperty("Peak").GetDouble(), Is.EqualTo(75));
            Assert.That(peak.GetProperty("PeakUtc").GetDateTimeOffset(), Is.EqualTo(minute.AddMinutes(1).AddSeconds(5)));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Test]
    public async Task PagingKeepsTheWholeWindowSummaryAndDoesNotRepeatTheCursor()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lnxmon-trend-page-{Guid.NewGuid():N}.json.gz");
        var first = DateTimeOffset.UtcNow.Date.AddHours(-1);
        var start = new DateTimeOffset(first, TimeSpan.Zero);
        var metric = ResourceTrendMetric.Cpu;
        var buckets = new[] { 0, 2, 3 }.Select((minute, index) => new ResourceTrendBucket(start.AddMinutes(minute),
            new Dictionary<ResourceTrendMetric, ResourceTrendValue>
            {
                [metric] = new((index + 1) * 60, 60, index + 1, index + 1, "", ResourceTrendBreak.None)
            })).ToArray();
        try
        {
            await ResourceTrendArchive.SaveAsync(path, new(3, start.AddMinutes(4), buckets), CancellationToken.None);
            var firstPage = await Page(start.AddMinutes(3).AddSeconds(1), null);
            var end = firstPage.GetProperty("UntilUtc").GetDateTimeOffset();
            var cursor = firstPage.GetProperty("NextBeforeUtc").GetDateTimeOffset();
            var previousPage = await Page(end, cursor);

            Assert.Multiple(() =>
            {
                Assert.That(end, Is.EqualTo(start.AddMinutes(4)));
                Assert.That(cursor, Is.EqualTo(start.AddMinutes(2)));
                Assert.That(firstPage.GetProperty("Points").GetArrayLength(), Is.EqualTo(2));
                Assert.That(previousPage.GetProperty("Points")[0].GetProperty("MinuteUtc").GetDateTimeOffset(), Is.EqualTo(start));
                Assert.That(previousPage.GetProperty("NextBeforeUtc").ValueKind, Is.EqualTo(JsonValueKind.Null));
                Assert.That(previousPage.GetProperty("ObservedSeconds").GetDouble(), Is.EqualTo(180));
                Assert.That(previousPage.GetProperty("WeightedAverage").GetDouble(), Is.EqualTo(2));
                Assert.That(previousPage.GetProperty("Peak").GetProperty("Peak").GetDouble(), Is.EqualTo(3));
            });
        }
        finally
        {
            File.Delete(path);
        }

        async Task<JsonElement> Page(DateTimeOffset end, DateTimeOffset? before) =>
            JsonSerializer.SerializeToElement(await LinuxSavedReports.TrendPageAsync(metric, 1, end, before, 2,
                CancellationToken.None, path));
    }
}
