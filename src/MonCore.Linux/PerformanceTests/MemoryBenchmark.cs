/* Ported from WinMon.
MIT License

Copyright (c) 2026 Galen Blakeman

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
*/

using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;

namespace MonCore.Linux.PerformanceTests;

public readonly record struct MemoryBandwidth(double Read, double Write, double Copy);

public readonly record struct MemoryPass(MemoryBandwidth Bandwidth, double Latency);

public static class MemoryBenchmark
{
    internal const int PassCount = 10;
    internal const int BufferMiB = 256;
    internal const int AllocationMiB = 2 * BufferMiB;
    private const int MiB = 1024 * 1024;
    private const int BufferLength = BufferMiB * MiB / sizeof(int);
    private const int BlockLength = 4 * MiB / sizeof(int);
    private const int CacheLineStride = 64 / sizeof(int);
    private const int LatencyReads = 1 << 20;
    private const int BatchReads = 1 << 12;

    public static MemoryPass[] Run(IProgress<MemoryBandwidth> progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Leave headroom for the desktop and other processes.
        if (AvailableMemory() is not { } available ||
            available < 4UL * AllocationMiB * MiB)
            throw new InsufficientMemoryException("The memory test requires 2 GiB of available memory.");

        var source = GC.AllocateUninitializedArray<int>(BufferLength);
        var destination = GC.AllocateUninitializedArray<int>(BufferLength);
        for (var offset = 0; offset < BufferLength; offset += BlockLength)
        {
            token.ThrowIfCancellationRequested();
            var block = source.AsSpan(offset, BlockLength);
            block.Fill(offset);
            destination.AsSpan(offset, BlockLength).Fill(~offset);
        }

        WarmUp(source, destination, token);
        var passes = new MemoryPass[PassCount];
        var bandwidth = new MemoryBandwidth[PassCount];
        for (var pass = 0; pass < PassCount; pass++)
        {
            bandwidth[pass] = new(Read(source, token), Write(destination, token), Copy(source, destination, token));
            progress.Report(bandwidth[pass]);
        }

        BuildAccessChain(source, token);
        var node = 0;
        _ = Latency(source, ref node, BatchReads, token);
        for (var pass = 0; pass < PassCount; pass++)
        {
            passes[pass] = new(bandwidth[pass], Latency(source, ref node, LatencyReads, token));
        }

        return passes;
    }

    private static ulong? AvailableMemory()
    {
        var line = File.ReadLines("/proc/meminfo")
            .FirstOrDefault(value => value.StartsWith("MemAvailable:", StringComparison.Ordinal));
        var fields = line?.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (fields is not { Length: >= 2 } || !ulong.TryParse(fields[1], out var kibibytes))
            return null;

        var available = kibibytes * 1024;
        const string cgroupRoot = "/sys/fs/cgroup";
        var membership = File.ReadLines("/proc/self/cgroup")
            .FirstOrDefault(value => value.StartsWith("0::/", StringComparison.Ordinal));
        if (membership is not null)
        {
            var directory = Path.GetFullPath(Path.Combine(cgroupRoot, membership[4..]));
            while (directory == cgroupRoot || directory.StartsWith(cgroupRoot + "/", StringComparison.Ordinal))
            {
                var limitPath = Path.Combine(directory, "memory.max");
                var usagePath = Path.Combine(directory, "memory.current");
                if (File.Exists(limitPath) && ulong.TryParse(File.ReadAllText(limitPath), out var limit) &&
                    ulong.TryParse(File.ReadAllText(usagePath), out var usage))
                    available = Math.Min(available, limit > usage ? limit - usage : 0);

                if (directory == cgroupRoot) break;
                directory = Path.GetDirectoryName(directory)!;
            }
        }

        return available;
    }

    private static void WarmUp(int[] source, int[] destination, CancellationToken token)
    {
        _ = Read(source, token);
        _ = Write(destination, token);
        _ = Copy(source, destination, token);
    }

    private static double Read(int[] source, CancellationToken token)
    {
        var sum0 = Vector<int>.Zero;
        var sum1 = Vector<int>.Zero;
        var sum2 = Vector<int>.Zero;
        var sum3 = Vector<int>.Zero;
        var start = Stopwatch.GetTimestamp();
        for (var offset = 0; offset < source.Length; offset += BlockLength)
        {
            token.ThrowIfCancellationRequested();
            var vectors = MemoryMarshal.Cast<int, Vector<int>>(source.AsSpan(offset, BlockLength));
            // Each 4 MiB block contains a whole number of four-vector groups.
            for (var i = 0; i < vectors.Length; i += 4)
            {
                sum0 += vectors[i];
                sum1 += vectors[i + 1];
                sum2 += vectors[i + 2];
                sum3 += vectors[i + 3];
            }
        }

        var elapsed = Stopwatch.GetElapsedTime(start);
        GC.KeepAlive(sum0 + sum1 + (sum2 + sum3));
        return Rate(source.Length, elapsed);
    }

    private static double Write(int[] destination, CancellationToken token)
    {
        var start = Stopwatch.GetTimestamp();
        for (var offset = 0; offset < destination.Length; offset += BlockLength)
        {
            token.ThrowIfCancellationRequested();
            destination.AsSpan(offset, BlockLength).Fill(~offset);
        }

        return Rate(destination.Length, Stopwatch.GetElapsedTime(start));
    }

    private static double Copy(int[] source, int[] destination, CancellationToken token)
    {
        var start = Stopwatch.GetTimestamp();
        for (var offset = 0; offset < source.Length; offset += BlockLength)
        {
            token.ThrowIfCancellationRequested();
            source.AsSpan(offset, BlockLength).CopyTo(destination.AsSpan(offset, BlockLength));
        }

        // Effective bandwidth includes the bytes read and the bytes written.
        return Rate(2 * source.Length, Stopwatch.GetElapsedTime(start));
    }

    private static double Rate(int elements, TimeSpan elapsed)
    {
        return elements * (double)sizeof(int) / (elapsed.TotalSeconds * 1e9);
    }

    private static void BuildAccessChain(int[] buffer, CancellationToken token)
    {
        for (var offset = 0; offset < buffer.Length; offset += CacheLineStride)
        {
            if (offset % BlockLength == 0) token.ThrowIfCancellationRequested();
            buffer[offset] = offset;
        }

        // Sattolo's shuffle produces a single cycle visiting one slot per 64 bytes.
        var random = new Random(527);
        for (var offset = buffer.Length - CacheLineStride; offset > 0; offset -= CacheLineStride)
        {
            if (offset % BlockLength == 0) token.ThrowIfCancellationRequested();
            var other = random.Next(offset / CacheLineStride) * CacheLineStride;
            (buffer[offset], buffer[other]) = (buffer[other], buffer[offset]);
        }
    }

    private static double Latency(int[] buffer, ref int node, int reads, CancellationToken token)
    {
        var current = node;
        var start = Stopwatch.GetTimestamp();
        for (var offset = 0; offset < reads; offset += BatchReads)
        {
            token.ThrowIfCancellationRequested();
            for (var i = 0; i < BatchReads; i++)
                current = buffer[current];
        }

        var elapsed = Stopwatch.GetElapsedTime(start);
        node = current;
        return elapsed.TotalNanoseconds / reads;
    }
}
