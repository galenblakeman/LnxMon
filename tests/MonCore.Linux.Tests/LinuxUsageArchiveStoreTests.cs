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
