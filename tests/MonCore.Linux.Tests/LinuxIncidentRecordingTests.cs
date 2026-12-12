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
    public void DesktopIncidentPreservesHistoricalActivityAndRemainsReadableByMonCore()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lnxmon-activity-{Guid.NewGuid():N}.lnxincident");
        try
        {
            var first = Sample(1, 42, 100);
            var second = Sample(2, 42, 200);
            var owner = first.Processes.Single();
            var endpoint = new NetworkConnection(owner.ProcessId, owner.CreationTicks, TransportProtocol.Tcp,
                System.Net.IPEndPoint.Parse("127.0.0.1:8080"), System.Net.IPEndPoint.Parse("[::1]:9000"), null)
            { LifetimeDomain = owner.LifetimeDomain };
            var frame = new NetworkConnectionsFrame([endpoint], NetworkAddressFamilyStatus.Success, new(false, 13))
            { Incomplete = true, UnavailableProcesses = 2 };
            var reading = new TcpTrafficReading(100, 200, 10, null);
            var unrelated = owner with { ImagePath = "/tmp/unrelated" };
            var stale = new ProcessLifetimeIdentity(owner.ProcessId, owner.CreationTicks + 1, owner.LifetimeDomain);
            Assert.That(IncidentTraffic.Capture(frame, [owner]), Is.Null);
            new TcpTrafficSnapshot(true, 1, 2, true,
                new Dictionary<ProcessLifetimeIdentity, TcpTrafficReading> { [owner.Identity] = reading, [stale] = reading },
                new Dictionary<string, TcpTrafficReading> { [owner.ImagePath] = reading, [unrelated.ImagePath] = reading }).AttachTo(frame);
            var traffic = IncidentTraffic.Capture(frame, [owner])!;
            Assert.That(traffic.Processes.Select(process => process.Identity), Is.EqualTo(new[] { owner.Identity }));
            Assert.That(traffic.Apps.Keys, Is.EqualTo(new[] { owner.ImagePath }));
            var service = new LinuxService("worker.service", "loaded", "active", "running", "Worker")
            { MainProcess = owner.Identity };
            var snapshot = new IncidentServiceSnapshot(first.Timestamp, new([service], null, "partial"),
                new([new LinuxServiceJob(1, service.Unit, "start", "running")], null));
            var activity = new IncidentActivity([new(0, frame, traffic)],
                [new(0, 0, snapshot), new(1, 0, null)]);
            var recording = new IncidentRecording(IncidentRecording.CurrentVersion, Stopwatch.Frequency,
                [new(first, null, [owner], [], []), new(second, null, [], [], [])], CaptureMetric.Cpu, 0);
            DesktopIncidentFile.Save(path, recording, activity);

            var (saved, restored) = DesktopIncidentFile.Load(path);
            var connection = restored.RestoreConnections(saved).Single();
            var services = restored.ServicesAt(0, 0)!;
            Assert.Multiple(() =>
            {
                Assert.That(IncidentRecording.Load(path).Observations, Has.Length.EqualTo(2));
                Assert.That(connection.Sample.MonotonicTimestamp, Is.EqualTo(first.MonotonicTimestamp));
                Assert.That(connection.Connections!.Connections.Single(), Is.EqualTo(endpoint));
                Assert.That(connection.Connections.PartiallyAvailable, Is.True);
                Assert.That(connection.Owners.Single().Identity, Is.EqualTo(owner.Identity));
                Assert.That(restored.Connections.Single().Traffic!.Restore().ByProcess[owner.Identity], Is.EqualTo(reading));
                Assert.That(services.Inventory.Services.Single().MainProcess, Is.EqualTo(owner.Identity));
                Assert.That(services.Jobs.Jobs.Single().Unit, Is.EqualTo(service.Unit));
                Assert.That(restored.ServicesAt(1, 0), Is.Null);
                Assert.That(restored.ServicesAt(0, 1), Is.Null);
            });

            Assert.Throws<IOException>(() => DesktopIncidentFile.Save(path, recording, activity, overwrite: false));
            Assert.That(DesktopIncidentFile.Load(path).Activity.Connections, Has.Length.EqualTo(1));
            recording.Save(path);
            Assert.That(DesktopIncidentFile.Load(path).Activity, Is.EqualTo(IncidentActivity.Empty));
        }
        finally
        {
            File.Delete(path);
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

    [TestCase(CaptureMetric.PrimaryDisk, "primary")]
    [TestCase(CaptureMetric.PrimaryDiskLatency, "primary")]
    [TestCase(CaptureMetric.PrimaryDiskTemperature, "primary")]
    [TestCase(CaptureMetric.SecondaryDisk, "secondary")]
    [TestCase(CaptureMetric.SecondaryDiskLatency, "secondary")]
    [TestCase(CaptureMetric.SecondaryDiskTemperature, "secondary")]
    [TestCase(CaptureMetric.Network, "network-id")]
    [TestCase(CaptureMetric.Gpu, "gpu-id")]
    [TestCase(CaptureMetric.GpuTemperature, "gpu-id")]
    [TestCase(CaptureMetric.Cpu, null)]
    [TestCase(CaptureMetric.ApplicationNetwork, null)]
    public void CaptureDeviceTracksOnlyDeviceSpecificMetrics(CaptureMetric metric, string? expected)
    {
        var sample = Sample(1, 42, 100) with
        {
            Resources = new ResourceSample
            {
                DiskName = "primary", SecondaryDiskName = "secondary",
                NetworkId = "network-id", NetworkName = "friendly network",
                GpuId = "gpu-id", GpuName = "friendly GPU"
            }
        };
        var reader = LinuxIncidentRecording.CaptureDeviceSelector(metric);
        Assert.That(reader?.Invoke(sample), Is.EqualTo(expected));
        Assert.That(reader is null, Is.EqualTo(expected is null));
    }

    [TestCase(CaptureMetric.Process, CaptureMetric.Cpu)]
    [TestCase(CaptureMetric.ApplicationCpu, CaptureMetric.Cpu)]
    [TestCase(CaptureMetric.ServiceCpu, CaptureMetric.Cpu)]
    [TestCase(CaptureMetric.ApplicationMemory, CaptureMetric.Memory)]
    [TestCase(CaptureMetric.ServiceMemory, CaptureMetric.Memory)]
    [TestCase(CaptureMetric.ApplicationNetwork, CaptureMetric.Network)]
    [TestCase(CaptureMetric.ServiceNetwork, CaptureMetric.Network)]
    [TestCase(CaptureMetric.SecondaryDiskLatency, CaptureMetric.SecondaryDiskLatency)]
    public void CaptureTimelineUsesTheEquivalentAggregateForTargetedMetrics(CaptureMetric metric, CaptureMetric expected) =>
        Assert.That(LinuxIncidentRecording.TimelineMetric(metric), Is.EqualTo(expected));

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
