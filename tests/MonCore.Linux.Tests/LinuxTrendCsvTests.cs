using MonCore.Linux;
using MonCore.Monitoring;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

[TestFixture]
public sealed class LinuxTrendCsvTests
{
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
