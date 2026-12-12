using System.Diagnostics;
using System.Runtime.CompilerServices;
using MonCore.Monitoring;

namespace MonCore.Linux;

public sealed record TcpTrafficReading(ulong SentBytes, ulong ReceivedBytes, double? SentRate, double? ReceivedRate)
{
    internal TcpTrafficBytes? IntervalBytes { get; init; }
}

public sealed record TcpTrafficSnapshot(bool Available, int ObservedSockets, int UnattributedSockets,
    bool ScanIncomplete, IReadOnlyDictionary<ProcessLifetimeIdentity, TcpTrafficReading> ByProcess,
    IReadOnlyDictionary<string, TcpTrafficReading> ByApp, long Epoch = 0)
{
    internal long ObservedAt { get; init; }
    internal long? IntervalStart { get; init; }
    internal bool IntervalIncomplete { get; init; }

    // Connection history already bounds the lifetime of each frame and its associated traffic data.
    private static readonly ConditionalWeakTable<NetworkConnectionsFrame, TcpTrafficSnapshot> Snapshots = new();
    public static TcpTrafficSnapshot? For(NetworkConnectionsFrame? frame) =>
        frame is not null && Snapshots.TryGetValue(frame, out var snapshot) ? snapshot : null;
    internal void AttachTo(NetworkConnectionsFrame frame) => Snapshots.Add(frame, this);
}

internal sealed class LinuxTcpTraffic
{
    private const int MaximumTrackedOwners = 4096;
    private readonly Dictionary<Owner, TcpTrafficBytes> _processTotals = [];
    private readonly Dictionary<string, TcpTrafficBytes> _appTotals = new(StringComparer.Ordinal);
    private Dictionary<ulong, Observed> _previous = [];
    private long _lastTimestamp;

    internal void Reset()
    {
        _previous.Clear();
        _processTotals.Clear();
        _appTotals.Clear();
        _lastTimestamp = 0;
    }

    internal TcpTrafficSnapshot Record(TcpDiagnosticsDump dump, IReadOnlyList<SocketRecord> sockets,
        Dictionary<ulong, List<RawProcess>> owners, long timestamp, bool ownerScanIncomplete)
    {
        var previousTimestamp = _lastTimestamp;
        var elapsed = (timestamp - previousTimestamp) / (double)Stopwatch.Frequency;
        var continuous = previousTimestamp != 0 && elapsed is > 0 and <= 5;
        _lastTimestamp = timestamp;
        MakeRoomForOwners(owners);
        var interval = new TrafficInterval(continuous);
        foreach (var socket in sockets)
        {
            if (socket.Protocol != TransportProtocol.Tcp || socket.Remote is null) continue;
            if (MatchSocket(socket, dump, owners) is not { } match)
            {
                interval.Missing++;
                continue;
            }
            TrackSocket(socket.Inode, match.Owner, match.Counters, interval);
        }

        var disappeared = _previous.Keys.Any(cookie => !interval.Observed.ContainsKey(cookie));
        _previous = interval.Observed;
        var (byProcess, byApp) = ProjectReadings(owners, interval, elapsed);
        var available = dump.Ipv4Complete || dump.Ipv6Complete || dump.Sockets.Count != 0;
        return new TcpTrafficSnapshot(available, interval.Observed.Count, interval.Missing,
            ownerScanIncomplete || interval.Limited || !dump.Ipv4Complete || !dump.Ipv6Complete, byProcess, byApp)
        {
            ObservedAt = timestamp,
            IntervalStart = continuous ? previousTimestamp : null,
            IntervalIncomplete = interval.Discontinuity || disappeared
        };
    }

    private void MakeRoomForOwners(Dictionary<ulong, List<RawProcess>> owners)
    {
        // Each socket can add at most one process and one app. Avoid scanning owners for capacity
        // while both dictionaries have room for every socket in the scan.
        if (_processTotals.Count + owners.Count <= MaximumTrackedOwners &&
            _appTotals.Count + owners.Count <= MaximumTrackedOwners)
            return;

        var current = owners.Values.SelectMany(processes => processes).Select(Owner.From).ToHashSet();
        ReclaimCapacity(_processTotals, current);
        ReclaimCapacity(_appTotals, current.Select(owner => owner.Path).ToHashSet(StringComparer.Ordinal));
    }

    private static void ReclaimCapacity<TKey>(Dictionary<TKey, TcpTrafficBytes> totals, HashSet<TKey> current)
        where TKey : notnull
    {
        if (totals.Count + current.Count(owner => !totals.ContainsKey(owner)) <= MaximumTrackedOwners)
            return;

        // Keep totals for owners visible in this scan, including apps whose processes have changed.
        foreach (var owner in totals.Keys.Where(owner => !current.Contains(owner)).ToArray())
            totals.Remove(owner);
    }

    private sealed class TrafficInterval(bool continuous)
    {
        internal bool Continuous { get; } = continuous;
        internal readonly Dictionary<ulong, Observed> Observed = [];
        internal readonly Dictionary<Owner, TcpTrafficBytes> ProcessDeltas = [];
        internal readonly Dictionary<string, TcpTrafficBytes> AppDeltas = new(StringComparer.Ordinal);
        internal int Missing;
        internal bool Limited;
        internal bool Discontinuity;
    }

    private static (Owner Owner, TcpSocketCounters Counters)? MatchSocket(SocketRecord socket, TcpDiagnosticsDump dump,
        Dictionary<ulong, List<RawProcess>> owners)
    {
        if (!owners.TryGetValue(socket.Inode, out var opening) || opening.Count != 1 ||
            !dump.Sockets.TryGetValue(socket.Inode, out var counters) ||
            !counters.Local.Equals(socket.Local) || !counters.Remote.Equals(socket.Remote)) return null;
        return (Owner.From(opening[0]), counters);
    }

    private void TrackSocket(ulong inode, Owner owner, TcpSocketCounters counters, TrafficInterval interval)
    {
        if (!CanTrackOwner(owner))
        {
            interval.Limited = true;
            interval.Missing++;
            return;
        }

        _processTotals.TryAdd(owner, default);
        _appTotals.TryAdd(owner.Path, default);
        var observed = new Observed(owner, inode, new TcpTrafficBytes(counters.Sent, counters.Received));
        if (!interval.Observed.TryAdd(counters.Cookie, observed)) return;
        if (ReadDelta(counters.Cookie, observed, interval.Continuous) is not { } delta)
        {
            interval.Discontinuity = true;
            return;
        }

        _processTotals[owner] += delta;
        _appTotals[owner.Path] += delta;
        interval.ProcessDeltas[owner] = interval.ProcessDeltas.GetValueOrDefault(owner) + delta;
        interval.AppDeltas[owner.Path] = interval.AppDeltas.GetValueOrDefault(owner.Path) + delta;
    }

    private bool CanTrackOwner(Owner owner) =>
        (_processTotals.Count < MaximumTrackedOwners || _processTotals.ContainsKey(owner)) &&
        (_appTotals.Count < MaximumTrackedOwners || _appTotals.ContainsKey(owner.Path));

    private TcpTrafficBytes? ReadDelta(ulong cookie, Observed current, bool continuous)
    {
        if (!continuous || !_previous.TryGetValue(cookie, out var old) || old.Owner != current.Owner ||
            old.Inode != current.Inode || current.Bytes.Sent < old.Bytes.Sent || current.Bytes.Received < old.Bytes.Received)
            return null;
        return new TcpTrafficBytes(current.Bytes.Sent - old.Bytes.Sent, current.Bytes.Received - old.Bytes.Received);
    }

    private (Dictionary<ProcessLifetimeIdentity, TcpTrafficReading> ByProcess, Dictionary<string, TcpTrafficReading> ByApp)
        ProjectReadings(Dictionary<ulong, List<RawProcess>> owners, TrafficInterval interval, double elapsed)
    {
        var byProcess = new Dictionary<ProcessLifetimeIdentity, TcpTrafficReading>();
        var byApp = new Dictionary<string, TcpTrafficReading>(StringComparer.Ordinal);
        foreach (var process in owners.Values.SelectMany(list => list).DistinctBy(process => process.Pid))
        {
            var owner = Owner.From(process);
            if (_processTotals.TryGetValue(owner, out var processTotal))
                byProcess[owner.Identity] = Read(processTotal,
                    interval.ProcessDeltas.TryGetValue(owner, out var processDelta) ? processDelta : null, elapsed);
            if (!byApp.ContainsKey(owner.Path) && _appTotals.TryGetValue(owner.Path, out var appTotal))
                byApp[owner.Path] = Read(appTotal,
                    interval.AppDeltas.TryGetValue(owner.Path, out var appDelta) ? appDelta : null, elapsed);
        }
        return (byProcess, byApp);
    }

    private static TcpTrafficReading Read(TcpTrafficBytes total, TcpTrafficBytes? delta, double elapsed) =>
        new(total.Sent, total.Received, delta?.Sent / elapsed, delta?.Received / elapsed) { IntervalBytes = delta };

    private readonly record struct Owner(ProcessLifetimeIdentity Identity, string Path)
    {
        internal static Owner From(RawProcess process) => new(
            new ProcessLifetimeIdentity(process.Pid, process.StartMicroseconds, ProcessLifetimeDomain.UnixMicroseconds),
            process.ExecutablePath);
    }

    private readonly record struct Observed(Owner Owner, ulong Inode, TcpTrafficBytes Bytes);
}
