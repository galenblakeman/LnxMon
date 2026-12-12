using MonCore.Linux;
using MonCore.Monitoring;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

[TestFixture]
public sealed class LinuxTrendCsvTests
{
    [Test]
    [SetCulture("fr-FR")]
    public void ProbeExportIncludesEachTargetAndLeavesMissingLatencyBlank()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lnxmon-probes-{Guid.NewGuid():N}.csv");
        try
        {
            var empty = new ResourceTrendBucket(DateTimeOffset.UnixEpoch, new Dictionary<ResourceTrendMetric, ResourceTrendValue>());
            var observed = empty with
            {
                NetworkProbes =
                [
                    new("fixture.local", 2, 1, 0, 5, 3),
                    new("timeout.local", 0, 1, 1, 0, null)
                ]
            };
            LinuxTrendCsv.Write(path, [empty, observed], null);
            Assert.That(File.ReadAllLines(path), Is.EqualTo(new[]
            {
                "minute_utc,target,replies,timeouts,unavailable,average_round_trip_ms,peak_round_trip_ms",
                "1970-01-01T00:00:00.0000000Z,\"fixture.local\",2,1,0,2.5,3",
                "1970-01-01T00:00:00.0000000Z,\"timeout.local\",0,1,1,,"
            }));
        }
        finally { File.Delete(path); }
    }

    [Test]
    [SetCulture("fr-FR")]
    public void ResourceExportUsesInvariantNumbersAndQuotesDeviceLabels()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lnxmon-trends-{Guid.NewGuid():N}.csv");
        try
        {
            var reading = new ResourceTrendValue(5, 2, 1, 4, "disk", ResourceTrendBreak.None)
            {
                DeviceId = "sdk",
                DeviceLabel = "=device,\"label\""
            };
            var bucket = new ResourceTrendBucket(DateTimeOffset.UnixEpoch,
                new Dictionary<ResourceTrendMetric, ResourceTrendValue>
                {
                    [ResourceTrendMetric.PrimaryDiskActive] = reading
                });
            LinuxTrendCsv.Write(path, [bucket], ResourceTrendMetric.PrimaryDiskActive);
            var rows = File.ReadAllLines(path);
            Assert.That(rows, Has.Length.EqualTo(2));
            Assert.That(rows[1],
                Is.EqualTo(""""1970-01-01T00:00:00.0000000Z,PrimaryDiskActive,"sdk","'=device,""label""",2.5,1,4,2,None""""));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
