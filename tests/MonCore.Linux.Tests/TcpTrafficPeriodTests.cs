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
