using MonCore.Linux;
using MonCore.Monitoring;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

public sealed class LinuxRecentBackgroundHistoryTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Test]
    public void BackgroundFillsClosedPeriodWithoutOverwritingDesktopOrLeavingWarmupGap()
    {
        var restored = Sample(2);
        var warmup = Sample(9, gap: true);
        var live = Sample(10);
        MonitorSample[] desktop = [restored, warmup, live, Sample(11)];
        MonitorSample[] background = [Sample(2), Sample(4), Sample(6), Sample(8), Sample(10)];

        var result = LinuxRecentBackgroundHistory.FillChartGap(desktop, background, restored.Timestamp, live.Timestamp);

        Assert.That(result, Is.EqualTo(new[] { restored, background[1], background[2], background[3], live, desktop[3] }));
    }

    [Test]
    public void BackfillKeepsCollectorAndDesktopGapsWhenCoverageStopsEarly()
    {
        var restored = Sample(2);
        var warmup = Sample(13, gap: true);
        var live = Sample(14);
        MonitorSample[] desktop = [restored, warmup, live];
        MonitorSample[] background = [Sample(4), Sample(6, gap: true), Sample(8)];

        var result = LinuxRecentBackgroundHistory.FillChartGap(desktop, background, restored.Timestamp, live.Timestamp);

        Assert.That(result, Is.EqualTo(new[] { restored, background[0], background[1], background[2], warmup, live }));
    }

    private static MonitorSample Sample(int second, bool gap = false) =>
        new(Start.AddSeconds(second), gap ? null : 10, [], 0, IsGap: gap);
}
