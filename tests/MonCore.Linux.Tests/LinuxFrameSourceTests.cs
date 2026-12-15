using MonCore.Linux;
using MonCore.Monitoring;
using NUnit.Framework;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace MonCore.Linux.Tests;

[TestFixture]
public sealed class LinuxFrameSourceTests
{
    [TestCase(1, TcpState.Established)]
    [TestCase(2, TcpState.SynSent)]
    [TestCase(3, TcpState.SynReceived)]
    [TestCase(4, TcpState.FinWait1)]
    [TestCase(5, TcpState.FinWait2)]
    [TestCase(6, TcpState.TimeWait)]
    [TestCase(7, TcpState.Closed)]
    [TestCase(8, TcpState.CloseWait)]
    [TestCase(9, TcpState.LastAck)]
    [TestCase(10, TcpState.Listen)]
    [TestCase(11, TcpState.Closing)]
    [TestCase(255, null)]
    public void ProcfsTcpStateCodesDecodeWithoutDroppingUnknownStates(int code, TcpState? expected)
    {
        var line = $"0: 0100007F:0050 00000000:0000 {code:X2} 0 0 0 0 0 123";
        Assert.That(LinuxConnectionsReader.TryParse(line, TransportProtocol.Tcp, false, out var socket), Is.True);
        Assert.That(socket, Is.Not.Null);
        Assert.That(socket!.State, Is.EqualTo(expected));
    }

    [Test]
    public void ProcfsSocketRowsDecodeBothAddressFamilies()
    {
        const string ipv4 = "0: 0100007F:0050 00000000:0000 0A 00000000:00000000 00:00000000 00000000 1000 0 123 1";
        const string ipv6 = "0: 00000000000000000000000001000000:1F90 00000000000000000000000001000000:0035 01 00000000:00000000 00:00000000 00000000 1000 0 456 1";

        Assert.That(LinuxConnectionsReader.TryParse(ipv4, TransportProtocol.Tcp, false, out var v4), Is.True);
        Assert.That(LinuxConnectionsReader.TryParse(ipv6, TransportProtocol.Tcp, true, out var v6), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(v4!.Local, Is.EqualTo(new IPEndPoint(IPAddress.Loopback, 80)));
            Assert.That(v4.Remote, Is.Null);
            Assert.That(v4.State, Is.EqualTo(TcpState.Listen));
            Assert.That(v6!.Local, Is.EqualTo(new IPEndPoint(IPAddress.IPv6Loopback, 8080)));
            Assert.That(v6.Remote, Is.EqualTo(new IPEndPoint(IPAddress.IPv6Loopback, 53)));
            Assert.That(v6.State, Is.EqualTo(TcpState.Established));
        });
    }

    [Test]
    public void NativeListenerIsAttributedToItsExactProcessLifetime()
    {
        if (!OperatingSystem.IsLinux()) Assert.Ignore("Requires Linux procfs.");
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            using var source = new LinuxFrameSource();
            var frame = source.Capture(new SamplingOptions());
            var pid = Environment.ProcessId;
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var owner = frame.Full.Processes.Single(process => process.ProcessId == pid);
            var endpoint = frame.Connections!.Connections.Single(connection =>
                connection.ProcessId == pid && connection.Protocol == TransportProtocol.Tcp &&
                connection.LocalEndpoint.Port == port);
            Assert.Multiple(() =>
            {
                Assert.That(frame.Connections.Ipv4.Available, Is.True);
                Assert.That(endpoint.State, Is.EqualTo(TcpState.Listen));
                Assert.That(endpoint.Identity, Is.EqualTo(owner.Identity));
            });
        }
        finally { listener.Stop(); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void NativeTcpTrafficUsesSocketBaselinesAndVerifiedProcessOwners(bool ipv6)
    {
        if (!OperatingSystem.IsLinux() || ipv6 && !Socket.OSSupportsIPv6)
            Assert.Ignore("Requires Linux sockets in the requested address family.");
        var loopback = ipv6 ? IPAddress.IPv6Loopback : IPAddress.Loopback;
        var listener = new TcpListener(loopback, 0);
        listener.Start();
        try
        {
            using var client = new TcpClient(loopback.AddressFamily) { NoDelay = true };
            client.Connect(loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            using var accepted = listener.AcceptTcpClient();
            accepted.NoDelay = true;
            client.ReceiveTimeout = accepted.ReceiveTimeout = 2000;
            var monitoring = new LinuxMonitoringOptions();
            using var source = new LinuxFrameSource(() => monitoring);
            var options = new SamplingOptions();
            var first = source.Capture(options);
            var key = first.Full.Processes.Single(process => process.ProcessId == Environment.ProcessId).Identity;
            var firstTraffic = TcpTrafficSnapshot.For(first.Connections);
            Assert.That(firstTraffic?.Available, Is.True);
            var firstReading = firstTraffic!.ByProcess[key];
            Assert.That(firstReading.SentRate, Is.Null);
            Assert.That(firstReading.ReceivedBytes, Is.Zero);

            var sent = new byte[32_768];
            client.GetStream().Write(sent);
            accepted.GetStream().ReadExactly(new byte[sent.Length]);
            accepted.GetStream().Write(sent.AsSpan(0, 8192));
            client.GetStream().ReadExactly(new byte[8192]);
            Thread.Sleep(120);
            var next = source.Capture(options);
            var traffic = TcpTrafficSnapshot.For(next.Connections);
            Assert.That(traffic?.ByProcess[key].SentBytes, Is.GreaterThanOrEqualTo(40_960UL));
            Assert.That(traffic?.ByProcess[key].ReceivedBytes, Is.GreaterThanOrEqualTo(40_960UL));
            Assert.That(traffic?.ByProcess[key].ReceivedRate, Is.GreaterThan(0));
            var path = next.Full.Processes.Single(process => process.ProcessId == Environment.ProcessId).ImagePath;
            Assert.That(traffic?.ByApp[path].ReceivedBytes, Is.GreaterThanOrEqualTo(40_960UL));

            monitoring = monitoring with { ProcessTraffic = false, TrafficEpoch = 1 };
            var disabled = source.Capture(options);
            Assert.That(TcpTrafficSnapshot.For(disabled.Connections), Is.Null);
            Assert.That(disabled.Connections!.Connections.Any(connection => connection.ProcessId == Environment.ProcessId), Is.True);
            monitoring = monitoring with { ProcessTraffic = true, TrafficEpoch = 2 };
            var restarted = TcpTrafficSnapshot.For(source.Capture(options).Connections)!;
            Assert.That(restarted.Epoch, Is.EqualTo(2));
            Assert.That(restarted.ByProcess[key].ReceivedBytes, Is.Zero);
            Assert.That(restarted.ByProcess[key].ReceivedRate, Is.Null);
        }
        finally { listener.Stop(); }
    }

    [Test]
    public void UnownedSocketIsReportedAsPartialCoverage()
    {
        using var fixture = new ProcFixture();
        fixture.Write(cpuUser: 100, cpuIdle: 900, processCpu: 50, processStart: 200,
            diskReadSectors: 10, networkReceived: 1000);
        fixture.WriteSocketTables();
        using var source = fixture.CreateSource();
        var frame = source.Capture(new SamplingOptions()).Connections!;
        Assert.Multiple(() =>
        {
            Assert.That(frame.Ipv4.Available, Is.True);
            Assert.That(frame.Connections, Is.Empty);
            Assert.That(frame.UnavailableSockets, Is.EqualTo(1));
            Assert.That(frame.PartiallyAvailable, Is.True);
        });
    }

    [Test]
    public void LimitedConnectionScanPublishesAllAttributedSockets()
    {
        var local = new IPEndPoint(IPAddress.Loopback, 80);
        var other = new IPEndPoint(IPAddress.Loopback, 81);
        var process = new RawProcess(42, 1, "worker", 2_000_000, 50, 0, 1, 0, "/fixture/worker", null);
        var frame = LinuxConnectionsReader.BuildFrame(
            [new(1, TransportProtocol.Tcp, local, null, null),
             new(2, TransportProtocol.Tcp, other, null, null),
             new(3, TransportProtocol.Tcp, local, null, null)],
            new() { [1] = [process], [2] = [process] },
            new(true, true, true, true), malformed: 0, unavailableProcesses: 0, scanLimited: true);

        Assert.Multiple(() =>
        {
            Assert.That(frame.Connections.Count(), Is.EqualTo(2));
            Assert.That(frame.UnavailableSockets, Is.EqualTo(1));
            Assert.That(frame.Incomplete, Is.True);
            Assert.That(frame.LimitReached, Is.True);
        });
    }

    [Test]
    public void ConnectionOutputLimitCountsSharedSocketsOncePerOwner()
    {
        var local = new IPEndPoint(IPAddress.Loopback, 80);
        var first = new RawProcess(42, 1, "worker", 2_000_000, 50, 0, 1, 0, "/fixture/worker", null);
        var second = first with { Pid = 43 };
        var sockets = new List<SocketRecord>();
        var owners = new Dictionary<ulong, List<RawProcess>>();
        for (ulong inode = 1; inode <= 8193; inode++)
        {
            sockets.Add(new(inode, TransportProtocol.Tcp, local, null, TcpState.Listen));
            owners[inode] = [first, second];
        }

        var frame = LinuxConnectionsReader.BuildFrame(sockets, owners, new(true, true, true, true),
            malformed: 0, unavailableProcesses: 0, scanLimited: false);

        Assert.That(frame.Connections.Count(connection => connection.ProcessId == first.Pid), Is.EqualTo(8192));
        Assert.That(frame.Connections.Count(connection => connection.ProcessId == second.Pid), Is.EqualTo(8192));
        Assert.That(frame.UnavailableSockets, Is.Zero);
        Assert.That(frame.LimitReached, Is.True);
        Assert.That(frame.Incomplete, Is.True);
    }

    [Test]
    public void ConnectionScanReportsMalformedRowsAndMissingAddressFamily()
    {
        using var fixture = new ProcFixture();
        fixture.Write(100, 900, 50, 200, 10, 1000);
        fixture.WriteSocketTables();
        File.AppendAllText(Path.Combine(fixture.Proc, "net", "tcp"),
            "1: NOTHEX00:0050 00000000:0000 0A 0 0 0 0 0 124\n");
        File.Delete(Path.Combine(fixture.Proc, "net", "tcp6"));
        File.Delete(Path.Combine(fixture.Proc, "net", "udp6"));
        using var source = fixture.CreateSource();
        var frame = source.Capture(new SamplingOptions()).Connections!;

        Assert.That(frame.Ipv4.Available, Is.True);
        Assert.That(frame.Ipv6.Available, Is.False);
        Assert.That(frame.UnavailableSockets, Is.EqualTo(2));
        Assert.That(frame.Incomplete, Is.True);
        Assert.That(frame.LimitReached, Is.False);
    }

    [Test]
    [Platform(Include = "Linux")]
    public void ConnectionScanDeduplicatesDescriptorsAndRejectsChangedProcessIdentity()
    {
        using var fixture = new ProcFixture();
        fixture.Write(100, 900, 50, 200, 10, 1000);
        fixture.WriteSocketTables();
        fixture.AddSocketDescriptors("/fixture/worker");
        var process = new RawProcess(42, 1, "worker", 2_000_000, 50, 0, 1, 0, "/fixture/worker", null);

        var owned = fixture.ReadConnections(process);
        Assert.That(owned.Connections.Single().Identity?.StartToken, Is.EqualTo(process.StartMicroseconds));
        Assert.That(owned.UnavailableSockets, Is.Zero);
        Assert.That(owned.Incomplete, Is.False);

        var changed = fixture.ReadConnections(process with { ExecutablePath = "/fixture/old-worker" });
        Assert.That(changed.Connections, Is.Empty);
        Assert.That(changed.UnavailableProcesses, Is.EqualTo(1));
        Assert.That(changed.UnavailableSockets, Is.EqualTo(1));
        Assert.That(changed.Incomplete, Is.True);
    }

    [Test]
    [Platform(Include = "Linux")]
    public void ProcessParsingDistinguishesMissingOptionalFilesFromMalformedStat()
    {
        using var fixture = new ProcFixture();
        fixture.Write(100, 900, 50, 200, 10, 1000);
        fixture.AddSocketDescriptors("/fixture/worker");
        using var source = fixture.CreateSource(() => new LinuxMonitoringOptions { CollectFileDescriptorCounts = true });

        var stat = File.ReadAllText(Path.Combine(fixture.Proc, "42", "stat")).TrimEnd();
        fixture.ReplaceProcessStat(stat + "  0 0 0\n");
        var complete = source.Capture(new SamplingOptions()).Full.Processes.Single();
        Assert.That(complete.HandleCount, Is.EqualTo(2));
        Assert.That(complete.ImagePath, Is.EqualTo("/fixture/worker"));
        Assert.That(complete.ThreadCount, Is.EqualTo(2));

        fixture.RemoveProcessFile("io");
        fixture.RemoveProcessDescriptors();
        var partial = source.Capture(new SamplingOptions()).Full.Processes.Single();
        Assert.That(partial.HandleCount, Is.Null);
        Assert.That(partial.IoBytesPerSecond, Is.Null);

        fixture.ReplaceProcessStat("42 (worker) S");
        var malformed = source.Capture(new SamplingOptions()).Full;
        Assert.That(malformed.Processes, Is.Empty);
        Assert.That(malformed.UnavailableProcesses, Is.EqualTo(1));
    }

    [Test]
    public void NativeProcfsProducesACompleteInterval()
    {
        if (!OperatingSystem.IsLinux()) Assert.Ignore("Requires Linux procfs.");
        using var source = new LinuxFrameSource();
        var first = source.Capture(new SamplingOptions()).Full;
        Thread.Sleep(1100);
        var second = source.Capture(new SamplingOptions()).Full;
        Assert.Multiple(() =>
        {
            Assert.That(first.TotalCpuPercent, Is.Null);
            Assert.That(second.TotalCpuPercent, Is.InRange(0, 100));
            Assert.That(second.Resources.TotalMemoryBytes, Is.GreaterThan(0));
            Assert.That(second.Processes, Is.Not.Empty);
        });
    }

    [Test]
    public void TwoObservationsProduceNativeResourceAndProcessRates()
    {
        using var fixture = new ProcFixture();
        fixture.Write(cpuUser: 100, cpuIdle: 900, processCpu: 50, processStart: 200,
            diskReadSectors: 10, networkReceived: 1000);
        using var source = fixture.CreateSource();

        var first = source.Capture(new SamplingOptions()).Full;
        Assert.Multiple(() =>
        {
            Assert.That(first.TotalCpuPercent, Is.Null);
            Assert.That(first.Processes.Single().ObservedCpuPercent, Is.Null);
            Assert.That(first.Resources.UsedMemoryBytes, Is.EqualTo(512UL * 1024));
            Assert.That(first.Resources.DiskReadBytesPerSecond, Is.Null);
            Assert.That(first.Resources.DiskBytesPerSecond, Is.Null);
            Assert.That(first.Resources.DiskResponseSeconds, Is.Null);
            Assert.That(first.Resources.CpuKernelPercent, Is.Null);
            Assert.That(first.Resources.ReceivedBytesSinceStart, Is.Zero);
            Assert.That(first.Resources.LinkBitsPerSecond, Is.EqualTo(1_000_000_000));
        });

        fixture.Write(cpuUser: 130, cpuIdle: 970, processCpu: 60, processStart: 200,
            diskReadSectors: 15, networkReceived: 1600);
        var second = source.Capture(new SamplingOptions()).Full;
        var process = second.Processes.Single();
        Assert.Multiple(() =>
        {
            Assert.That(second.TotalCpuPercent, Is.EqualTo(30).Within(0.01));
            Assert.That(second.LogicalProcessorPercents![0], Is.EqualTo(30).Within(0.01));
            Assert.That(process.ObservedCpuPercent, Is.EqualTo(10).Within(0.01));
            Assert.That(process.LifetimeDomain, Is.EqualTo(ProcessLifetimeDomain.UnixMicroseconds));
            Assert.That(process.CreationTicks, Is.EqualTo(2_000_000));
            Assert.That(process.Name, Is.EqualTo("worker) special"));
            Assert.That(process.WorkingSetBytes, Is.EqualTo((ulong)Environment.SystemPageSize * 3));
            Assert.That(second.Resources.DiskReadBytesPerSecond, Is.GreaterThan(0));
            Assert.That(second.Resources.DiskBytesPerSecond,
                Is.EqualTo(second.Resources.DiskReadBytesPerSecond + second.Resources.DiskWriteBytesPerSecond));
            Assert.That(second.Resources.DiskResponseSeconds, Is.EqualTo(0.003).Within(0.000001));
            Assert.That(second.Resources.DiskQueueLength, Is.GreaterThan(0));
            Assert.That(second.Resources.ReceiveBytesPerSecond, Is.GreaterThan(0));
            Assert.That(second.Resources.ReceivedBytesSinceStart, Is.EqualTo(600));
            Assert.That(second.Resources.CpuKernelPercent, Is.Zero);
            Assert.That(source.MeterReadings?.UserCpuPercent, Is.EqualTo(30).Within(0.01));
        });
    }

    [TestCase(null)]
    [TestCase("invalid row\nMemTotal: nope kB\nMemAvailable:\nCached: 128 kB\n")]
    public void MemoryReadRecoversAfterUnavailableCounters(string? meminfo)
    {
        using var fixture = new ProcFixture();
        fixture.Write(100, 900, 50, 200, 10, 1000);
        var path = Path.Combine(fixture.Proc, "meminfo");
        if (meminfo is null)
            File.Delete(path);
        else
            File.WriteAllText(path, meminfo);

        using var source = fixture.CreateSource();
        var unavailable = source.Capture(new SamplingOptions());
        Assert.That(unavailable.Full.Resources.UsedMemoryBytes, Is.Null);

        fixture.Write(130, 970, 60, 200, 15, 1600);
        var recovered = source.Capture(new SamplingOptions());
        Assert.That(recovered.Full.Resources.UsedMemoryBytes, Is.EqualTo(512UL * 1024));
    }

    [TestCase("intr 42\n")]
    [TestCase("cpu invalid 0 0 900\n")]
    public void CpuReadRecoversAfterUnavailableCounters(string stat)
    {
        using var fixture = new ProcFixture();
        fixture.Write(100, 900, 50, 200, 10, 1000);
        File.WriteAllText(Path.Combine(fixture.Proc, "stat"), stat);

        using var source = fixture.CreateSource();
        var unavailable = source.Capture(new SamplingOptions());
        Assert.Multiple(() =>
        {
            Assert.That(unavailable.Error, Is.EqualTo(SamplingError.CpuUnavailable));
            Assert.That(unavailable.Full.TotalCpuPercent, Is.Null);
        });

        fixture.Write(100, 900, 50, 200, 10, 1000);
        Assert.That(source.Capture(new SamplingOptions()).Error, Is.Null);
        fixture.Write(130, 970, 60, 200, 15, 1600);
        var recovered = source.Capture(new SamplingOptions());
        Assert.That(recovered.Full.TotalCpuPercent, Is.EqualTo(30).Within(0.01));
    }

    [Test]
    public void DiskReadReestablishesRateBaselineAfterDiskstatsDisappears()
    {
        using var fixture = new ProcFixture();
        fixture.Write(100, 900, 50, 200, 10, 1000);
        using var source = fixture.CreateSource();
        var options = new SamplingOptions();
        source.Capture(options);

        File.Delete(Path.Combine(fixture.Proc, "diskstats"));
        Assert.That(source.Capture(options).Full.Resources.DiskReadBytesPerSecond, Is.Null);

        fixture.Write(130, 970, 60, 200, 30, 1600);
        Assert.That(source.Capture(options).Full.Resources.DiskReadBytesPerSecond, Is.Null);

        fixture.Write(160, 1040, 70, 200, 35, 2200);
        Assert.That(source.Capture(options).Full.Resources.DiskReadBytesPerSecond, Is.GreaterThan(0));
    }

    [Test]
    public void PidReuseAndCounterRollbackDoNotBorrowRates()
    {
        using var fixture = new ProcFixture();
        fixture.Write(cpuUser: 100, cpuIdle: 900, processCpu: 50, processStart: 200,
            diskReadSectors: 10, networkReceived: 1000);
        using var source = fixture.CreateSource();
        source.Capture(new SamplingOptions());
        fixture.Write(cpuUser: 150, cpuIdle: 950, processCpu: 5, processStart: 300,
            diskReadSectors: 9, networkReceived: 900);

        var second = source.Capture(new SamplingOptions()).Full;
        Assert.Multiple(() =>
        {
            Assert.That(second.Processes.Single().CreationTicks, Is.EqualTo(3_000_000));
            Assert.That(second.Processes.Single().ObservedCpuPercent, Is.Null);
            Assert.That(second.Processes.Single().IoBytesPerSecond, Is.Null);
            Assert.That(second.Resources.DiskReadBytesPerSecond, Is.Null);
            Assert.That(second.Resources.ReceiveBytesPerSecond, Is.Null);
            Assert.That(second.Resources.ReceivedBytesSinceStart, Is.Zero);
        });

        source.Reset();
        Assert.That(source.Capture(new SamplingOptions()).Full.TotalCpuPercent, Is.Null);
    }

    [Test]
    public void CompressedMemoryCombinesZswapAndValidZramAllocations()
    {
        using var fixture = new ProcFixture();
        fixture.Write(100, 900, 50, 200, 10, 1000);
        using var source = fixture.CreateSource();
        Assert.That(source.Capture(new SamplingOptions()).Full.Resources.CompressionStoreBytes, Is.Null);
        fixture.AddCompressedMemory(0, "0 0 invalid");
        Assert.That(source.Capture(new SamplingOptions()).Full.Resources.CompressionStoreBytes, Is.Zero);
        fixture.AddCompressedMemory(5, "24000 13000 4096", "1000 500 1024", "invalid");
        Assert.That(source.Capture(new SamplingOptions()).Full.Resources.CompressionStoreBytes, Is.EqualTo(10240UL));
    }

    [Test]
    public void SelectedDevicesRemainUnavailableWhenMissing()
    {
        using var fixture = new ProcFixture();
        fixture.Write(cpuUser: 100, cpuIdle: 900, processCpu: 50, processStart: 200,
            diskReadSectors: 10, networkReceived: 1000);
        using var source = fixture.CreateSource();
        var sample = source.Capture(new SamplingOptions(PrimaryDrive: "missing", NetworkInterfaceId: "missing")).Full;
        Assert.Multiple(() =>
        {
            Assert.That(sample.Resources.DiskName, Is.Empty);
            Assert.That(sample.Resources.NetworkId, Is.Empty);
            Assert.That(sample.Resources.DiskActivePercent, Is.Null);
            Assert.That(sample.Resources.ReceiveBytesPerSecond, Is.Null);
        });
    }

    [Test]
    public void TwoDistinctDisksCanBeSelectedWithoutBorrowingRatesOnChange()
    {
        using var fixture = new ProcFixture();
        fixture.Write(cpuUser: 100, cpuIdle: 900, processCpu: 50, processStart: 200,
            diskReadSectors: 10, networkReceived: 1000);
        fixture.AddSecondDisk(20);
        using var source = fixture.CreateSource();
        var first = source.Capture(new SamplingOptions()).Full.Resources;
        Assert.Multiple(() =>
        {
            Assert.That(first.DiskName, Is.EqualTo("sda"));
            Assert.That(first.SecondaryDiskName, Is.EqualTo("sdb"));
            Assert.That(first.SecondaryDiskReadBytesPerSecond, Is.Null);
        });

        fixture.Write(cpuUser: 120, cpuIdle: 980, processCpu: 60, processStart: 200,
            diskReadSectors: 15, networkReceived: 1200);
        fixture.AddSecondDisk(30);
        var second = source.Capture(new SamplingOptions(PrimaryDrive: "sda", SecondaryDrive: "sdb")).Full.Resources;
        Assert.Multiple(() =>
        {
            Assert.That(second.DiskReadBytesPerSecond, Is.GreaterThan(0));
            Assert.That(second.SecondaryDiskReadBytesPerSecond, Is.GreaterThan(0));
        });

        var swapped = source.Capture(new SamplingOptions(PrimaryDrive: "sdb", SecondaryDrive: "sda")).Full.Resources;
        Assert.Multiple(() =>
        {
            Assert.That(swapped.DiskReadBytesPerSecond, Is.Null);
            Assert.That(swapped.SecondaryDiskReadBytesPerSecond, Is.Null);
        });
        var duplicated = source.Capture(new SamplingOptions(PrimaryDrive: "sdb", SecondaryDrive: "sdb")).Full.Resources;
        Assert.That(duplicated.SecondaryDiskName, Is.Empty);

        var noSecondary = source.Capture(new SamplingOptions(PrimaryDrive: "sda", SecondaryDrive: "")).Full.Resources;
        Assert.That(noSecondary.DiskName, Is.EqualTo("sda"));
        Assert.That(noSecondary.SecondaryDiskName, Is.Empty);
    }

    [Test]
    public void MountCapacityUsesWholeFilesystemMountsAndDecodesMountInfoPaths()
    {
        var volume = LinuxDiskCapacity.ParseMount(@"11 10 8:1 / /data\040disk rw - ext4 /dev/sda1 rw");
        Assert.Multiple(() =>
        {
            Assert.That(volume?.DeviceNumber, Is.EqualTo("8:1"));
            Assert.That(volume?.Path, Is.EqualTo("/data disk"));
            Assert.That(LinuxDiskCapacity.ParseMount("11 10 8:1 /nested /data rw - ext4 /dev/sda1 rw"), Is.Null);
        });
    }

    [Test]
    public async Task AmdGpuEngineTimeIsDeduplicatedAndSurvivesUsageArchiveReload()
    {
        using var fixture = new ProcFixture();
        fixture.AddAmdGpu();
        using var source = fixture.CreateSource();
        var options = new SamplingOptions();
        fixture.Write(100, 100, 10, 200, 100, 100);
        fixture.WriteGpuClient(100_000_000);
        var first = source.Capture(options).Full;
        Assert.That(first.Processes.Single().GpuPercent, Is.Null);

        fixture.Write(110, 110, 15, 200, 100, 100);
        fixture.WriteGpuClient(120_000_000);
        var next = source.Capture(options).Full;
        Assert.That(next.Processes.Single().GpuPercent * next.IntervalSeconds / 100,
            Is.EqualTo(0.04).Within(0.000001));

        var session = new MonitorSession(() => throw new InvalidOperationException(), () => options,
            action => action(), identityPolicy: ProcessIdentityPolicy.ExactPaths);
        session.Record(first, first);
        session.Record(next, next);
        Assert.That(session.Usage.Apps.Single().GpuSeconds, Is.EqualTo(0.04).Within(0.000001));

        // Keep the interval within one UTC day and account for the archive's 100 ns timestamp precision.
        var archiveEnd = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var archivedSeconds = (archiveEnd - archiveEnd.AddSeconds(-next.IntervalSeconds)).TotalSeconds;
        var expectedArchivedGpuSeconds = 0.04 * archivedSeconds / next.IntervalSeconds;
        var archive = new UsageArchive(TimeZoneInfo.Utc, ProcessIdentityPolicy.ExactPaths, "boot");
        archive.Add(next with { Timestamp = archiveEnd });
        var store = new LinuxUsageArchiveStore(fixture.UsagePath, "boot");
        var day = DateOnly.FromDateTime(archiveEnd.UtcDateTime);
        var savedGpuSeconds = archive.Query(day, day).Period.Apps.Single().GpuSeconds;
        Assert.That(savedGpuSeconds, Is.EqualTo(expectedArchivedGpuSeconds).Within(0.000001));
        await store.SaveAsync(archive.Export());
        var restored = await store.LoadAsync();
        Assert.That(restored.Query(day, day).Period.Apps.Single().GpuSeconds, Is.EqualTo(savedGpuSeconds));

        fixture.Write(112, 112, 16, 200, 100, 100);
        fixture.WriteGpuClient(110_000_000);
        Assert.That(source.Capture(options).Full.Processes.Single().GpuPercent, Is.Null);

        fixture.Write(114, 114, 17, 200, 100, 100);
        fixture.WriteGpuClient(125_000_000);
        var resumed = source.Capture(options).Full;
        Assert.That(resumed.Processes.Single().GpuPercent * resumed.IntervalSeconds / 100,
            Is.EqualTo(0.01).Within(0.000001));

        fixture.Write(120, 120, 1, 201, 100, 100);
        fixture.WriteGpuClient(130_000_000);
        Assert.That(source.Capture(options).Full.Processes.Single().GpuPercent, Is.Null);
    }

    [Test]
    public void AutomaticNetworkFollowsDefaultRouteAndResetsBaselineOnSwitch()
    {
        using var fixture = new ProcFixture();
        fixture.Write(100, 900, 50, 200, 10, 1_000);
        fixture.AddNetworkCounter("wlan0", 10_000);
        fixture.WriteDefaultRoutes(("eth0", 100), ("wlan0", 10));
        using var source = fixture.CreateSource();
        var options = new SamplingOptions();

        var first = source.Capture(options).Full.Resources;
        Assert.That(first.NetworkId, Is.EqualTo("wlan0"));
        Assert.That(source.MeterReadings!.NetworkSelection, Is.EqualTo("Default route"));

        fixture.WriteDefaultRoutes(("eth0", 5), ("wlan0", 10));
        fixture.AppendIpv4Routes(
            "wlan0 00000000 0100007F 0201 0 0 1 00000000", // Rejected even though it has a lower metric.
            "wlan0 00000000 0100007F 0001 0 0 invalid 00000000");
        var switched = source.Capture(options).Full.Resources;
        Assert.That(switched.NetworkId, Is.EqualTo("eth0"));
        Assert.That(switched.ReceiveBytesPerSecond, Is.Null);
        Assert.That(switched.ReceivedBytesSinceStart, Is.Zero);

        var manual = source.Capture(new SamplingOptions(NetworkInterfaceId: "wlan0")).Full.Resources;
        Assert.That(manual.NetworkId, Is.EqualTo("wlan0"));
        Assert.That(source.MeterReadings!.NetworkSelection, Is.Null);
    }

    [Test]
    public void AutomaticNetworkUsesIpv6DefaultAndFallsBackToLocalTraffic()
    {
        using var fixture = new ProcFixture();
        fixture.Write(100, 900, 50, 200, 10, 1_000);
        fixture.AddNetworkCounter("wlan0", 10_000);
        fixture.WriteIpv6Default("eth0");
        using var source = fixture.CreateSource();
        var options = new SamplingOptions();
        Assert.That(source.Capture(options).Full.Resources.NetworkId, Is.EqualTo("eth0"));
        Assert.That(source.MeterReadings!.NetworkSelection, Is.EqualTo("Default route"));

        fixture.Write(101, 901, 51, 200, 10, 1_000);
        fixture.AddNetworkCounter("wlan0", 20_000);
        fixture.WriteIpv6Default(null);
        Assert.That(source.Capture(options).Full.Resources.NetworkId, Is.EqualTo("wlan0"));
        Assert.That(source.MeterReadings!.NetworkSelection, Is.EqualTo("Recent traffic"));
    }

    private sealed class ProcFixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "LnxMon-tests-" + Guid.NewGuid().ToString("N"));
        public string Proc => Path.Combine(_root, "proc");
        private string Sys => Path.Combine(_root, "sys");

        public ProcFixture()
        {
            Directory.CreateDirectory(Path.Combine(Proc, "net"));
            Directory.CreateDirectory(Path.Combine(Proc, "42"));
            Directory.CreateDirectory(Path.Combine(Sys, "block", "sda"));
            var network = Directory.CreateDirectory(Path.Combine(Sys, "class", "net", "eth0"));
            File.WriteAllText(Path.Combine(network.FullName, "speed"), "1000\n");
        }

        public void AddCompressedMemory(ulong zswapKiB, params string[] zramStats)
        {
            File.AppendAllText(Path.Combine(Proc, "meminfo"), $"Zswap: {zswapKiB} kB\n");
            for (var index = 0; index < zramStats.Length; index++)
            {
                var disk = Directory.CreateDirectory(Path.Combine(Sys, "block", $"zram{index}"));
                File.WriteAllText(Path.Combine(disk.FullName, "mm_stat"), zramStats[index]);
            }
        }

        public void AddNetworkCounter(string id, ulong received) =>
            File.AppendAllText(Path.Combine(Proc, "net", "dev"),
                $"{id}: {received} 0 0 0 0 0 0 0 2000 0 0 0 0 0 0 0\n");

        public void WriteDefaultRoutes(params (string Interface, int Metric)[] routes) =>
            File.WriteAllLines(Path.Combine(Proc, "net", "route"),
                routes.Select(route => $"{route.Interface}\t00000000\t0100007F\t0003\t0\t0\t{route.Metric}\t00000000"));

        public void AppendIpv4Routes(params string[] routes) =>
            File.AppendAllLines(Path.Combine(Proc, "net", "route"), routes);

        public void WriteIpv6Default(string? id)
        {
            const string zero = "00000000000000000000000000000000";
            File.WriteAllText(Path.Combine(Proc, "net", "ipv6_route"), id is null ? "" :
                $"{zero} 00 {zero} 00 fe800000000000000000000000000001 00000400 00000000 00000000 00000003 {id}\n");
        }

        public LinuxFrameSource CreateSource(Func<LinuxMonitoringOptions>? monitoring = null) => new(Proc, Sys, 100, monitoring);

        public void ReplaceProcessStat(string content) => File.WriteAllText(Path.Combine(Proc, "42", "stat"), content);

        public void RemoveProcessFile(string name) => File.Delete(Path.Combine(Proc, "42", name));

        public void RemoveProcessDescriptors() => Directory.Delete(Path.Combine(Proc, "42", "fd"), recursive: true);

        public string UsagePath => Path.Combine(_root, "usage.json");

        public void AddAmdGpu()
        {
            var card = Directory.CreateDirectory(Path.Combine(Sys, "class", "drm", "card0"));
            var device = Directory.CreateDirectory(Path.Combine(Sys, "devices", "0000:01:00.0"));
            Directory.CreateSymbolicLink(Path.Combine(card.FullName, "device"), device.FullName);
            Directory.CreateSymbolicLink(Path.Combine(device.FullName, "driver"), "amdgpu");
        }

        public void WriteGpuClient(ulong nanoseconds)
        {
            var info = Directory.CreateDirectory(Path.Combine(Proc, "42", "fdinfo")).FullName;
            var text = $"drm-driver:\tamdgpu\ndrm-pdev:\t0000:01:00.0\ndrm-client-id:\t9\n" +
                $"drm-engine-gfx:\t{nanoseconds} ns\ndrm-engine-compute:\t{nanoseconds} ns\n";
            File.WriteAllText(Path.Combine(info, "3"), text);
            File.WriteAllText(Path.Combine(info, "4"), text);
        }


        public void AddSocketDescriptors(string executable)
        {
            var process = Path.Combine(Proc, "42");
            var descriptors = Directory.CreateDirectory(Path.Combine(process, "fd"));
            File.CreateSymbolicLink(Path.Combine(process, "exe"), executable);
            File.CreateSymbolicLink(Path.Combine(descriptors.FullName, "3"), "socket:[123]");
            File.CreateSymbolicLink(Path.Combine(descriptors.FullName, "4"), "socket:[123]");
        }

        public NetworkConnectionsFrame ReadConnections(RawProcess process) =>
            new LinuxConnectionsReader(Proc, 100).Read(
                new Dictionary<int, RawProcess> { [process.Pid] = process }, 0, new LinuxMonitoringOptions());

        public void WriteSocketTables()
        {
            File.WriteAllText(Path.Combine(Proc, "net", "tcp"),
                "sl local_address rem_address st tx_queue rx_queue tr tm->when retrnsmt uid timeout inode\n" +
                "0: 0100007F:0050 00000000:0000 0A 00000000:00000000 00:00000000 00000000 1000 0 123 1\n");
            foreach (var name in new[] { "udp", "tcp6", "udp6" })
                File.WriteAllText(Path.Combine(Proc, "net", name), "sl local_address rem_address st inode\n");
        }

        public void AddSecondDisk(ulong readSectors)
        {
            Directory.CreateDirectory(Path.Combine(Sys, "block", "sdb"));
            File.AppendAllText(Path.Combine(Proc, "diskstats"),
                $"8 16 sdb 1 0 {readSectors} 0 0 0 10 0 0 10 0 0 0 0\n");
        }

        public void Write(ulong cpuUser, ulong cpuIdle, ulong processCpu, long processStart,
            ulong diskReadSectors, ulong networkReceived)
        {
            var cpu = $"cpu {cpuUser} 0 0 {cpuIdle} 0 0 0 0 0 0";
            File.WriteAllText(Path.Combine(Proc, "stat"), cpu + "\n" + cpu.Replace("cpu ", "cpu0 ") + "\n");
            File.WriteAllText(Path.Combine(Proc, "meminfo"),
                "MemTotal: 1024 kB\nMemAvailable: 512 kB\nCached: 128 kB\n");
            File.WriteAllText(Path.Combine(Proc, "diskstats"),
                $"8 0 sda {diskReadSectors} 0 {diskReadSectors} {diskReadSectors * 3} 0 0 10 0 0 10 {diskReadSectors * 4} 0 0 0\n");
            File.WriteAllText(Path.Combine(Proc, "net", "dev"),
                $"Inter-| Receive | Transmit\n face |bytes packets errs drop fifo frame compressed multicast|bytes packets errs drop fifo colls carrier compressed\neth0: {networkReceived} 0 0 0 0 0 0 0 2000 0 0 0 0 0 0 0\n");
            var fields = Enumerable.Repeat("0", 22).ToArray();
            fields[0] = "S";
            fields[1] = "1";
            fields[11] = processCpu.ToString();
            fields[12] = "0";
            fields[17] = "2";
            fields[19] = processStart.ToString();
            fields[21] = "3";
            File.WriteAllText(Path.Combine(Proc, "42", "stat"),
                $"42 (worker) special) {string.Join(' ', fields)}\n");
            File.WriteAllText(Path.Combine(Proc, "42", "io"), "read_bytes: 100\nwrite_bytes: 50\n");
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }
}
