using System.Diagnostics;
using System.Runtime.CompilerServices;
using MonCore.Monitoring;

namespace MonCore.Linux;

public sealed record TcpTrafficReading(ulong SentBytes, ulong ReceivedBytes, double? SentRate, double? ReceivedRate);

public sealed record TcpTrafficSnapshot(bool Available, int ObservedSockets, int UnattributedSockets,
    bool ScanIncomplete, IReadOnlyDictionary<ProcessLifetimeIdentity, TcpTrafficReading> ByProcess,
    IReadOnlyDictionary<string, TcpTrafficReading> ByApp, long Epoch = 0)
{
    // Connection history already bounds the lifetime of each frame and its associated traffic data.
    private static readonly ConditionalWeakTable<NetworkConnectionsFrame, TcpTrafficSnapshot> Snapshots = new();
    public static TcpTrafficSnapshot? For(NetworkConnectionsFrame? frame) =>
        frame is not null && Snapshots.TryGetValue(frame, out var snapshot) ? snapshot : null;
    internal void AttachTo(NetworkConnectionsFrame frame) => Snapshots.Add(frame, this);
}

internal sealed class LinuxTcpTraffic
{
    private const int MaximumTrackedOwners = 4096;
    private readonly Dictionary<Owner, Bytes> _processTotals = [];
    private readonly Dictionary<string, Bytes> _appTotals = new(StringComparer.Ordinal);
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
        var elapsed = (timestamp - _lastTimestamp) / (double)Stopwatch.Frequency;
        var continuous = _lastTimestamp != 0 && elapsed is > 0 and <= 5;
        _lastTimestamp = timestamp;
        var observed = new Dictionary<ulong, Observed>();
        var processRates = new Dictionary<Owner, Bytes>();
        var appRates = new Dictionary<string, Bytes>(StringComparer.Ordinal);
        var missing = 0;
        var limited = false;
        foreach (var socket in sockets)
        {
            if (socket.Protocol != TransportProtocol.Tcp || socket.Remote is null) continue;
            if (!owners.TryGetValue(socket.Inode, out var opening) || opening.Count != 1 ||
                !dump.Sockets.TryGetValue(socket.Inode, out var counters) ||
                !counters.Local.Equals(socket.Local) || !counters.Remote.Equals(socket.Remote))
            {
                missing++;
                continue;
            }

            var owner = Owner.From(opening[0]);
            if ((!_processTotals.ContainsKey(owner) && _processTotals.Count >= MaximumTrackedOwners) ||
                (!_appTotals.ContainsKey(owner.Path) && _appTotals.Count >= MaximumTrackedOwners))
            {
                limited = true;
                missing++;
                continue;
            }

            _processTotals.TryAdd(owner, default);
            _appTotals.TryAdd(owner.Path, default);
            var bytes = new Bytes(counters.Sent, counters.Received);
            if (!observed.TryAdd(counters.Cookie, new Observed(owner, socket.Inode, bytes))) continue;
            if (!continuous || !_previous.TryGetValue(counters.Cookie, out var old) || old.Owner != owner ||
                old.Inode != socket.Inode || bytes.Sent < old.Bytes.Sent || bytes.Received < old.Bytes.Received) continue;
            var delta = new Bytes(bytes.Sent - old.Bytes.Sent, bytes.Received - old.Bytes.Received);
            _processTotals[owner] += delta;
            _appTotals[owner.Path] += delta;
            processRates[owner] = processRates.GetValueOrDefault(owner) + delta;
            appRates[owner.Path] = appRates.GetValueOrDefault(owner.Path) + delta;
        }

        _previous = observed;
        var byProcess = new Dictionary<ProcessLifetimeIdentity, TcpTrafficReading>();
        var byApp = new Dictionary<string, TcpTrafficReading>(StringComparer.Ordinal);
        foreach (var process in owners.Values.SelectMany(list => list).DistinctBy(process => process.Pid))
        {
            var owner = Owner.From(process);
            if (_processTotals.TryGetValue(owner, out var processTotal))
                byProcess[owner.Identity] = Read(processTotal, processRates.TryGetValue(owner, out var processDelta) ? processDelta : null, elapsed);
            if (!byApp.ContainsKey(owner.Path) && _appTotals.TryGetValue(owner.Path, out var appTotal))
                byApp[owner.Path] = Read(appTotal, appRates.TryGetValue(owner.Path, out var appDelta) ? appDelta : null, elapsed);
        }

        var available = dump.Ipv4Complete || dump.Ipv6Complete || dump.Sockets.Count != 0;
        return new TcpTrafficSnapshot(available, observed.Count, missing,
            ownerScanIncomplete || limited || !dump.Ipv4Complete || !dump.Ipv6Complete, byProcess, byApp);
    }

    private static TcpTrafficReading Read(Bytes total, Bytes? delta, double elapsed) =>
        new(total.Sent, total.Received, delta?.Sent / elapsed, delta?.Received / elapsed);

    private readonly record struct Bytes(ulong Sent, ulong Received)
    {
        public static Bytes operator +(Bytes left, Bytes right) =>
            new(Add(left.Sent, right.Sent), Add(left.Received, right.Received));

        private static ulong Add(ulong left, ulong right) => ulong.MaxValue - left < right ? ulong.MaxValue : left + right;
    }

    private readonly record struct Owner(ProcessLifetimeIdentity Identity, string Path)
    {
        internal static Owner From(RawProcess process) => new(
            new ProcessLifetimeIdentity(process.Pid, process.StartMicroseconds, ProcessLifetimeDomain.UnixMicroseconds),
            process.ExecutablePath);
    }

    private readonly record struct Observed(Owner Owner, ulong Inode, Bytes Bytes);
}
