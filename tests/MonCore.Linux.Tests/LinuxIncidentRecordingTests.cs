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

    [Test]
    public async Task CheckpointRebasesHistoryWithoutCountingRecoveredIntervalsAsLiveUsage()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lnxmon-history-{Guid.NewGuid():N}.lnxincident");
        try
        {
            var session = new MonitorSession(() => throw new InvalidOperationException(),
                () => new SamplingOptions(), action => action(), identityPolicy: ProcessIdentityPolicy.ExactPaths);
            var now = DateTimeOffset.UtcNow;
            var first = Sample(1, 42, 100) with { Timestamp = now.AddSeconds(-3) };
            var second = Sample(2, 42, 200) with { Timestamp = now.AddSeconds(-2) };
            session.Record(first, first);
            session.Record(second, second);
            var store = new LinuxLiveHistoryStore(path);
            await store.SaveAsync(LinuxIncidentRecording.Capture(session, null, CaptureMetric.Cpu));

            var recovered = await store.LoadAsync();
            var restarted = new MonitorSession(() => throw new InvalidOperationException(),
                () => new SamplingOptions(), action => action(), identityPolicy: ProcessIdentityPolicy.ExactPaths);
            foreach (var sample in recovered) restarted.Record(sample);

            Assert.Multiple(() =>
            {
                Assert.That(recovered.Length, Is.EqualTo(2));
                Assert.That(recovered[1].MonotonicTimestamp - recovered[0].MonotonicTimestamp,
                    Is.EqualTo(Stopwatch.Frequency));
                Assert.That(recovered[1].MonotonicTimestamp, Is.LessThan(Stopwatch.GetTimestamp()));
                Assert.That(recovered[1].Processes.Single().Identity, Is.EqualTo(second.Processes.Single().Identity));
                Assert.That(restarted.Usage.MachineBusyTicks, Is.Zero);
                Assert.That(restarted.HasLiveSample, Is.False);
            });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public void RestartRecoveryUsesTheSelectedRetentionWindow()
    {
        var now = DateTimeOffset.UtcNow;
        var clock = 3600 * Stopwatch.Frequency;
        var session = new MonitorSession(() => throw new InvalidOperationException(),
            () => new SamplingOptions(), action => action());
        session.Record(Sample(1, 42, 100) with { Timestamp = now.AddMinutes(-20) });
        session.Record(Sample(2, 42, 100) with { Timestamp = now.AddMinutes(-5) });
        var history = LinuxIncidentRecording.Capture(session, null, CaptureMetric.Cpu);

        Assert.That(LinuxLiveHistoryStore.Recover(history, now, clock, TimeSpan.FromMinutes(30)), Has.Length.EqualTo(2));
        Assert.That(LinuxLiveHistoryStore.Recover(history, now, clock, TimeSpan.FromMinutes(10)), Has.Length.EqualTo(1));
        Assert.That(LinuxLiveHistoryStore.Recover(history, now, clock, TimeSpan.FromMinutes(2)), Is.Empty);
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
