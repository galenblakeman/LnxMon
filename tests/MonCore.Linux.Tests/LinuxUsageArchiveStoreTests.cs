using MonCore.Linux;
using MonCore.Monitoring;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

[TestFixture]
public sealed class LinuxUsageArchiveStoreTests
{
    [Test]
    public async Task SavedDaysSurviveRestartWithoutInventingUnobservedTime()
    {
        var directory = Path.Combine(Path.GetTempPath(), "lnxmon-usage-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(directory, "usage.json");
        try
        {
            var archive = new UsageArchive(TimeZoneInfo.Utc, ProcessIdentityPolicy.ExactPaths, "boot-one");
            archive.Add(Sample(2026, 12, 1, 42, 1));
            archive.Add(Sample(2026, 12, 3, 43, 2));
            await new LinuxUsageArchiveStore(path, "boot-one").SaveAsync(archive.Export());

            var restored = await new LinuxUsageArchiveStore(path, "boot-two").LoadAsync();
            var first = restored.Query(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 1));
            var week = restored.Query(new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 7));

            Assert.Multiple(() =>
            {
                Assert.That(first.ObservedSeconds, Is.EqualTo(1));
                Assert.That(week.ObservedSeconds, Is.EqualTo(2));
                Assert.That(first.Period.Apps.Single().CpuTicks, Is.GreaterThan(0));
                Assert.That(week.Period.Apps.Single().CpuTicks, Is.EqualTo(first.Period.Apps.Single().CpuTicks * 2));
                Assert.That(restored.Export().Days.All(day => day.Totals.Lifetimes.Count == 0), Is.True);
            });
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [TestCase("cpu-time", null, 2, "worker")]
    [TestCase("last-active", null, 2, "later")]
    [TestCase("io", "ORK", 1, "worker")]
    [TestCase("gpu-time", "ORK", 1, "worker")]
    [TestCase("processes", "ORK", 1, "worker")]
    public async Task UsageReportFiltersAndRanksBeforeApplyingPageLimit(string sort, string? filter, int matched, string leader)
    {
        var folder = Directory.CreateTempSubdirectory("lnxmon-usage-report-");
        try
        {
            var day = new DateOnly(2026, 12, 1);
            var path = Path.Combine(folder.FullName, "usage.json");
            var store = new LinuxUsageArchiveStore(path);
            var archive = new UsageArchive(TimeZoneInfo.Utc, ProcessIdentityPolicy.ExactPaths, store.LifetimeEpoch);
            var early = Sample(2026, 12, 1, 42, 1);
            var later = early with
            {
                Timestamp = early.Timestamp.AddSeconds(1),
                Processes = [new ProcessUsage(43, 2, "later", 10)
                {
                    LifetimeDomain = ProcessLifetimeDomain.UnixMicroseconds,
                    ImagePath = "/usr/bin/later"
                }]
            };
            archive.Add(early);
            archive.Add(later);
            await store.SaveAsync(archive.Export());

            var report = System.Text.Json.JsonSerializer.SerializeToElement(
                await LinuxSavedReports.UsageAsync(day, day, 1, CancellationToken.None, path, filter, sort));
            Assert.That(report.GetProperty("Status").GetString(), Is.EqualTo("ok"));
            Assert.That(report.GetProperty("Matched").GetInt32(), Is.EqualTo(matched));
            Assert.That(report.GetProperty("Apps").GetArrayLength(), Is.EqualTo(1));
            Assert.That(report.GetProperty("Apps")[0].GetProperty("Name").GetString(), Is.EqualTo(leader));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Test]
    public async Task UsageReportDistinguishesMissingAndUnreadableArchivesAndRejectsInvalidDates()
    {
        var folder = Directory.CreateTempSubdirectory("lnxmon-usage-status-");
        try
        {
            var path = Path.Combine(folder.FullName, "usage.json");
            var day = new DateOnly(2026, 12, 1);
            async Task<string?> Status() => System.Text.Json.JsonSerializer.SerializeToElement(
                await LinuxSavedReports.UsageAsync(day, day, 1, CancellationToken.None, path)).GetProperty("Status").GetString();

            Assert.That(await Status(), Is.EqualTo("notObserved"));
            await File.WriteAllTextAsync(path, "{malformed");
            Assert.That(await Status(), Is.EqualTo("unavailable"));
            Assert.ThrowsAsync<ArgumentException>(() => LinuxSavedReports.UsageAsync(day.AddDays(1), day, 1, CancellationToken.None, path));
            Assert.ThrowsAsync<ArgumentException>(() => LinuxSavedReports.UsageAsync(day, day.AddDays(35), 1, CancellationToken.None, path));
            Assert.ThrowsAsync<ArgumentException>(() => LinuxSavedReports.UsageAsync(null, DateOnly.MaxValue, 1, CancellationToken.None, path));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    private static MonitorSample Sample(int year, int month, int day, int pid, long start) =>
        new(new DateTimeOffset(year, month, day, 12, 0, 0, TimeSpan.Zero), 50,
            [new ProcessUsage(pid, start, "worker", 50) {
                LifetimeDomain = ProcessLifetimeDomain.UnixMicroseconds,
                ImagePath = "/usr/bin/worker"
            }], 0)
        {
            IndependentProcessReadings = true,
            IntervalSeconds = 1,
            IntervalCpuTicks = TimeSpan.TicksPerSecond
        };
}
