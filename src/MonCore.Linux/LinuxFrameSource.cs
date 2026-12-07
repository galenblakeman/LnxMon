using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using MonCore.Monitoring;

namespace MonCore.Linux;

/// <summary>Ordinary-user procfs collector. Each counter needs two valid observations before it yields a rate.</summary>
public sealed class LinuxFrameSource : IFrameSource
{
    private const int ClockTicksPerSecondSelector = 2; // Linux _SC_CLK_TCK.
    private readonly LinuxProcReader _reader;
    private readonly LinuxDiskCapacity _diskCapacity;
    private readonly LinuxHardwareReader _hardware;
    private RawFrame? _previous;
    private bool _disposed;

    public LinuxFrameSource() : this("/proc", "/sys", ReadClockTicksPerSecond())
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("The Linux collector requires procfs and sysfs.");
    }

    /// <summary>Allows a procfs fixture to exercise parsing without a running Linux machine.</summary>
    public LinuxFrameSource(string procRoot, string sysRoot, long clockTicksPerSecond)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(procRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(sysRoot);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(clockTicksPerSecond);
        _reader = new LinuxProcReader(procRoot, sysRoot, clockTicksPerSecond);
        _diskCapacity = new LinuxDiskCapacity(procRoot, sysRoot);
        _hardware = new LinuxHardwareReader(sysRoot);
    }

    public CollectorCapabilities Capabilities { get; } = new(
        SystemMetricCapabilities.Cpu | SystemMetricCapabilities.Memory |
        SystemMetricCapabilities.Disk | SystemMetricCapabilities.Network |
        SystemMetricCapabilities.Gpu | SystemMetricCapabilities.Temperature,
        ProcessMetricCapabilities.Cpu | ProcessMetricCapabilities.ResidentMemory |
        ProcessMetricCapabilities.Io | ProcessMetricCapabilities.Threads |
        ProcessMetricCapabilities.ExecutablePath,
        ProcessActionCapabilities.None);

    public CapturedFrame Capture(SamplingOptions options)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var current = _reader.Read(options);
        var previous = _previous;
        _previous = current;

        var cpuDelta = previous is null ? null : Difference(current.Cpu.Total, previous.Cpu.Total);
        var elapsed = previous is null ? 0d :
            (current.MonotonicTimestamp - previous.MonotonicTimestamp) / (double)Stopwatch.Frequency;
        var intervalValid = elapsed is > 0 and <= 10 && cpuDelta is > 0;
        var systemCpu = intervalValid && Difference(current.Cpu.Idle, previous!.Cpu.Idle) is { } idleDelta ?
            Math.Clamp(100d * (cpuDelta!.Value - idleDelta) / cpuDelta.Value, 0, 100) : (double?)null;

        var logical = new double?[current.LogicalCpu.Count];
        if (intervalValid && previous!.LogicalCpu.Count == current.LogicalCpu.Count)
        {
            for (var i = 0; i < logical.Length; i++)
            {
                var coreTotal = Difference(current.LogicalCpu[i].Total, previous.LogicalCpu[i].Total);
                var idle = Difference(current.LogicalCpu[i].Idle, previous.LogicalCpu[i].Idle);
                if (coreTotal is > 0 && idle is not null)
                    logical[i] = Math.Clamp(100d * (coreTotal.Value - idle.Value) / coreTotal.Value, 0, 100);
            }
        }

        var processes = new List<ProcessUsage>(current.Processes.Count);
        foreach (var process in current.Processes.Values)
        {
            RawProcess? old = null;
            previous?.Processes.TryGetValue(process.Pid, out old);
            var same = old is not null && old.StartMicroseconds == process.StartMicroseconds;
            var ticks = same ? Difference(process.CpuTicks, old!.CpuTicks) : null;
            var io = same && elapsed is > 0 and <= 10 && process.IoBytes is { } bytes &&
                     old!.IoBytes is { } oldBytes ? Difference(bytes, oldBytes) / elapsed : null;
            var cpuAvailable = intervalValid && ticks is not null;
            processes.Add(new ProcessUsage(process.Pid, process.StartMicroseconds, process.Name,
                cpuAvailable ? Math.Clamp(100d * ticks!.Value / cpuDelta!.Value, 0, 100) : 0,
                process.ResidentBytes, io)
            {
                LifetimeDomain = ProcessLifetimeDomain.UnixMicroseconds,
                CpuAvailable = cpuAvailable,
                ParentProcessId = process.ParentPid,
                ThreadCount = process.ThreadCount,
                ImagePath = process.ExecutablePath
            });
        }

        var disk = Rate(current.Disk, previous?.Disk, elapsed);
        var secondaryDisk = Rate(current.SecondaryDisk, previous?.SecondaryDisk, elapsed);
        var network = Rate(current.Network, previous?.Network, elapsed);
        var capacity = _diskCapacity.Read(current.Disk?.Id, current.SecondaryDisk?.Id);
        var gpu = _hardware.Gpu();
        var resources = new ResourceSample
        {
            CpuTemperature = _hardware.CpuTemperature(),
            GpuId = gpu?.Id ?? "",
            GpuName = gpu?.Name ?? "",
            GpuPercent = gpu?.Load,
            GpuMemoryUsedBytes = gpu?.Used,
            GpuMemoryTotalBytes = gpu?.Total,
            GpuThermals = gpu?.Thermal is { } thermal ? [thermal] : [],
            TotalMemoryBytes = current.MemoryTotalBytes,
            AvailableMemoryBytes = current.MemoryAvailableBytes,
            UsedMemoryBytes = current.MemoryTotalBytes is { } total && current.MemoryAvailableBytes is { } available && available <= total
                ? total - available : null,
            CachedBytes = current.MemoryCachedBytes,
            ProcessCount = (uint)current.Processes.Count,
            DiskName = current.Disk?.Id ?? "",
            DiskReadBytesPerSecond = disk?.Read,
            DiskWriteBytesPerSecond = disk?.Write,
            DiskBytesPerSecond = disk is null ? null : disk.Value.Read + disk.Value.Write,
            DiskActivePercent = disk?.Utilization,
            DiskResponseSeconds = disk?.ResponseSeconds,
            DiskQueueLength = disk?.QueueLength,
            DiskFreeBytes = capacity.Primary?.Available,
            DiskTotalBytes = capacity.Primary?.Total,
            SecondaryDiskName = current.SecondaryDisk?.Id ?? "",
            SecondaryDiskReadBytesPerSecond = secondaryDisk?.Read,
            SecondaryDiskWriteBytesPerSecond = secondaryDisk?.Write,
            SecondaryDiskBytesPerSecond = secondaryDisk is null ? null : secondaryDisk.Value.Read + secondaryDisk.Value.Write,
            SecondaryDiskActivePercent = secondaryDisk?.Utilization,
            SecondaryDiskResponseSeconds = secondaryDisk?.ResponseSeconds,
            SecondaryDiskQueueLength = secondaryDisk?.QueueLength,
            SecondaryDiskFreeBytes = capacity.Secondary?.Available,
            SecondaryDiskTotalBytes = capacity.Secondary?.Total,
            NetworkName = current.Network?.Id ?? "",
            NetworkId = current.Network?.Id ?? "",
            LinkBitsPerSecond = current.Network?.LinkBitsPerSecond,
            ReceiveBytesPerSecond = network?.Read,
            SendBytesPerSecond = network?.Write
        };
        var sample = new MonitorSample(current.Timestamp, systemCpu, processes,
            current.UnavailableProcesses, IsGap: !intervalValid,
            MonotonicTimestamp: current.MonotonicTimestamp)
        {
            IndependentProcessReadings = true,
            Resources = resources,
            IntervalSeconds = intervalValid ? elapsed : 0,
            IntervalCpuTicks = intervalValid ? (long)(cpuDelta!.Value * 10_000_000d / _reader.ClockTicksPerSecond) : 0,
            LogicalProcessorPercents = logical
        };
        return new CapturedFrame(sample, Error: current.Cpu.Total == 0 ? SamplingError.CpuUnavailable : null)
        { Connections = current.Connections };
    }

    public void Reset() => _previous = null;
    public void Dispose() { _disposed = true; _previous = null; }

    private static ulong? Difference(ulong current, ulong previous) => current >= previous ? current - previous : null;

    private static Rates? Rate(RawCounter? current, RawCounter? previous, double seconds)
    {
        if (current is null || previous is null || current.Id != previous.Id || seconds is <= 0 or > 10)
            return null;
        var read = Difference(current.Read, previous.Read);
        var write = Difference(current.Write, previous.Write);
        if (read is null || write is null) return null;
        double? active = current.ActiveMilliseconds is { } now && previous.ActiveMilliseconds is { } before
            ? Difference(now, before) is { } delta ? Math.Clamp(delta / (seconds * 10d), 0, 100) : null
            : null;
        var operations = CounterDelta(current.Operations, previous.Operations);
        var response = CounterDelta(current.ResponseMilliseconds, previous.ResponseMilliseconds);
        var queued = CounterDelta(current.WeightedMilliseconds, previous.WeightedMilliseconds);
        return new Rates(read.Value / seconds, write.Value / seconds, active,
            operations is > 0 ? response / (operations.Value * 1000d) : null, queued / (seconds * 1000d));
    }

    private static ulong? CounterDelta(ulong? current, ulong? previous) =>
        current is { } now && previous is { } before ? Difference(now, before) : null;

    private static long ReadClockTicksPerSecond()
    {
        if (!OperatingSystem.IsLinux()) return 100;
        var value = Sysconf(ClockTicksPerSecondSelector);
        if (value <= 0) throw new InvalidOperationException("Linux did not report its clock tick rate.");
        return value;
    }

    [DllImport("libc", EntryPoint = "sysconf")]
    private static extern nint Sysconf(int name);

    private readonly record struct Rates(double Read, double Write, double? Utilization, double? ResponseSeconds, double? QueueLength);
}

internal sealed record RawCpu(ulong Total, ulong Idle);
internal sealed record RawCounter(string Id, ulong Read, ulong Write, ulong? ActiveMilliseconds = null)
{
    public ulong? Operations { get; init; }
    public ulong? ResponseMilliseconds { get; init; }
    public ulong? WeightedMilliseconds { get; init; }
    public long? LinkBitsPerSecond { get; init; }
}
internal sealed record RawProcess(int Pid, int ParentPid, string Name, long StartMicroseconds,
    ulong CpuTicks, ulong? ResidentBytes, long? ThreadCount, ulong? IoBytes, string ExecutablePath);
internal sealed record RawFrame(DateTimeOffset Timestamp, long MonotonicTimestamp, RawCpu Cpu,
    IReadOnlyList<RawCpu> LogicalCpu, ulong? MemoryTotalBytes, ulong? MemoryAvailableBytes,
    ulong? MemoryCachedBytes, RawCounter? Disk, RawCounter? SecondaryDisk, RawCounter? Network,
    IReadOnlyDictionary<int, RawProcess> Processes, int UnavailableProcesses,
    NetworkConnectionsFrame Connections);

internal sealed class LinuxProcReader(string procRoot, string sysRoot, long clockTicksPerSecond)
{
    private readonly LinuxConnectionsReader _connections = new(procRoot, clockTicksPerSecond);
    public long ClockTicksPerSecond => clockTicksPerSecond;

    public RawFrame Read(SamplingOptions options)
    {
        var timestamp = DateTimeOffset.UtcNow;
        var clock = Stopwatch.GetTimestamp();
        var cpu = new RawCpu(0, 0);
        var cores = new List<RawCpu>();
        foreach (var line in File.ReadLines(Path.Combine(procRoot, "stat")))
        {
            if (line.StartsWith("cpu ", StringComparison.Ordinal)) cpu = ParseCpu(line);
            else if (line.StartsWith("cpu", StringComparison.Ordinal) && line.Length > 3 && char.IsAsciiDigit(line[3]))
                cores.Add(ParseCpu(line));
            else if (cores.Count > 0) break;
        }

        var memory = new Dictionary<string, ulong>(StringComparer.Ordinal);
        try
        {
            foreach (var line in File.ReadLines(Path.Combine(procRoot, "meminfo")))
            {
                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                var words = line[(colon + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (words.Length > 0 && ulong.TryParse(words[0], CultureInfo.InvariantCulture, out var kb))
                    memory[line[..colon]] = kb * 1024;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        var processes = new Dictionary<int, RawProcess>();
        var unavailable = 0;
        foreach (var path in Directory.EnumerateDirectories(procRoot))
        {
            if (!int.TryParse(Path.GetFileName(path), CultureInfo.InvariantCulture, out var pid)) continue;
            try
            {
                var process = ParseProcess(path, pid);
                if (process is not null) processes.Add(pid, process);
                else unavailable++;
            }
            catch (IOException) { unavailable++; }
            catch (UnauthorizedAccessException) { unavailable++; }
        }

        var primaryDisk = ReadDisk(options.PrimaryDrive);
        var secondaryDisk = options.SecondaryDrive == primaryDisk?.Id ? null :
            ReadDisk(options.SecondaryDrive, primaryDisk?.Id);
        return new RawFrame(timestamp, clock, cpu, cores,
            memory.TryGetValue("MemTotal", out var memoryTotal) ? memoryTotal : null,
            memory.TryGetValue("MemAvailable", out var memoryAvailable) ? memoryAvailable : null,
            memory.TryGetValue("Cached", out var memoryCached) ? memoryCached : null,
            primaryDisk, secondaryDisk,
            ReadNetwork(options.NetworkInterfaceId), processes, unavailable,
            _connections.Read(processes, unavailable));
    }

    private RawProcess? ParseProcess(string path, int pid)
    {
        var stat = File.ReadAllText(Path.Combine(path, "stat"));
        var open = stat.IndexOf('(');
        var close = stat.LastIndexOf(')');
        if (open < 0 || close <= open) return null;
        var fields = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 22 ||
            !int.TryParse(fields[1], CultureInfo.InvariantCulture, out var parent) ||
            !ulong.TryParse(fields[11], CultureInfo.InvariantCulture, out var user) ||
            !ulong.TryParse(fields[12], CultureInfo.InvariantCulture, out var system) ||
            !long.TryParse(fields[19], CultureInfo.InvariantCulture, out var start) ||
            !long.TryParse(fields[21], CultureInfo.InvariantCulture, out var residentPages)) return null;
        long? threads = long.TryParse(fields[17], CultureInfo.InvariantCulture, out var count) ? count : null;
        ulong? ioBytes = null;
        try
        {
            ulong? read = null, write = null;
            foreach (var line in File.ReadLines(Path.Combine(path, "io")))
            {
                if (line.StartsWith("read_bytes:", StringComparison.Ordinal)) read = ParseCounter(line);
                if (line.StartsWith("write_bytes:", StringComparison.Ordinal)) write = ParseCounter(line);
            }
            if (read is not null && write is not null) ioBytes = read + write;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        string executable;
        try { executable = new FileInfo(Path.Combine(path, "exe")).LinkTarget ?? ""; }
        catch (IOException) { executable = ""; }
        catch (UnauthorizedAccessException) { executable = ""; }
        return new RawProcess(pid, parent, stat[(open + 1)..close],
            start * 1_000_000 / clockTicksPerSecond, user + system,
            residentPages >= 0 ? (ulong)residentPages * (ulong)Environment.SystemPageSize : null,
            threads, ioBytes, executable);
    }

    private RawCounter? ReadDisk(string? selected, string? excluded = null)
    {
        try
        {
            foreach (var line in File.ReadLines(Path.Combine(procRoot, "diskstats")))
            {
                var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 13) continue;
                var id = fields[2];
                if (id == excluded) continue;
                if (selected is not null && id != selected) continue;
                if (selected is null && (!Directory.Exists(Path.Combine(sysRoot, "block", id)) ||
                                         id.StartsWith("loop", StringComparison.Ordinal) ||
                                         id.StartsWith("ram", StringComparison.Ordinal) ||
                                         id.StartsWith("zram", StringComparison.Ordinal))) continue;
                if (!ulong.TryParse(fields[5], CultureInfo.InvariantCulture, out var read) ||
                    !ulong.TryParse(fields[9], CultureInfo.InvariantCulture, out var write) ||
                    !ulong.TryParse(fields[12], CultureInfo.InvariantCulture, out var active)) continue;
                return new RawCounter(id, read * 512, write * 512, active)
                {
                    Operations = Sum(fields[3], fields[7]),
                    ResponseMilliseconds = Sum(fields[6], fields[10]),
                    WeightedMilliseconds = fields.Length > 13 ? Counter(fields[13]) : null
                };
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    private RawCounter? ReadNetwork(string? selected)
    {
        try
        {
            foreach (var line in File.ReadLines(Path.Combine(procRoot, "net", "dev")).Skip(2))
            {
                var colon = line.IndexOf(':');
                if (colon < 0) continue;
                var id = line[..colon].Trim();
                if (selected is not null ? id != selected : id == "lo") continue;
                var fields = line[(colon + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (fields.Length < 9 || !ulong.TryParse(fields[0], CultureInfo.InvariantCulture, out var received) ||
                    !ulong.TryParse(fields[8], CultureInfo.InvariantCulture, out var sent)) continue;
                return new RawCounter(id, received, sent) { LinkBitsPerSecond = ReadLinkSpeed(id) };
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    private long? ReadLinkSpeed(string id)
    {
        try
        {
            var speed = File.ReadAllText(Path.Combine(sysRoot, "class", "net", id, "speed"));
            return long.TryParse(speed, CultureInfo.InvariantCulture, out var mbps) &&
                mbps is > 0 and <= long.MaxValue / 1_000_000 ? mbps * 1_000_000 : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static ulong? Counter(string field) =>
        ulong.TryParse(field, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static ulong? Sum(string left, string right) =>
        Counter(left) is { } first && Counter(right) is { } second && first <= ulong.MaxValue - second
            ? first + second : null;

    private static RawCpu ParseCpu(string line)
    {
        var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        ulong total = 0, idle = 0;
        // guest and guest_nice are already included in user and nice.
        for (var i = 1; i < fields.Length && i <= 8; i++)
        {
            if (!ulong.TryParse(fields[i], CultureInfo.InvariantCulture, out var value)) return new RawCpu(0, 0);
            total += value;
            if (i is 4 or 5) idle += value;
        }
        return new RawCpu(total, idle);
    }

    private static ulong? ParseCounter(string line) => ulong.TryParse(line[(line.IndexOf(':') + 1)..].Trim(),
        CultureInfo.InvariantCulture, out var value) ? value : null;
}
