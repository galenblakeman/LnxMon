using System.Diagnostics;
using MonCore.Linux;
using MonCore.Monitoring;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

[TestFixture]
public sealed class LinuxIncidentRecordingTests
{
    [Test]
    public void SavedIncidentReopensWithSelectedLinuxProcessLifetime()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lnxmon-incident-{Guid.NewGuid():N}.lnxincident");
        try
        {
            var session = new MonitorSession(() => throw new InvalidOperationException(),
                () => new SamplingOptions(), action => action(), identityPolicy: ProcessIdentityPolicy.ExactPaths,
                retainUsageHistory: true);
            var first = Sample(1, 42, 100);
            var second = Sample(2, 42, 200);
            session.Record(first, first);
            session.Record(second, second);

            var captured = LinuxIncidentRecording.Capture(session, second, CaptureMetric.Cpu);
            captured.Save(path);
            var reopened = IncidentRecording.Load(path);

            Assert.Multiple(() =>
            {
                Assert.That(reopened.Observations, Has.Length.EqualTo(2));
                Assert.That(reopened.SelectedIndex, Is.EqualTo(1));
                Assert.That(reopened.Metric, Is.EqualTo(CaptureMetric.Cpu));
                Assert.That(reopened.Observations[1].Sample.Processes.Single().Identity,
                    Is.EqualTo(second.Processes.Single().Identity));
                Assert.That(reopened.Observations[0].Sample.Processes.Single().Identity,
                    Is.EqualTo(first.Processes.Single().Identity));
            });
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    private static MonitorSample Sample(int seconds, int pid, long start) =>
        new(new DateTimeOffset(2026, 12, 7, 12, 0, seconds, TimeSpan.Zero), 50,
            [new ProcessUsage(pid, start, "worker", 50)
            {
                LifetimeDomain = ProcessLifetimeDomain.UnixMicroseconds,
                ImagePath = "/usr/bin/worker"
            }], 0, MonotonicTimestamp: Stopwatch.Frequency * seconds)
        {
            IndependentProcessReadings = true,
            IntervalSeconds = 1,
            IntervalCpuTicks = TimeSpan.TicksPerSecond
        };
}
