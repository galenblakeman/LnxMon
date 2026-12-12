using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using MonCore.Monitoring;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

[TestFixture]
public sealed class TcpTrafficPeriodTests
{
    private const string Executable = "/usr/bin/example";
    private static readonly ProcessLifetimeIdentity Identity = new(10, 101, ProcessLifetimeDomain.UnixMicroseconds);

    [TestCase(16, 3, 0, 1, 0, true)]
    [TestCase(20, 3, 0, 1, 0, true)]
    [TestCase(20, 3, 0, 1, -5, false)]
    [TestCase(16, 3, 16, 1, 0, false)]
    [TestCase(16, 2, 0, 1, 0, false)]
    [TestCase(8, 3, 0, 1, 0, false)]
    [TestCase(24, 3, 0, 1, 0, false)]
    [TestCase(16, 3, 0, 2, 0, null)]
    public void NetlinkDatagramReportsCompletionOnlyForTheExpectedSuccessfulDump(
        int length, int type, int flags, int sequence, int result, bool? expected)
    {
        var packet = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(packet, (uint)length);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4), (ushort)type);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6), (ushort)flags);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8), (uint)sequence);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(16), result);

        Assert.That(LinuxTcpDiagnostics.ReadDatagram(packet, 1, 2, new()), Is.EqualTo(expected));
    }

    [Test]
    public void PeriodWithoutTheRetainedAnchorDoesNotExposePartialTotals()
    {
        var first = Sample(100, null, epoch: 1);
        var second = Sample(101, 100, epoch: 1, sent: 25);
        var end = Sample(102, 101, epoch: 1, sent: 5);
        var period = TcpTrafficPeriod.Query([first, second], end, 2);
        Assert.That(period.Incomplete, Is.True);
        Assert.That(period.ObservedSeconds, Is.Zero);
        Assert.That(period.ForProcess(Identity), Is.Null);
    }

    [TestCase(60)]
    [TestCase(300)]
    [TestCase(1800)]
    public void IncludesOnlyTheSelectedWindowAndStopsAtTheHistoricalAnchor(int seconds)
    {
        var history = Enumerable.Range(0, 1803)
            .Select(index => Sample(100 + index, index == 0 ? null : 99 + index, epoch: 1, sent: 2)).ToArray();
        var end = history[1800];
        var period = TcpTrafficPeriod.Query(history, end, seconds);

        Assert.Multiple(() =>
        {
            Assert.That(period.ObservedSeconds, Is.EqualTo(seconds));
            Assert.That(period.Incomplete, Is.False);
            Assert.That(period.ForApp(Executable), Is.EqualTo(new TcpTrafficBytes((ulong)seconds * 2, (ulong)seconds * 4)));
            Assert.That(period.ForProcess(Identity), Is.EqualTo(period.ForApp(Executable)));
            Assert.That(period.ForApp("/other"), Is.Null);
        });
    }

    [Test]
    public void SkipsGapsAndOldAccountingRunsAndKeepsVerifiedIntervalsOnBothSidesOfAGap()
    {
        var baseline = Sample(103, null, epoch: 2);
        var beforeGap = Sample(104, 103, epoch: 2, sent: 6);
        var missingBaseline = Sample(106, 104, epoch: 2, sent: 1000);
        var end = Sample(107, 106, epoch: 2, sent: 8);
        var history = new TcpTrafficSnapshot?[]
        {
            Sample(101, null, epoch: 1), Sample(102, 101, epoch: 1, sent: 1000),
            baseline, beforeGap, beforeGap, null, beforeGap, missingBaseline, end,
            Sample(108, 107, epoch: 2, sent: 1000)
        };

        var period = TcpTrafficPeriod.Query(history, end, 60);

        Assert.Multiple(() =>
        {
            Assert.That(period.ObservedSeconds, Is.EqualTo(2));
            Assert.That(period.Incomplete, Is.True);
            Assert.That(period.ForApp(Executable), Is.EqualTo(new TcpTrafficBytes(14, 28)));
        });
    }

    [Test]
    public void ExcludesTheBoundaryIntervalAndIntervalsWithUnavailableBaselines()
    {
        var end = Sample(200, 199, epoch: 1, sent: 0);
        var history = new[]
        {
            Sample(139, null, epoch: 1), Sample(141, 139, epoch: 1, sent: 1000),
            Sample(197, null, epoch: 1) with { Available = false }, Sample(198, 197, epoch: 1, sent: 1000),
            Sample(199, 198, epoch: 1), end
        };

        var period = TcpTrafficPeriod.Query(history, end, 60);

        Assert.Multiple(() =>
        {
            Assert.That(period.ObservedSeconds, Is.EqualTo(2));
            Assert.That(period.Incomplete, Is.True);
            Assert.That(period.ForApp(Executable), Is.EqualTo(new TcpTrafficBytes(0, 0)));
            Assert.That(TcpTrafficPeriod.Query(history, history[2], 60).ForApp(Executable), Is.Null);
        });
    }

    [Test]
    public void CollectorOmitsTheCounterResetAndResumesWithExactByteDeltas()
    {
        var collector = new LinuxTcpTraffic();
        var local = new IPEndPoint(IPAddress.Loopback, 3000);
        var remote = new IPEndPoint(IPAddress.Loopback, 4000);
        var socket = new SocketRecord(5, TransportProtocol.Tcp, local, remote, null);
        var owner = new RawProcess(10, 1, "example", 101, 0, null, null, null, Executable, null);
        var owners = new Dictionary<ulong, List<RawProcess>> { [5] = [owner] };
        TcpTrafficSnapshot Capture(int second, ulong sent) => collector.Record(
            new TcpDiagnosticsDump(new() { [5] = new(5, 13, local, remote, sent, sent * 2) }, true, true),
            [socket], owners, second * Stopwatch.Frequency, ownerScanIncomplete: false);

        var baseline = Capture(100, 100);
        var first = Capture(101, 125);
        var reset = Capture(102, 3);
        var end = Capture(103, 11);
        var period = TcpTrafficPeriod.Query([baseline, first, reset, end], end, 3);

        Assert.Multiple(() =>
        {
            Assert.That(period.ObservedSeconds, Is.EqualTo(3));
            Assert.That(period.Incomplete, Is.True);
            Assert.That(period.ForApp(Executable), Is.EqualTo(new TcpTrafficBytes(33, 66)));
            Assert.That(period.ForProcess(Identity), Is.EqualTo(period.ForApp(Executable)));
            Assert.That(end.ByApp[Executable].SentBytes, Is.EqualTo(33));
            Assert.That(end.ByApp[Executable].SentRate, Is.EqualTo(8));
            Assert.That(reset.ByApp[Executable].SentRate, Is.Null);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void CollectorAdmitsNewOwnersAfterTurnover(bool differentApps)
    {
        var collector = new LinuxTcpTraffic();
        var local = new IPEndPoint(IPAddress.Loopback, 3000);
        var remote = new IPEndPoint(IPAddress.Loopback, 4000);
        var socket = new SocketRecord(5, TransportProtocol.Tcp, local, remote, null);

        string App(int lifetime) => differentApps ? $"{Executable}-{lifetime}" : Executable;
        TcpTrafficSnapshot Capture(int second, int lifetime, ulong sent)
        {
            var owner = new RawProcess(10, 1, "example", lifetime, 0, null, null, null, App(lifetime), null);
            return collector.Record(new(new() { [5] = new(5, (ulong)lifetime, local, remote, sent, sent * 2) }, true, true),
                [socket], new() { [5] = [owner] }, second * Stopwatch.Frequency, ownerScanIncomplete: false);
        }

        Capture(1, 1, 100);
        Capture(2, 1, 125);
        for (var lifetime = 2; lifetime <= 4096; lifetime++)
            Capture(lifetime + 1, lifetime, 100);

        var baseline = Capture(4098, 4097, 100);
        var current = Capture(4099, 4097, 110);
        var identity = new ProcessLifetimeIdentity(10, 4097, ProcessLifetimeDomain.UnixMicroseconds);
        Assert.Multiple(() =>
        {
            Assert.That(baseline.ByProcess.GetValueOrDefault(identity)?.SentRate, Is.Null);
            Assert.That(current.ObservedSockets, Is.EqualTo(1));
            Assert.That(current.UnattributedSockets, Is.Zero);
            Assert.That(current.ScanIncomplete, Is.False);
            Assert.That(current.ByProcess.GetValueOrDefault(identity)?.SentBytes, Is.EqualTo(10UL));
            Assert.That(current.ByProcess.GetValueOrDefault(identity)?.SentRate, Is.EqualTo(10));
            Assert.That(current.ByApp[App(4097)].SentBytes, Is.EqualTo(differentApps ? 10UL : 35UL));
        });
    }

    [Test]
    public void CollectorReportsPartialCoverageWhenConcurrentOwnersExceedCapacity()
    {
        var local = new IPEndPoint(IPAddress.Loopback, 3000);
        var remote = new IPEndPoint(IPAddress.Loopback, 4000);
        var sockets = new List<SocketRecord>();
        var counters = new Dictionary<ulong, TcpSocketCounters>();
        var owners = new Dictionary<ulong, List<RawProcess>>();
        for (var pid = 1; pid <= 4097; pid++)
        {
            var inode = (ulong)pid;
            sockets.Add(new(inode, TransportProtocol.Tcp, local, remote, null));
            counters.Add(inode, new(inode, inode, local, remote, 100, 200));
            owners.Add(inode, [new(pid, 1, "example", pid, 0, null, null, null, Executable, null)]);
        }

        var result = new LinuxTcpTraffic().Record(new(counters, true, true), sockets, owners,
            Stopwatch.Frequency, ownerScanIncomplete: false);

        Assert.That(result.Available, Is.True);
        Assert.That(result.ScanIncomplete, Is.True);
        Assert.That(result.ObservedSockets, Is.EqualTo(4096));
        Assert.That(result.UnattributedSockets, Is.EqualTo(1));
        Assert.That(result.ByProcess, Has.Count.EqualTo(4096));
        Assert.That(result.ByApp.Keys, Is.EqualTo(new[] { Executable }));
    }

    [Test]
    public void CollectorDoesNotAttributeAmbiguousOrMismatchedSocketCounters()
    {
        var collector = new LinuxTcpTraffic();
        var local = new IPEndPoint(IPAddress.Loopback, 3000);
        var remote = new IPEndPoint(IPAddress.Loopback, 4000);
        var wrongRemote = new IPEndPoint(IPAddress.Loopback, 4001);
        var owner = new RawProcess(10, 1, "example", 101, 0, null, null, null, Executable, null);
        var other = owner with { Pid = 11 };
        var sockets = new[]
        {
            new SocketRecord(5, TransportProtocol.Tcp, local, remote, null),
            new SocketRecord(6, TransportProtocol.Tcp, local, remote, null),
            new SocketRecord(7, TransportProtocol.Tcp, local, remote, null)
        };
        var ownership = new Dictionary<ulong, List<RawProcess>> { [5] = [owner], [6] = [owner, other], [7] = [other] };
        TcpTrafficSnapshot Capture(int second, ulong sent) => collector.Record(new TcpDiagnosticsDump(new()
        {
            [5] = new(5, 13, local, remote, sent, sent * 2),
            [6] = new(6, 14, local, remote, sent * 10, 0),
            [7] = new(7, 15, local, wrongRemote, sent * 10, 0)
        }, true, true), sockets, ownership, second * Stopwatch.Frequency, ownerScanIncomplete: false);

        Capture(100, 30);
        var result = Capture(101, 40);
        Assert.That(result.UnattributedSockets, Is.EqualTo(2));
        Assert.That(result.ObservedSockets, Is.EqualTo(1));
        Assert.That(result.ByProcess.Keys, Is.EqualTo(new[] { Identity }));
        Assert.That(result.ByApp[Executable].IntervalBytes, Is.EqualTo(new TcpTrafficBytes(10, 20)));

        var gone = collector.Record(new TcpDiagnosticsDump(new(), true, true), [], new(),
            102 * Stopwatch.Frequency, ownerScanIncomplete: false);
        Assert.That(gone.IntervalIncomplete, Is.True);
        Assert.That(gone.ObservedSockets, Is.Zero);
    }

    private static TcpTrafficSnapshot Sample(int second, int? previous, long epoch, ulong? sent = null)
    {
        var reading = new TcpTrafficReading(9999, 9999, null, null)
        {
            IntervalBytes = sent is { } amount ? new TcpTrafficBytes(amount, amount * 2) : null
        };
        return new TcpTrafficSnapshot(true, 1, 0, false,
            new Dictionary<ProcessLifetimeIdentity, TcpTrafficReading> { [Identity] = reading },
            new Dictionary<string, TcpTrafficReading> { [Executable] = reading }, epoch)
        {
            ObservedAt = second * Stopwatch.Frequency,
            IntervalStart = previous * Stopwatch.Frequency
        };
    }
}
