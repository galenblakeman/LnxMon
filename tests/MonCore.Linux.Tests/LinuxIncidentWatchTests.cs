using System.Diagnostics;
using MonCore.Linux;
using MonCore.Monitoring;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

public sealed class LinuxIncidentWatchTests
{
    [Test]
    public void NetworkCaptureKeepsTheHighestRateProcessesAndMarksDroppedRows()
    {
        var sample = new MonitorSample(DateTimeOffset.UnixEpoch, 0, [], 0, MonotonicTimestamp: 1234);
        var session = Guid.NewGuid();
        var readings = Enumerable.Range(1, 101).ToDictionary(pid =>
            new ProcessLifetimeIdentity(pid, pid + 100, ProcessLifetimeDomain.UnixMicroseconds),
            pid => new TcpTrafficReading(ulong.MaxValue, ulong.MaxValue, pid, null));
        var traffic = new TcpTrafficSnapshot(true, 101, 0, false, readings, new Dictionary<string, TcpTrafficReading>());

        Assert.That(LinuxIncidentWatch.CaptureTraffic(sample, null, session), Is.Null);
        var frame = LinuxIncidentWatch.CaptureTraffic(sample, traffic, session)!;
        Assert.That(frame.CounterSessionId, Is.EqualTo(session));
        Assert.That(frame.TimestampQpc, Is.EqualTo(sample.MonotonicTimestamp));
        Assert.That(frame.Processes.Select(process => process.ProcessId), Is.EqualTo(Enumerable.Range(2, 100).Reverse()));
        Assert.That(frame.Processes[0].SentBytes, Is.EqualTo(long.MaxValue));
        Assert.That(frame.Processes[0].ReceivedBytes, Is.EqualTo(long.MaxValue));
        Assert.That(frame.Processes[0].Identity.Domain, Is.EqualTo(ProcessLifetimeDomain.UnixMicroseconds));
        Assert.That(frame.Quality, Is.EqualTo(ProcessNetworkQuality.Incomplete));

        var unavailable = traffic with { Available = false, UnattributedSockets = 1, ByProcess = new Dictionary<ProcessLifetimeIdentity, TcpTrafficReading>() };
        Assert.That(LinuxIncidentWatch.CaptureTraffic(sample, unavailable, session)!.Quality,
            Is.EqualTo(ProcessNetworkQuality.Incomplete | ProcessNetworkQuality.Unavailable));
    }

    [Test]
    public void ApplicationCpuMatchesTheExecutablePathAndRequiresValidReadings()
    {
        var first = new ProcessUsage(42, 100, "worker", 5) { ImagePath = "/opt/worker" };
        var second = new ProcessUsage(43, 100, "worker", 10) { ImagePath = "/opt/worker" };
        var unrelated = new ProcessUsage(44, 100, "worker", 50) { ImagePath = "/tmp/worker" };
        var sample = new MonitorSample(DateTimeOffset.UnixEpoch, 65, [first, second, unrelated], 0)
            { LogicalProcessorPercents = [0, 0, 0, 0] };
        var rule = new CaptureRuleSetting(CaptureMetric.ApplicationCpu, true, 5, 1) { Target = "/opt/worker" };

        Assert.That(LinuxIncidentWatch.TargetValue(rule, sample, null, null), Is.EqualTo(60));
        Assert.That(LinuxIncidentWatch.TargetValue(rule, sample with
            { Processes = [first, second with { CpuAvailable = false }, unrelated] }, null, null), Is.Null);
    }

    [Test]
    public void ApplicationNetworkUsesTheLargerSummedDirectionAndRequiresBothDirections()
    {
        var first = new ProcessUsage(42, 100, "worker", 0) { ImagePath = "/opt/helper" };
        var second = new ProcessUsage(43, 100, "other-name", 0) { ImagePath = "/tmp/worker" };
        var sample = new MonitorSample(DateTimeOffset.UnixEpoch, 0, [first, second], 0);
        var rule = new CaptureRuleSetting(CaptureMetric.ApplicationNetwork, true, 1, 1) { Target = "worker" };
        var readings = new Dictionary<ProcessLifetimeIdentity, TcpTrafficReading>
        {
            [first.Identity] = new(0, 0, 1_000_000, 600_000),
            [second.Identity] = new(0, 0, 250_000, 1_400_000)
        };
        var traffic = new TcpTrafficSnapshot(true, 2, 0, false, readings, new Dictionary<string, TcpTrafficReading>());

        Assert.That(LinuxIncidentWatch.TargetValue(rule, sample, null, null), Is.Null);
        Assert.That(LinuxIncidentWatch.TargetValue(rule, sample, null, traffic), Is.EqualTo(16));
        readings[second.Identity] = readings[second.Identity] with { ReceivedRate = null };
        Assert.That(LinuxIncidentWatch.TargetValue(rule, sample, null, traffic), Is.Null);
    }

    [TestCase(5, 20, 1, "captureLimit")]
    [TestCase(5, 5, 0, "deadline")]
    [TestCase(90, 20, 0, "deadline")]
    public async Task WatchSavesOnlyAfterThresholdAndFollowUp(double threshold, int sampleCount, int count, string reason)
    {
        var folder = Directory.CreateTempSubdirectory("lnxmon-watch-test-");
        try
        {
            var options = LinuxWatchOptions.Create(folder.FullName, "cpu", threshold, 1, 30, 1);
            var progress = new List<LinuxWatchResult>();
            var result = await LinuxIncidentWatch.RunWithSamplerAsync(options, progress.Add, CancellationToken.None,
                "focused.lnxincident", (observe, token, _) =>
                {
                    for (int second = 1; second <= sampleCount && !token.IsCancellationRequested; second++)
                    {
                        var sample = new MonitorSample(DateTimeOffset.UnixEpoch.AddSeconds(second), 50, [], 0,
                            MonotonicTimestamp: Stopwatch.Frequency * second) { IntervalSeconds = 1 };
                        observe(sample, null);
                    }
                    return Task.CompletedTask;
                });

            Assert.That(result.Reason, Is.EqualTo(reason));
            Assert.That(result.SavedCount, Is.EqualTo(count));
            Assert.That(progress, Has.Count.EqualTo(count));
            Assert.That(File.Exists(Path.Combine(folder.FullName, "focused.lnxincident")), Is.EqualTo(count == 1));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [TestCase(true, 1)]
    [TestCase(false, 0)]
    public async Task ServiceWatchUsesTheResolvedProcessLifetime(bool matchingLifetime, int expectedCount)
    {
        var folder = Directory.CreateTempSubdirectory("lnxmon-service-watch-");
        try
        {
            var options = LinuxWatchOptions.Create(folder.FullName, "servicememory", 5, 1, 30, 1,
                "worker.service", user: true);
            var process = new ProcessUsage(42, 100, "worker", 0, 32 * 1024 * 1024)
                { LifetimeDomain = ProcessLifetimeDomain.UnixMicroseconds };
            var resolved = matchingLifetime
                ? process.Identity
                : new ProcessLifetimeIdentity(42, 101, ProcessLifetimeDomain.UnixMicroseconds);
            string? requestedUnit = null;
            bool requestedUser = false;
            var result = await LinuxIncidentWatch.RunWithSamplerAsync(options, _ => { }, CancellationToken.None,
                "service.lnxincident", (observe, token, _) =>
                {
                    for (int second = 1; second <= 20 && !token.IsCancellationRequested; second++)
                        observe(new MonitorSample(DateTimeOffset.UnixEpoch.AddSeconds(second), 0, [process], 0,
                            MonotonicTimestamp: Stopwatch.Frequency * second) { IntervalSeconds = 1 }, null);
                    return Task.CompletedTask;
                },
                (unit, user, _) =>
                {
                    requestedUnit = unit;
                    requestedUser = user;
                    return Task.FromResult<ProcessLifetimeIdentity?>(resolved);
                });

            Assert.That(requestedUnit, Is.EqualTo("worker.service"));
            Assert.That(requestedUser, Is.True);
            Assert.That(result.SavedCount, Is.EqualTo(expectedCount));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
