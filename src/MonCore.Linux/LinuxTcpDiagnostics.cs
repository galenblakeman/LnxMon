using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace MonCore.Linux;

/// <summary>Read-only NETLINK_SOCK_DIAG dumps of TCP_INFO and socket identity in the current network namespace.</summary>
internal static class LinuxTcpDiagnostics
{
    private const int Netlink = 16, SockDiag = 4, DatagramNonBlockCloseOnExec = 0x80802;
    private const ushort DiagByFamily = 20, Done = 3, Error = 2;
    private const int DumpInterrupted = 0x10;
    private const int MaximumSockets = 16_384;
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(60);

    internal static TcpDiagnosticsDump Read()
    {
        if (!BitConverter.IsLittleEndian) return new([], false, false);
        var fd = Open(Netlink, DatagramNonBlockCloseOnExec, SockDiag);
        if (fd < 0) return new([], false, false);
        try
        {
            var buffer = new byte[65_536];
            var sockets = new Dictionary<ulong, TcpSocketCounters>();
            var started = Stopwatch.GetTimestamp();
            var ipv4 = ReadFamily(fd, 2, 1, buffer, sockets, started);
            var ipv6 = ReadFamily(fd, 10, 2, buffer, sockets, started);
            return new(sockets, ipv4, ipv6);
        }
        finally { Close(fd); }
    }

    private static bool ReadFamily(int fd, byte family, uint sequence, byte[] buffer,
        Dictionary<ulong, TcpSocketCounters> sockets, long started)
    {
        if (Stopwatch.GetElapsedTime(started) >= Budget) return false;
        var request = new byte[72]; // nlmsghdr (16) + inet_diag_req_v2 (56)
        BinaryPrimitives.WriteUInt32LittleEndian(request, (uint)request.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(4), DiagByFamily);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(6), 0x301); // REQUEST | DUMP
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(8), sequence);
        request[16] = family;
        request[17] = 6; // TCP
        request[18] = 2; // INET_DIAG_INFO
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(20), uint.MaxValue & ~(1u << 10)); // Exclude listeners
        request.AsSpan(64, 8).Fill(0xff); // No cookie restriction
        var kernel = new byte[12];
        kernel[0] = Netlink;
        if (SendTo(fd, request, (nuint)request.Length, 0, kernel, (uint)kernel.Length) != request.Length) return false;

        var poll = new PollDescriptor { File = fd, Events = 1 }; // POLLIN
        while (Budget - Stopwatch.GetElapsedTime(started) is { Ticks: > 0 } remaining)
        {
            if (Poll(ref poll, 1, Math.Max(1, (int)remaining.TotalMilliseconds)) <= 0) return false;
            var read = Receive(fd, buffer, (nuint)buffer.Length, 0x20); // MSG_TRUNC reports full datagram size
            if (read <= 0 || read > buffer.Length) return false;
            if (ReadDatagram(buffer.AsSpan(0, (int)read), sequence, family, sockets) is { } complete)
                return complete;
        }
        return false;
    }

    internal static bool? ReadDatagram(ReadOnlySpan<byte> data, uint sequence, byte family, Dictionary<ulong, TcpSocketCounters> sockets)
    {
        while (data.Length >= 16)
        {
            var length = BinaryPrimitives.ReadUInt32LittleEndian(data);
            if (length < 16 || length > data.Length) return false;
            var type = BinaryPrimitives.ReadUInt16LittleEndian(data[4..]);
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(data[6..]);
            var messageSequence = BinaryPrimitives.ReadUInt32LittleEndian(data[8..]);
            if (messageSequence == sequence)
            {
                if ((flags & DumpInterrupted) != 0 || type == Error) return false;
                if (type == Done)
                    return length == 16 || length >= 20 && BinaryPrimitives.ReadInt32LittleEndian(data[16..]) == 0;
                if (type == DiagByFamily && TryReadSocket(data[16..(int)length], family, out var socket))
                {
                    if (sockets.Count >= MaximumSockets) return false;
                    sockets[socket.Inode] = socket;
                }
            }
            var aligned = ((int)length + 3) & ~3;
            if (aligned > data.Length) break;
            data = data[aligned..];
        }
        return null;
    }

    internal static bool TryReadSocket(ReadOnlySpan<byte> data, byte family, out TcpSocketCounters socket)
    {
        socket = default;
        const int DiagMessageBytes = 72;
        if (family is not (2 or 10) || data.Length < DiagMessageBytes || data[0] != family) return false;
        var inode = BinaryPrimitives.ReadUInt32LittleEndian(data[68..]);
        var cookie = BinaryPrimitives.ReadUInt64LittleEndian(data[44..]);
        if (inode == 0 || cookie == ulong.MaxValue) return false;
        var addrBytes = family == 2 ? 4 : 16;
        var local = new IPEndPoint(new IPAddress(data.Slice(8, addrBytes)), BinaryPrimitives.ReadUInt16BigEndian(data[4..]));
        var remote = new IPEndPoint(new IPAddress(data.Slice(24, addrBytes)), BinaryPrimitives.ReadUInt16BigEndian(data[6..]));
        data = data[DiagMessageBytes..];
        while (data.Length >= 4)
        {
            var length = BinaryPrimitives.ReadUInt16LittleEndian(data);
            if (length < 4 || length > data.Length) break;
            var type = BinaryPrimitives.ReadUInt16LittleEndian(data[2..]) & 0x3fff;
            // linux/tcp.h: bytes_acked and bytes_received first appear at offsets 120 and 128.
            if (type == 2 && length >= 4 + 136)
            {
                socket = new TcpSocketCounters(inode, cookie, local, remote,
                    BinaryPrimitives.ReadUInt64LittleEndian(data[124..]), BinaryPrimitives.ReadUInt64LittleEndian(data[132..]));
                return true;
            }
            var aligned = (length + 3) & ~3;
            if (aligned > data.Length) break;
            data = data[aligned..];
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor { public int File; public short Events, Returned; }

    [DllImport("libc", EntryPoint = "socket")]
    private static extern int Open(int domain, int type, int protocol);
    [DllImport("libc", EntryPoint = "sendto")]
    private static extern nint SendTo(int fd, byte[] buffer, nuint count, int flags, byte[] address, uint addressLength);
    [DllImport("libc", EntryPoint = "recv")]
    private static extern nint Receive(int fd, [Out] byte[] buffer, nuint count, int flags);
    [DllImport("libc", EntryPoint = "poll")]
    private static extern int Poll(ref PollDescriptor fds, nuint count, int milliseconds);
    [DllImport("libc", EntryPoint = "close")]
    private static extern int Close(int fd);
}

internal readonly record struct TcpSocketCounters(ulong Inode, ulong Cookie, IPEndPoint Local, IPEndPoint Remote,
    ulong Sent, ulong Received);
internal sealed record TcpDiagnosticsDump(Dictionary<ulong, TcpSocketCounters> Sockets, bool Ipv4Complete, bool Ipv6Complete);
