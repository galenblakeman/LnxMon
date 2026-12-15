using System.Net;
using System.Text.Json;
using MonCore.Linux;
using MonCore.Monitoring;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

public sealed class LinuxLiveReportTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public void GroupedProcessQueryKeepsCaseDistinctPathsAndDoesNotSearchPrivatePaths()
    {
        var sample = Sample(0, 41, 1, "worker", 90) with
        {
            Processes =
            [
                new ProcessUsage(41, 1, "worker", 90, 10, 900) { ImagePath = "/Private/App" },
                new ProcessUsage(42, 2, "worker", 10, 100, 100) { ImagePath = "/Private/app" }
            ]
        };
        Assert.That(LinuxLiveReports.Processes(sample, "cpu", 5, grouped: true)
            .Select(row => row.Pid), Is.EquivalentTo(new[] { 41, 42 }));
        Assert.That(LinuxLiveReports.Processes(sample, "cpu", 5, "Private", grouped: true), Is.Empty);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void HardwareReportIncludesIdentifiersOnlyOnRequest(bool includeIdentifiers)
    {
        var sample = new MonitorSample(Start, 0, [], 0)
        {
            Resources = new ResourceSample
            {
                DiskName = "fixture-disk", SecondaryDiskName = "", GpuName = "fixture GPU",
                NetworkName = "fixture interface", LinkBitsPerSecond = 1_000_000_000
            }
        };
        var report = JsonSerializer.SerializeToElement(LinuxLiveReports.Hardware(sample, includeIdentifiers));
        Assert.That(report.GetProperty("PrimaryDisk").GetString(), Is.EqualTo("fixture-disk"));
        Assert.That(report.GetProperty("SecondaryDisk").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(report.GetProperty("Gpu").GetString(), Is.EqualTo("fixture GPU"));
        Assert.That(report.GetProperty("NetworkInterface").GetString(), Is.EqualTo("fixture interface"));
        Assert.That(report.GetProperty("LinkBitsPerSecond").GetInt64(), Is.EqualTo(1_000_000_000));
        var identifiers = report.GetProperty("Identifiers");
        Assert.That(identifiers.ValueKind, Is.EqualTo(includeIdentifiers ? JsonValueKind.Object : JsonValueKind.Null));
        if (includeIdentifiers)
            Assert.That(identifiers.TryGetProperty("BoardSerial", out _), Is.True);
    }

    [Test]
    public void DevicesReportSelectsGpuByIdAndHandlesMissingMeterReadings()
    {
        var window = Window(null);
        var empty = JsonSerializer.SerializeToElement(LinuxLiveReports.Devices(window));
        Assert.That(empty.GetProperty("Gpus").GetArrayLength(), Is.Zero);

        var sample = window.Latest with { Resources = new ResourceSample { GpuId = "gpu-2", GpuName = "Shared name" } };
        var meters = new LinuxMeterReadings(Start, null, null, null, null, null, null, null, [],
            [new("gpu-1", "Shared name"), new("gpu-2", "Shared name")]);
        var report = JsonSerializer.SerializeToElement(LinuxLiveReports.Devices(window with { Samples = [sample], Meters = meters }));
        var gpus = report.GetProperty("Gpus");
        Assert.That(gpus.GetArrayLength(), Is.EqualTo(2));
        Assert.That(gpus[0].GetProperty("Selected").GetBoolean(), Is.False);
        Assert.That(gpus[1].GetProperty("Id").GetString(), Is.EqualTo("gpu-2"));
        Assert.That(gpus[1].GetProperty("Selected").GetBoolean(), Is.True);
    }

    [Test]
    public void FindProcessRequiresBothLifetimeTokenAndDomainWhenProvided()
    {
        var worker = new ProcessUsage(42, 100, "worker", 15) { LifetimeDomain = ProcessLifetimeDomain.UnixMicroseconds };
        var sample = new MonitorSample(Start, 15, [worker], 0);
        var domain = ProcessLifetimeDomain.UnixMicroseconds.ToString();

        Assert.That(LinuxLiveReports.FindProcess(sample, 42, null, null)?.Name, Is.EqualTo("worker"));
        Assert.That(LinuxLiveReports.FindProcess(sample, 42, 100, domain)?.StartToken, Is.EqualTo(100));
        Assert.That(LinuxLiveReports.FindProcess(sample, 42, 101, domain), Is.Null);
        Assert.That(LinuxLiveReports.FindProcess(sample, 42, 100, ProcessLifetimeDomain.WindowsFileTime.ToString()), Is.Null);
        Assert.That(LinuxLiveReports.FindProcess(sample, 42, 100, domain.ToLowerInvariant()), Is.Null);
        Assert.That(LinuxLiveReports.FindProcess(sample, 42, 100, "0"), Is.Null);
        Assert.That(LinuxLiveReports.FindProcess(sample, 43, 100, domain), Is.Null);
    }

    [Test]
    [Platform(Include = "Linux")]
    public async Task LiveObserverReceivesAFrameAndStopsOnCancellation()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        MonitorSample? received = null;
        var receivedConnectionSnapshot = false;
        await LinuxLiveReports.ObserveAsync((sample, connections) =>
        {
            received = sample;
            receivedConnectionSnapshot = connections is not null;
            stop.Cancel();
        }, stop.Token);
        Assert.That(received, Is.Not.Null);
        Assert.That(receivedConnectionSnapshot, Is.False);
    }

    [Test]
    public void ConnectionReportFiltersByLifetimeAndKeepsEndpointsOptIn()
    {
        var first = Endpoint(42, 10, 2001);
        var reused = Endpoint(42, 15, 2002);
        var other = Endpoint(44, 12, 2003);
        var frame = new NetworkConnectionsFrame([first, reused, other], NetworkAddressFamilyStatus.Success, new(false, 13))
        {
            UnavailableProcesses = 2,
            Incomplete = true
        };
        var window = Window(frame);

        var hidden = Report(window, 1, false, pid: 42);
        Assert.That(hidden.GetProperty("Matched").GetInt32(), Is.EqualTo(2));
        Assert.That(hidden.GetProperty("Available").GetBoolean(), Is.True);
        Assert.That(hidden.GetProperty("Partial").GetBoolean(), Is.True);
        Assert.That(hidden.GetProperty("UnavailableProcesses").GetInt32(), Is.EqualTo(2));
        var row = hidden.GetProperty("Connections")[0];
        Assert.That(row.GetProperty("LocalEndpoint").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(row.GetProperty("RemoteEndpoint").ValueKind, Is.EqualTo(JsonValueKind.Null));

        var visible = Report(window, 5, true, 42, 15, ProcessLifetimeDomain.UnixMicroseconds.ToString());
        Assert.That(visible.GetProperty("Matched").GetInt32(), Is.EqualTo(1));
        row = visible.GetProperty("Connections")[0];
        Assert.That(row.GetProperty("StartToken").GetInt64(), Is.EqualTo(15));
        Assert.That(row.GetProperty("LocalEndpoint").GetString(), Is.EqualTo("127.0.0.1:2002"));
        Assert.That(row.GetProperty("RemoteEndpoint").GetString(), Is.EqualTo("127.0.0.1:443"));

        var wrongDomain = Report(window, 5, true, 42, 15, "wrong-domain");
        Assert.That(wrongDomain.GetProperty("Matched").GetInt32(), Is.Zero);
        var missingFrame = Report(Window(null), 5, false);
        Assert.That(missingFrame.GetProperty("Available").GetBoolean(), Is.False);
        Assert.That(missingFrame.GetProperty("Partial").GetBoolean(), Is.True);
        Assert.That(missingFrame.GetProperty("Matched").GetInt32(), Is.Zero);
    }

    [Test]
    public void UsageReportRanksBeforeLimitingAndPreservesSessionFields()
    {
        var usage = new UsageLedger(Start, ProcessIdentityPolicy.ExactPaths);
        var first = Sample(0, 40, 1, "Worker", 80);
        var second = Sample(1, 41, 2, "Later worker", 10);
        usage.Add(first);
        usage.Add(second);
        var window = new LinuxLiveWindow([first, second], null, usage, null, null);
        var fresh = JsonSerializer.SerializeToElement(LinuxLiveReports.Usage(window, 1, "WORKER"));
        Assert.That(fresh.GetProperty("Source").GetString(), Is.EqualTo("freshWindow"));
        Assert.That(fresh.GetProperty("ObservedSeconds").GetDouble(), Is.EqualTo(2));
        Assert.That(fresh.GetProperty("Matched").GetInt32(), Is.EqualTo(2));
        Assert.That(fresh.GetProperty("Apps").GetArrayLength(), Is.EqualTo(1));
        Assert.That(fresh.GetProperty("Apps")[0].GetProperty("Name").GetString(), Is.EqualTo("Worker"));

        var archived = JsonSerializer.SerializeToElement(LinuxLiveReports.Usage(usage, 1, null, "last-active",
            Start, second.Timestamp, 2, "fixtureSession"));
        Assert.That(archived.GetProperty("Source").GetString(), Is.EqualTo("fixtureSession"));
        Assert.That(archived.GetProperty("Until").GetDateTimeOffset(), Is.EqualTo(second.Timestamp));
        Assert.That(archived.GetProperty("Apps")[0].GetProperty("Name").GetString(), Is.EqualTo("Later worker"));
        Assert.That(archived.GetProperty("Apps")[0].TryGetProperty("Running", out _), Is.True);
    }

    [TestCase("cpu", 41)]
    [TestCase("memory", 42)]
    [TestCase("io", 41)]
    [TestCase("gpu", 42)]
    [TestCase("threads", 42)]
    [TestCase("handles", 41)]
    public void ProcessReportRanksByRequestedMetric(string sort, int expected)
    {
        var sample = Sample(0, 41, 1, "front", 90) with
        {
            Processes =
            [
                new ProcessUsage(41, 1, "front", 90, 10, 900)
                    { GpuPercent = 5, ThreadCount = 1, HandleCount = 15, ImagePath = "/usr/bin/app" },
                new ProcessUsage(42, 2, "worker", 10, 100, 100)
                    { GpuPercent = 25, ThreadCount = 4, HandleCount = 5, ImagePath = "/usr/bin/app" }
            ]
        };
        Assert.That(LinuxLiveReports.Processes(sample, sort, 1).Single().Pid, Is.EqualTo(expected));
        Assert.That(LinuxLiveReports.Processes(sample, sort, 5, filter: "WORK").Single().Pid, Is.EqualTo(42));
        Assert.That(LinuxLiveReports.Processes(sample, sort, 5, filter: "41").Single().Pid, Is.EqualTo(41));
        Assert.That(LinuxLiveReports.Processes(sample, sort, 5, grouped: true).Single().Members, Is.EqualTo(2));
        Assert.Throws<ArgumentException>(() => LinuxLiveReports.Processes(sample, "unknown", 5));
        Assert.That(LinuxLiveReports.Processes(sample, "unknown", 5, filter: "no matches"), Is.Empty);
    }

    [TestCase("receive", 42)]
    [TestCase("send", 41)]
    [TestCase("received", 41)]
    [TestCase("sent", 42)]
    public void TrafficReportSortsAndOnlyAttachesNamesToMatchingLifetimes(string sort, int expected)
    {
        var sample = Sample(0, 41, 1, "first", 0) with
        {
            Processes =
            [
                new ProcessUsage(41, 1, "first", 0) { LifetimeDomain = ProcessLifetimeDomain.UnixMicroseconds },
                new ProcessUsage(42, 7, "reused PID", 0) { LifetimeDomain = ProcessLifetimeDomain.UnixMicroseconds }
            ]
        };
        var first = sample.Processes[0].Identity;
        var old = new ProcessLifetimeIdentity(42, 2, ProcessLifetimeDomain.UnixMicroseconds);
        var frame = new NetworkConnectionsFrame([], NetworkAddressFamilyStatus.Success, NetworkAddressFamilyStatus.Success);
        new TcpTrafficSnapshot(true, 2, 3, true, new Dictionary<ProcessLifetimeIdentity, TcpTrafficReading>
        {
            [first] = new(100, 800, 90, 20),
            [old] = new(900, 200, 10, 80)
        }, new Dictionary<string, TcpTrafficReading>()).AttachTo(frame);
        var window = new LinuxLiveWindow([sample], frame, new UsageLedger(Start, ProcessIdentityPolicy.ExactPaths), null, null);
        JsonElement Report(int limit, int? pid = null, long? token = null) => JsonSerializer.SerializeToElement(
            LinuxLiveReports.Traffic(window, sort, limit, pid, token, ProcessLifetimeDomain.UnixMicroseconds.ToString()));
        var all = Report(1);
        Assert.That(all.GetProperty("Matched").GetInt32(), Is.EqualTo(2));
        Assert.That(all.GetProperty("Processes")[0].GetProperty("Pid").GetInt32(), Is.EqualTo(expected));
        Assert.That(all.GetProperty("Partial").GetBoolean(), Is.True);

        var row = Report(1, 42, 2).GetProperty("Processes")[0];
        Assert.That(row.GetProperty("Name").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(row.GetProperty("StartToken").GetInt64(), Is.EqualTo(2));
        Assert.That(Report(1, 42, 7).GetProperty("Matched").GetInt32(), Is.Zero);
        Assert.Throws<ArgumentException>(() => LinuxLiveReports.Traffic(window, "unknown", 5));
        var missing = JsonSerializer.SerializeToElement(LinuxLiveReports.Traffic(Window(null), sort, 1));
        Assert.That(missing.GetProperty("Matched").GetInt32(), Is.Zero);
        Assert.That(missing.GetProperty("Available").GetBoolean(), Is.False);
    }

    [Test]
    public async Task ZeroDurationSampleTakesOneBaselineAndHonorsCallerCancellation()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var result = await LinuxLiveReports.SampleAsync(0, deadline.Token);
        Assert.That(result.Samples, Has.Count.EqualTo(1));
        Assert.That(ReferenceEquals(result.Samples[0], result.Latest), Is.True);
        Assert.CatchAsync<OperationCanceledException>(() => LinuxLiveReports.SampleAsync(0, new CancellationToken(true)));
        Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => LinuxLiveReports.SampleAsync(301, deadline.Token));
    }

    private static LinuxLiveWindow Window(NetworkConnectionsFrame? frame) =>
        new([new MonitorSample(Start, 0, [], 0)], frame, new UsageLedger(Start, ProcessIdentityPolicy.ExactPaths), null, null);

    private static JsonElement Report(LinuxLiveWindow window, int limit, bool endpoints,
        int? pid = null, long? token = null, string? domain = null) =>
        JsonSerializer.SerializeToElement(LinuxLiveReports.Connections(window, limit, endpoints, pid, token, domain));

    private static NetworkConnection Endpoint(int pid, long token, int port) =>
        new(pid, token, TransportProtocol.Tcp, new IPEndPoint(IPAddress.Loopback, port),
            new IPEndPoint(IPAddress.Loopback, 443), null)
        { LifetimeDomain = ProcessLifetimeDomain.UnixMicroseconds };

    private static MonitorSample Sample(int second, int pid, long token, string name, double cpu) =>
        new(Start.AddSeconds(second), cpu,
            [new ProcessUsage(pid, token, name, cpu)
            {
                ImagePath = "/usr/bin/" + name,
                LifetimeDomain = ProcessLifetimeDomain.UnixMicroseconds
            }], 0)
        { IndependentProcessReadings = true, IntervalSeconds = 1, IntervalCpuTicks = TimeSpan.TicksPerSecond };
}
