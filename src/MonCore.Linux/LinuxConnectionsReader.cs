using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using MonCore.Monitoring;

namespace MonCore.Linux;

/// <summary>Reads procfs TCP/UDP tables and associates socket inodes with verified process lifetimes.</summary>
internal sealed class LinuxConnectionsReader(string procRoot, long clockTicksPerSecond)
{
    private readonly LinuxTcpTraffic _tcpTraffic = new();
    private (bool Enabled, long Epoch) _trafficSettings;
    private const int MaximumEndpoints = 16_384;
    private const int MaximumProcesses = 4_096;
    private const int MaximumDescriptors = 32_768;
    private static readonly TimeSpan MaximumDuration = TimeSpan.FromMilliseconds(250);

    public NetworkConnectionsFrame Read(IReadOnlyDictionary<int, RawProcess> processes, int unavailableProcesses, LinuxMonitoringOptions monitoring)
    {
        var started = Stopwatch.GetTimestamp();
        var sockets = new List<SocketRecord>();
        var malformed = 0;
        var limited = false;
        var tcp4 = ReadTable("tcp", TransportProtocol.Tcp, false, sockets, ref malformed, ref limited);
        var udp4 = ReadTable("udp", TransportProtocol.Udp, false, sockets, ref malformed, ref limited);
        var tcp6 = ReadTable("tcp6", TransportProtocol.Tcp, true, sockets, ref malformed, ref limited);
        var udp6 = ReadTable("udp6", TransportProtocol.Udp, true, sockets, ref malformed, ref limited);
        var socketInodes = sockets.Select(socket => socket.Inode).ToHashSet();
        var owners = new Dictionary<ulong, List<RawProcess>>();
        var processCount = 0;
        var descriptorCount = 0;

        // The current process is always readable and should be represented even under a short scan budget.
        foreach (var process in processes.Values.OrderByDescending(process => process.Pid == Environment.ProcessId))
        {
            if (++processCount > MaximumProcesses || Stopwatch.GetElapsedTime(started) >= MaximumDuration)
            {
                limited = true;
                break;
            }
            if (process.ExecutablePath.Length == 0) continue;
            var fdPath = Path.Combine(procRoot, process.Pid.ToString(CultureInfo.InvariantCulture), "fd");
            var seen = new HashSet<ulong>();
            var readable = true;
            try
            {
                foreach (var fd in Directory.EnumerateFileSystemEntries(fdPath))
                {
                    if (++descriptorCount > MaximumDescriptors || Stopwatch.GetElapsedTime(started) >= MaximumDuration)
                    {
                        limited = true;
                        break;
                    }
                    string? target;
                    try { target = new FileInfo(fd).LinkTarget; }
                    catch (IOException) { continue; }
                    catch (UnauthorizedAccessException) { continue; }
                    if (target is not null && TrySocketInode(target, out var inode) && socketInodes.Contains(inode))
                        seen.Add(inode);
                }
            }
            catch (IOException) { readable = false; }
            catch (UnauthorizedAccessException) { readable = false; }

            if (!readable)
            {
                unavailableProcesses++;
                continue;
            }
            if (seen.Count == 0) { if (limited) break; continue; }
            // A PID can exit or exec during the descriptor scan. Publish nothing from that pass.
            if (ReadIdentity(process.Pid) != process.StartMicroseconds ||
                ReadExecutable(process.Pid) != process.ExecutablePath)
            {
                unavailableProcesses++;
                continue;
            }
            foreach (var inode in seen)
            {
                if (!owners.TryGetValue(inode, out var list)) owners.Add(inode, list = []);
                list.Add(process);
            }
            if (limited) break;
        }

        var result = new List<NetworkConnection>();
        var unmatched = malformed;
        foreach (var socket in sockets)
        {
            if (!owners.TryGetValue(socket.Inode, out var list))
            {
                unmatched++;
                continue;
            }
            foreach (var owner in list)
            {
                if (result.Count >= MaximumEndpoints) { limited = true; break; }
                result.Add(new NetworkConnection(owner.Pid, owner.StartMicroseconds, socket.Protocol,
                    socket.Local, socket.Remote, socket.State)
                { LifetimeDomain = ProcessLifetimeDomain.UnixMicroseconds });
            }
            if (limited) break;
        }

        var ipv4 = tcp4 || udp4;
        var ipv6 = tcp6 || udp6;
        var frame = new NetworkConnectionsFrame(result, new(ipv4), new(ipv6))
        {
            LifetimeDomain = ProcessLifetimeDomain.UnixMicroseconds,
            ObservedMonotonicTimestamp = Stopwatch.GetTimestamp(),
            Incomplete = !tcp4 || !udp4 || !tcp6 || !udp6 || unavailableProcesses > 0 || unmatched > 0 || limited,
            UnavailableProcesses = unavailableProcesses,
            UnavailableSockets = unmatched,
            LimitReached = limited
        };
        var trafficSettings = (monitoring.ProcessTraffic, monitoring.TrafficEpoch);
        if (trafficSettings != _trafficSettings)
        {
            _tcpTraffic.Reset();
            _trafficSettings = trafficSettings;
        }
        if (monitoring.ProcessTraffic && procRoot == "/proc")
        {
            var traffic = LinuxTcpDiagnostics.Read();
            var snapshot = _tcpTraffic.Record(traffic, sockets, owners, Stopwatch.GetTimestamp(),
                !tcp4 || !tcp6 || unavailableProcesses > 0 || limited);
            (snapshot with { Epoch = monitoring.TrafficEpoch }).AttachTo(frame);
        }
        return frame;
    }

    private bool ReadTable(string name, TransportProtocol protocol, bool ipv6,
        List<SocketRecord> sockets, ref int malformed, ref bool limited)
    {
        try
        {
            foreach (var line in File.ReadLines(Path.Combine(procRoot, "net", name)).Skip(1))
            {
                if (sockets.Count >= MaximumEndpoints) { limited = true; break; }
                if (TryParse(line, protocol, ipv6, out var socket))
                {
                    // TIME_WAIT and other inode-zero entries have no process file descriptor.
                    if (socket is not null) sockets.Add(socket);
                }
                else malformed++;
            }
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    internal static bool TryParse(string line, TransportProtocol protocol, bool ipv6, out SocketRecord? socket)
    {
        socket = null;
        var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 10 || !TryEndpoint(fields[1], ipv6, out var local) ||
            !TryEndpoint(fields[2], ipv6, out var remote) ||
            !ulong.TryParse(fields[9], NumberStyles.None, CultureInfo.InvariantCulture, out var inode) ||
            !byte.TryParse(fields[3], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var state)) return false;
        if (inode == 0) return true;
        var hasRemote = remote.Port != 0 || !remote.Address.Equals(ipv6 ? IPAddress.IPv6Any : IPAddress.Any);
        socket = new SocketRecord(inode, protocol, local, hasRemote ? remote : null,
            protocol == TransportProtocol.Tcp ? TcpStateOf(state) : null);
        return true;
    }

    private static bool TryEndpoint(string encoded, bool ipv6, out IPEndPoint endpoint)
    {
        endpoint = new IPEndPoint(IPAddress.None, 0);
        var separator = encoded.LastIndexOf(':');
        if (separator < 0 || !ushort.TryParse(encoded[(separator + 1)..], NumberStyles.HexNumber,
                CultureInfo.InvariantCulture, out var port)) return false;
        var address = encoded[..separator];
        if (address.Length != (ipv6 ? 32 : 8)) return false;
        byte[] bytes;
        try { bytes = Convert.FromHexString(address); }
        catch (FormatException) { return false; }
        // procfs prints IPv4 and each 32-bit IPv6 word in host byte order.
        for (var i = 0; i < bytes.Length; i += 4) Array.Reverse(bytes, i, 4);
        endpoint = new IPEndPoint(new IPAddress(bytes), port);
        return true;
    }

    private static TcpState? TcpStateOf(byte state) => state switch
    {
        1 => TcpState.Established,
        2 => TcpState.SynSent,
        3 => TcpState.SynReceived,
        4 => TcpState.FinWait1,
        5 => TcpState.FinWait2,
        6 => TcpState.TimeWait,
        7 => TcpState.Closed,
        8 => TcpState.CloseWait,
        9 => TcpState.LastAck,
        10 => TcpState.Listen,
        11 => TcpState.Closing,
        _ => null
    };

    private static bool TrySocketInode(string target, out ulong inode)
    {
        inode = 0;
        return target.StartsWith("socket:[", StringComparison.Ordinal) && target.EndsWith(']') &&
               ulong.TryParse(target.AsSpan(8, target.Length - 9), NumberStyles.None,
                   CultureInfo.InvariantCulture, out inode);
    }

    private long? ReadIdentity(int pid) => LinuxProcReader.ReadStartMicroseconds(procRoot, pid, clockTicksPerSecond);

    private string? ReadExecutable(int pid)
    {
        try { return new FileInfo(Path.Combine(procRoot, pid.ToString(CultureInfo.InvariantCulture), "exe")).LinkTarget; }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}

internal sealed record SocketRecord(ulong Inode, TransportProtocol Protocol, IPEndPoint Local,
    IPEndPoint? Remote, TcpState? State);
