using System.Text.Json;
using MonCore.Linux;
using MonCore.Monitoring;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

[TestFixture]
public sealed class LinuxTrendPageTests
{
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
