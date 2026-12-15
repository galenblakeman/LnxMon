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
    private readonly Func<LinuxMonitoringOptions> _monitoring;
    private bool _sensorsOn = true;
    private readonly string _procRoot;
    private readonly string _sysRoot;
    private readonly LinuxDiskCapacity _diskCapacity;
    private readonly LinuxHardwareReader _hardware;
    private readonly LinuxProcessGpu _processGpu;
    private readonly LinuxDiskTemperatures _diskTemperatures;
    private RawFrame? _previous;
    private LinuxMeterReadings? _meterReadings;
    private ulong _networkSessionStart;

    public LinuxMeterReadings? MeterReadings => Volatile.Read(ref _meterReadings);
    private bool _disposed;

    public LinuxFrameSource() : this(() => new LinuxMonitoringOptions()) { }

    public LinuxFrameSource(Func<LinuxMonitoringOptions> monitoring) : this("/proc", "/sys", ReadClockTicksPerSecond(), monitoring)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("The Linux collector requires procfs and sysfs.");
    }

    /// <summary>Allows a procfs fixture to exercise parsing without a running Linux machine.</summary>
    public LinuxFrameSource(string procRoot, string sysRoot, long clockTicksPerSecond, Func<LinuxMonitoringOptions>? monitoring = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(procRoot);
        ArgumentException.ThrowIfNullOrWhiteSpace(sysRoot);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(clockTicksPerSecond);
        _monitoring = monitoring ?? (() => new LinuxMonitoringOptions());
        _procRoot = procRoot;
        _sysRoot = sysRoot;
        _reader = new LinuxProcReader(procRoot, sysRoot, clockTicksPerSecond);
        _diskCapacity = new LinuxDiskCapacity(procRoot, sysRoot);
        _hardware = new LinuxHardwareReader(sysRoot);
        _processGpu = new LinuxProcessGpu(procRoot, clockTicksPerSecond);
        _diskTemperatures = new LinuxDiskTemperatures(sysRoot);
    }

    public CollectorCapabilities Capabilities { get; } = new(
        SystemMetricCapabilities.Cpu | SystemMetricCapabilities.Memory |
        SystemMetricCapabilities.Disk | SystemMetricCapabilities.Network |
        SystemMetricCapabilities.Gpu | SystemMetricCapabilities.Temperature,
        ProcessMetricCapabilities.Cpu | ProcessMetricCapabilities.ResidentMemory |
        ProcessMetricCapabilities.Io | ProcessMetricCapabilities.Threads |
        ProcessMetricCapabilities.ExecutablePath | ProcessMetricCapabilities.Gpu,
        ProcessActionCapabilities.None);

    public CapturedFrame Capture(SamplingOptions options) => Capture(options, resourcesOnly: false);

    internal CapturedFrame CaptureResources(SamplingOptions options) => Capture(options, resourcesOnly: true);

    private CapturedFrame Capture(SamplingOptions options, bool resourcesOnly)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var monitoring = _monitoring();
        var current = _reader.Read(options, monitoring, resourcesOnly);
        var previous = _previous;
        _previous = current;

        if (resourcesOnly && previous is not null &&
            Math.Abs((current.Timestamp - previous.Timestamp - Stopwatch.GetElapsedTime(
                previous.MonotonicTimestamp, current.MonotonicTimestamp)).TotalSeconds) > 1)
            previous = null;
        var interval = ReadCpuInterval(current, previous);
        var gpu = _hardware.Gpu(monitoring.HardwareSensors, monitoring.GpuFan, options.GpuDeviceId) ?? EmptyGpu;
        var processes = resourcesOnly ? [] : ReadProcessUsage(current, previous, interval);
        var disks = ReadDisks(current, previous, interval.Elapsed, monitoring.HardwareSensors, resourcesOnly);
        var network = ReadNetwork(current.Network, previous?.Network, interval.Elapsed);
        var cpuFrequency = resourcesOnly ? null : PublishMeterReadings(current, previous, interval, gpu, monitoring);
        var resources = BuildResources(current, previous, interval, gpu, cpuFrequency, disks, network);
        var sample = new MonitorSample(current.Timestamp, interval.Share(current.Cpu.Idle, previous?.Cpu.Idle, idle: true),
            processes, current.UnavailableProcesses, IsGap: !interval.Valid, MonotonicTimestamp: current.MonotonicTimestamp)
        {
            IndependentProcessReadings = true,
            Resources = resources,
            IntervalSeconds = interval.Valid ? interval.Elapsed : 0,
            IntervalCpuTicks = interval.Valid ? (long)(interval.CpuDelta * 10_000_000d / _reader.ClockTicksPerSecond) : 0,
            LogicalProcessorPercents = resourcesOnly ? [] : ReadLogicalCpu(current, previous, interval.Valid)
        };
        return new CapturedFrame(sample, Error: current.Cpu.Total == 0 ? SamplingError.CpuUnavailable : null)
        { Connections = current.Connections };
    }

    private static readonly LinuxGpuReading EmptyGpu = new("", "", null, null, null, null);

    private readonly record struct CpuInterval(double Elapsed, ulong CpuDelta, bool Valid)
    {
        internal double? Share(ulong current, ulong? previous, bool idle = false)
        {
            if (!Valid || previous is not { } baseline || Difference(current, baseline) is not { } delta) return null;
            return Math.Clamp(100d * (idle ? CpuDelta - delta : delta) / CpuDelta, 0, 100);
        }
    }

    private static CpuInterval ReadCpuInterval(RawFrame current, RawFrame? previous)
    {
        if (previous is null) return default;
        var elapsed = (current.MonotonicTimestamp - previous.MonotonicTimestamp) / (double)Stopwatch.Frequency;
        var cpuDelta = Difference(current.Cpu.Total, previous.Cpu.Total).GetValueOrDefault();
        return new CpuInterval(elapsed, cpuDelta, IsValidElapsed(elapsed) && cpuDelta > 0);
    }

    private static bool IsValidElapsed(double elapsed) => elapsed is > 0 and <= 10;

    private static double?[] ReadLogicalCpu(RawFrame current, RawFrame? previous, bool intervalValid)
    {
        var logical = new double?[current.LogicalCpu.Count];
        if (!intervalValid || previous!.LogicalCpu.Count != logical.Length) return logical;
        for (var i = 0; i < logical.Length; i++)
        {
            var core = current.LogicalCpu[i];
            var baseline = previous.LogicalCpu[i];
            var total = Difference(core.Total, baseline.Total);
            var idle = Difference(core.Idle, baseline.Idle);
            if (total is > 0 && idle is not null)
                logical[i] = Math.Clamp(100d * (total.Value - idle.Value) / total.Value, 0, 100);
        }
        return logical;
    }

    private List<ProcessUsage> ReadProcessUsage(RawFrame current, RawFrame? previous, CpuInterval interval)
    {
        var amdDevice = _hardware.ActiveAmdGpuId;
        var processGpu = _processGpu.Read(amdDevice, current.Processes.Values, interval.Elapsed);
        var processes = new List<ProcessUsage>(current.Processes.Count);
        foreach (var process in current.Processes.Values)
        {
            var old = previous?.Processes.GetValueOrDefault(process.Pid);
            if (old?.StartMicroseconds != process.StartMicroseconds) old = null;
            var gpuAvailable = processGpu.TryGetValue(process.Pid, out var gpuPercent);
            processes.Add(CreateProcessUsage(process, old, interval, gpuAvailable ? gpuPercent : null, amdDevice));
        }
        return processes;
    }

    private static ProcessUsage CreateProcessUsage(RawProcess process, RawProcess? old, CpuInterval interval,
        double? gpuPercent, string? amdDevice)
    {
        var cpu = interval.Share(process.CpuTicks, old?.CpuTicks);
        var io = ProcessIoRate(process, old, interval.Elapsed);
        return new ProcessUsage(process.Pid, process.StartMicroseconds, process.Name,
            cpu.GetValueOrDefault(), process.ResidentBytes, io)
        {
            LifetimeDomain = ProcessLifetimeDomain.UnixMicroseconds,
            CpuAvailable = cpu.HasValue,
            ParentProcessId = process.ParentPid,
            ThreadCount = process.ThreadCount,
            HandleCount = process.FileDescriptorCount,
            GpuPercent = gpuPercent,
            GpuId = gpuPercent.HasValue ? amdDevice! : "",
            ImagePath = process.ExecutablePath
        };
    }

    private static double? ProcessIoRate(RawProcess process, RawProcess? previous, double elapsed)
    {
        if (!IsValidElapsed(elapsed)) return null;
        return CounterDelta(process.IoBytes, previous?.IoBytes) / elapsed;
    }

    private readonly record struct DiskObservation(string Id, Rates Rates, double? Temperature, ulong? Available, ulong? Total);

    private (DiskObservation Primary, DiskObservation Secondary) ReadDisks(RawFrame current, RawFrame? previous,
        double elapsed, bool sensors, bool resourcesOnly)
    {
        var primaryId = current.Disk?.Id;
        var secondaryId = current.SecondaryDisk?.Id;
        var primaryRate = Rate(current.Disk, previous?.Disk, elapsed);
        var secondaryRate = Rate(current.SecondaryDisk, previous?.SecondaryDisk, elapsed);
        var capacity = resourcesOnly ? default : _diskCapacity.Read(primaryId, secondaryId);
        if (_sensorsOn != sensors) _diskTemperatures.Clear();
        _sensorsOn = sensors;
        var temperatures = sensors ? _diskTemperatures.Read(primaryId, secondaryId) : default;
        return (DiskReading(primaryId, primaryRate, temperatures.Primary, capacity.Primary),
            DiskReading(secondaryId, secondaryRate, temperatures.Secondary, capacity.Secondary));
    }

    private static DiskObservation DiskReading(string? id, Rates rates, double? temperature, LinuxDiskCapacity.VolumeCapacity? capacity) =>
        new(id ?? "", rates, temperature, capacity?.Available, capacity?.Total);

    private readonly record struct NetworkObservation(string Id, long? LinkSpeed, Rates Rates, ulong? SessionBytes);

    private NetworkObservation ReadNetwork(RawCounter? current, RawCounter? previous, double elapsed)
    {
        var rate = Rate(current, previous, elapsed);
        if (current is null)
        {
            _networkSessionStart = 0;
            return new NetworkObservation("", null, rate, null);
        }

        if (previous is null || current.Id != previous.Id || current.Read < previous.Read)
            _networkSessionStart = current.Read;
        return new NetworkObservation(current.Id, current.LinkBitsPerSecond, rate, current.Read - _networkSessionStart);
    }

    private CpuFrequencyReading? PublishMeterReadings(RawFrame current, RawFrame? previous, CpuInterval interval,
        LinuxGpuReading gpu, LinuxMonitoringOptions monitoring)
    {
        var cpuFan = _hardware.CpuFan(monitoring.CpuFan, _sensorsOn);
        var cpuFrequency = LinuxCpuFrequency.Read(_sysRoot, _procRoot);
        Volatile.Write(ref _meterReadings, new LinuxMeterReadings(current.Timestamp,
            interval.Share(current.Cpu.User, previous?.Cpu.User), cpuFan.Rpm, current.MemoryPressure,
            gpu.FanRpm, gpu.FanTargetPercent, gpu.Watts, cpuFrequency,
            [.. cpuFan.Channels, .. gpu.FanChannels], _hardware.GpuDevices)
        {
            GpuClockMhz = gpu.ClockMhz,
            NetworkSelection = current.Network?.NetworkSelection
        });
        return cpuFrequency;
    }

    private ResourceSample BuildResources(RawFrame current, RawFrame? previous, CpuInterval interval,
        LinuxGpuReading gpu, CpuFrequencyReading? cpuFrequency,
        (DiskObservation Primary, DiskObservation Secondary) disks, NetworkObservation network)
    {
        var (disk, secondary) = disks;
        return new ResourceSample
        {
            CpuKernelPercent = interval.Share(current.Cpu.Kernel, previous?.Cpu.Kernel),
            CpuClockMhz = cpuFrequency?.Gigahertz * 1000,
            CpuTemperature = _sensorsOn ? _hardware.CpuTemperature() : null,
            GpuId = gpu.Id,
            GpuName = gpu.Name,
            GpuPercent = gpu.Load,
            GpuMemoryUsedBytes = gpu.Used,
            GpuSharedMemoryUsedBytes = gpu.SharedUsed,
            GpuMemoryTotalBytes = gpu.Total,
            GpuThermals = gpu.Thermal is { } thermal ? [thermal] : [],
            TotalMemoryBytes = current.MemoryTotalBytes,
            AvailableMemoryBytes = current.MemoryAvailableBytes,
            UsedMemoryBytes = CounterDelta(current.MemoryTotalBytes, current.MemoryAvailableBytes),
            CachedBytes = current.MemoryCachedBytes,
            CompressionStoreBytes = current.CompressedBytes,
            ProcessCount = (uint)current.Processes.Count,
            DiskName = disk.Id,
            DiskTemperatureCelsius = disk.Temperature,
            DiskReadBytesPerSecond = disk.Rates.Read,
            DiskWriteBytesPerSecond = disk.Rates.Write,
            DiskBytesPerSecond = disk.Rates.Total,
            DiskActivePercent = disk.Rates.Utilization,
            DiskResponseSeconds = disk.Rates.ResponseSeconds,
            DiskQueueLength = disk.Rates.QueueLength,
            DiskFreeBytes = disk.Available,
            DiskTotalBytes = disk.Total,
            SecondaryDiskName = secondary.Id,
            SecondaryDiskTemperatureCelsius = secondary.Temperature,
            SecondaryDiskReadBytesPerSecond = secondary.Rates.Read,
            SecondaryDiskWriteBytesPerSecond = secondary.Rates.Write,
            SecondaryDiskBytesPerSecond = secondary.Rates.Total,
            SecondaryDiskActivePercent = secondary.Rates.Utilization,
            SecondaryDiskResponseSeconds = secondary.Rates.ResponseSeconds,
            SecondaryDiskQueueLength = secondary.Rates.QueueLength,
            SecondaryDiskFreeBytes = secondary.Available,
            SecondaryDiskTotalBytes = secondary.Total,
            NetworkName = network.Id,
            NetworkId = network.Id,
            LinkBitsPerSecond = network.LinkSpeed,
            ReceiveBytesPerSecond = network.Rates.Read,
            ReceivedBytesSinceStart = network.SessionBytes,
            SendBytesPerSecond = network.Rates.Write
        };
    }

    public void Reset()
    {
        _previous = null;
        _processGpu.Reset();
    }

    public void RequestDeviceDiscovery() => _hardware.RequestDeviceDiscovery();

    public void RequestFanDiscovery() => _hardware.RequestFanDiscovery();
    public void Dispose()
    {
        _disposed = true;
        Reset();
        _hardware.Dispose();
    }

    private static ulong? Difference(ulong current, ulong previous) => current >= previous ? current - previous : null;

    private static Rates Rate(RawCounter? current, RawCounter? previous, double seconds)
    {
        if (current is null || previous is null || current.Id != previous.Id || seconds is <= 0 or > 10)
            return default;
        var read = Difference(current.Read, previous.Read);
        var write = Difference(current.Write, previous.Write);
        if (read is null || write is null) return default;
        var active = ActivePercent(current, previous, seconds);
        var operations = CounterDelta(current.Operations, previous.Operations);
        var response = CounterDelta(current.ResponseMilliseconds, previous.ResponseMilliseconds);
        var queued = CounterDelta(current.WeightedMilliseconds, previous.WeightedMilliseconds);
        return new Rates(read.Value / seconds, write.Value / seconds, active,
            operations is > 0 ? response / (operations.Value * 1000d) : null, queued / (seconds * 1000d));
    }

    private static double? ActivePercent(RawCounter current, RawCounter previous, double seconds) =>
        CounterDelta(current.ActiveMilliseconds, previous.ActiveMilliseconds) is { } delta
            ? Math.Clamp(delta / (seconds * 10d), 0, 100)
            : null;

    private static ulong? CounterDelta(ulong? current, ulong? previous) =>
        current is { } now && previous is { } before ? Difference(now, before) : null;

    internal static long ReadClockTicksPerSecond()
    {
        if (!OperatingSystem.IsLinux()) return 100;
        var value = Sysconf(ClockTicksPerSecondSelector);
        if (value <= 0) throw new InvalidOperationException("Linux did not report its clock tick rate.");
        return value;
    }

    [DllImport("libc", EntryPoint = "sysconf")]
    private static extern nint Sysconf(int name);

    private readonly record struct Rates(double? Read, double? Write, double? Utilization, double? ResponseSeconds, double? QueueLength)
    {
        internal double? Total => Read + Write;
    }
}

public sealed record LinuxMeterReadings(DateTimeOffset Timestamp, double? UserCpuPercent, int? CpuFanRpm,
    double? MemoryPressure, int? GpuFanRpm, uint? GpuFanTargetPercent, double? GpuWatts, CpuFrequencyReading? CpuFrequency, IReadOnlyList<LinuxFanChannel> FanChannels, IReadOnlyList<LinuxGpuDevice> GpuDevices)
{
    public double? GpuClockMhz { get; init; }
    public string? NetworkSelection { get; init; }
}

internal sealed record RawCpu(ulong Total, ulong Idle, ulong User = 0, ulong Kernel = 0);
internal sealed record RawCounter(string Id, ulong Read, ulong Write, ulong? ActiveMilliseconds = null)
{
    public ulong? Operations { get; init; }
    public ulong? ResponseMilliseconds { get; init; }
    public ulong? WeightedMilliseconds { get; init; }
    public long? LinkBitsPerSecond { get; init; }
    public string? NetworkSelection { get; init; }
}
internal sealed record RawProcess(int Pid, int ParentPid, string Name, long StartMicroseconds,
    ulong CpuTicks, ulong? ResidentBytes, long? ThreadCount, ulong? IoBytes, string ExecutablePath, long? FileDescriptorCount);
internal sealed record RawFrame(DateTimeOffset Timestamp, long MonotonicTimestamp, RawCpu Cpu,
    IReadOnlyList<RawCpu> LogicalCpu, ulong? MemoryTotalBytes, ulong? MemoryAvailableBytes,
    ulong? MemoryCachedBytes, RawCounter? Disk, RawCounter? SecondaryDisk, RawCounter? Network,
    IReadOnlyDictionary<int, RawProcess> Processes, int UnavailableProcesses,
    NetworkConnectionsFrame? Connections, double? MemoryPressure, ulong? CompressedBytes);

internal sealed class LinuxProcReader(string procRoot, string sysRoot, long clockTicksPerSecond)
{
    private readonly LinuxConnectionsReader _connections = new(procRoot, clockTicksPerSecond);
    private readonly LinuxNetworkReader _network = new(procRoot, sysRoot);
    internal static long? ReadStartMicroseconds(string procRoot, int pid, long ticksPerSecond)
    {
        try
        {
            using var reader = OpenProcessFile(Path.Combine(procRoot, pid.ToString(CultureInfo.InvariantCulture), "stat"));
            var stat = reader.ReadToEnd();
            var close = stat.LastIndexOf(')');
            if (close < 0) return null;
            var tail = stat.AsSpan(close + 1);
            Span<Range> fields = stackalloc Range[21];
            return tail.Split(fields, ' ', StringSplitOptions.RemoveEmptyEntries) > 19 &&
                long.TryParse(tail[fields[19]], CultureInfo.InvariantCulture, out var ticks)
                ? ticks * 1_000_000 / ticksPerSecond : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public long ClockTicksPerSecond => clockTicksPerSecond;

    public RawFrame Read(SamplingOptions options, LinuxMonitoringOptions monitoring, bool resourcesOnly = false)
    {
        var timestamp = DateTimeOffset.UtcNow;
        var clock = Stopwatch.GetTimestamp();
        var (cpu, cores) = ReadCpuCounters();
        var memory = ReadMemoryCounters();
        var (processes, unavailable) = resourcesOnly ? (new Dictionary<int, RawProcess>(), 0) :
            ReadProcesses(monitoring.CollectFileDescriptorCounts);
        var primaryDisk = ReadDisk(options.PrimaryDrive);
        var secondaryDisk = options.SecondaryDrive is "" || options.SecondaryDrive == primaryDisk?.Id ? null :
            ReadDisk(options.SecondaryDrive, primaryDisk?.Id);
        return new RawFrame(timestamp, clock, cpu, cores,
            memory.TryGetValue("MemTotal", out var memoryTotal) ? memoryTotal : null,
            memory.TryGetValue("MemAvailable", out var memoryAvailable) ? memoryAvailable : null,
            memory.TryGetValue("Cached", out var memoryCached) ? memoryCached : null,
            primaryDisk, secondaryDisk,
            _network.Read(options.NetworkInterfaceId, clock), processes, unavailable,
            !resourcesOnly && monitoring.CollectConnections ? _connections.Read(processes, unavailable, monitoring) : null,
            resourcesOnly ? null : MemoryPressure(),
            CompressedMemory(memory.GetValueOrDefault("Zswap"), memory.ContainsKey("Zswap")));
    }

    private (RawCpu Total, List<RawCpu> Cores) ReadCpuCounters()
    {
        var cpu = new RawCpu(0, 0);
        var cores = new List<RawCpu>();
        foreach (var line in File.ReadLines(Path.Combine(procRoot, "stat")))
        {
            if (line.StartsWith("cpu ", StringComparison.Ordinal)) cpu = ParseCpu(line);
            else if (line.StartsWith("cpu", StringComparison.Ordinal) && line.Length > 3 && char.IsAsciiDigit(line[3]))
                cores.Add(ParseCpu(line));
            else if (cores.Count > 0) break;
        }

        return (cpu, cores);
    }

    private Dictionary<string, ulong> ReadMemoryCounters()
    {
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

        return memory;
    }

    private (Dictionary<int, RawProcess> Processes, int Unavailable) ReadProcesses(bool collectFileDescriptors)
    {
        var processes = new Dictionary<int, RawProcess>();
        var unavailable = 0;
        foreach (var path in Directory.EnumerateDirectories(procRoot))
        {
            if (!int.TryParse(Path.GetFileName(path), CultureInfo.InvariantCulture, out var pid)) continue;
            try
            {
                var process = ParseProcess(path, pid, collectFileDescriptors);
                if (process is not null) processes.Add(pid, process);
                else unavailable++;
            }
            catch (IOException) { unavailable++; }
            catch (UnauthorizedAccessException) { unavailable++; }
        }

        return (processes, unavailable);
    }

    private double? MemoryPressure()
    {
        var text = LinuxHardwareReader.Text(procRoot, "pressure/memory");
        var some = text?.Split('\n').FirstOrDefault(line => line.StartsWith("some ", StringComparison.Ordinal));
        var field = some?.Split(' ').FirstOrDefault(word => word.StartsWith("avg10=", StringComparison.Ordinal));
        return field is not null && double.TryParse(field.AsSpan(6), CultureInfo.InvariantCulture, out var value) &&
            value is >= 0 and <= 100 ? value : null;
    }

    private ulong? CompressedMemory(ulong zswap, bool hasZswap)
    {
        var total = zswap;
        foreach (var disk in LinuxHardwareReader.Directories(Path.Combine(sysRoot, "block"), "zram*"))
        {
            var stat = LinuxHardwareReader.Text(disk, "mm_stat")?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (stat is not { Length: >= 3 } || Counter(stat[2]) is not { } allocated) continue;
            hasZswap = true;
            total += allocated;
        }
        return hasZswap ? total : null;
    }

    private RawProcess? ParseProcess(string path, int pid, bool collectFileDescriptors)
    {
        using var reader = OpenProcessFile(Path.Combine(path, "stat"));
        var stat = reader.ReadToEnd();
        if (ParseProcessStat(stat) is not { } parsed) return null;
        var ioBytes = ReadProcessIoBytes(path);
        var executable = ReadProcessExecutable(path);
        var startMicroseconds = parsed.StartTicks * 1_000_000 / clockTicksPerSecond;
        var descriptors = collectFileDescriptors ? ReadDescriptorCount(path, pid, startMicroseconds) : null;
        return new RawProcess(pid, parsed.Parent, parsed.Name,
            startMicroseconds, parsed.CpuTicks, ResidentBytes(parsed.ResidentPages),
            parsed.Threads, ioBytes, executable, descriptors);
    }

    private readonly record struct ProcessStat(int Parent, string Name, long StartTicks, ulong CpuTicks, long ResidentPages, long? Threads);

    private static ProcessStat? ParseProcessStat(string stat)
    {
        var open = stat.IndexOf('(');
        var close = stat.LastIndexOf(')');
        if (open < 0 || close <= open) return null;
        var tail = stat.AsSpan(close + 1);
        // Leave one slot for the unused fields after RSS.
        Span<Range> fields = stackalloc Range[23];
        if (tail.Split(fields, ' ', StringSplitOptions.RemoveEmptyEntries) < 22 ||
            !int.TryParse(tail[fields[1]], CultureInfo.InvariantCulture, out var parent) ||
            !ulong.TryParse(tail[fields[11]], CultureInfo.InvariantCulture, out var user) ||
            !ulong.TryParse(tail[fields[12]], CultureInfo.InvariantCulture, out var system) ||
            !long.TryParse(tail[fields[19]], CultureInfo.InvariantCulture, out var start) ||
            !long.TryParse(tail[fields[21]], CultureInfo.InvariantCulture, out var residentPages)) return null;
        long? threads = long.TryParse(tail[fields[17]], CultureInfo.InvariantCulture, out var count) ? count : null;
        return new ProcessStat(parent, stat[(open + 1)..close], start, user + system, residentPages, threads);
    }

    private static ulong? ResidentBytes(long pages) =>
        pages >= 0 ? (ulong)pages * (ulong)Environment.SystemPageSize : null;

    private static ulong? ReadProcessIoBytes(string path)
    {
        try
        {
            ulong? read = null, write = null;
            using var reader = OpenProcessFile(Path.Combine(path, "io"));
            while (reader.ReadLine() is { } line)
            {
                if (line.StartsWith("read_bytes:", StringComparison.Ordinal)) read = ParseCounter(line);
                if (line.StartsWith("write_bytes:", StringComparison.Ordinal)) write = ParseCounter(line);
            }
            return read + write;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    // These procfs files are small and StreamReader already buffers the reads.
    private static StreamReader OpenProcessFile(string path) =>
        new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1), bufferSize: 512);

    private static string ReadProcessExecutable(string path)
    {
        try { return new FileInfo(Path.Combine(path, "exe")).LinkTarget ?? ""; }
        catch (IOException) { return ""; }
        catch (UnauthorizedAccessException) { return ""; }
    }

    private long? ReadDescriptorCount(string path, int pid, long startMicroseconds)
    {
        try
        {
            var total = Directory.EnumerateFileSystemEntries(Path.Combine(path, "fd")).LongCount();
            return ReadStartMicroseconds(procRoot, pid, clockTicksPerSecond) == startMicroseconds ? total : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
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

    private static ulong? Counter(string field) =>
        ulong.TryParse(field, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static ulong? Sum(string left, string right) =>
        Counter(left) is { } first && Counter(right) is { } second && first <= ulong.MaxValue - second
            ? first + second : null;

    internal static RawCpu ParseCpu(string line)
    {
        var counters = line.AsSpan();
        Span<Range> fields = stackalloc Range[10];
        var fieldCount = counters.Split(fields, ' ', StringSplitOptions.RemoveEmptyEntries);
        ulong total = 0, idle = 0, user = 0, kernel = 0;
        // guest and guest_nice are already included in user and nice.
        for (var i = 1; i < fieldCount && i <= 8; i++)
        {
            if (!ulong.TryParse(counters[fields[i]], CultureInfo.InvariantCulture, out var value)) return new RawCpu(0, 0);
            total += value;
            if (i is 4 or 5) idle += value;
            if (i is 1 or 2) user += value;
            if (i is 3 or 6 or 7) kernel += value;
        }
        return new RawCpu(total, idle, user, kernel);
    }

    private static ulong? ParseCounter(string line) => ulong.TryParse(line.AsSpan(line.IndexOf(':') + 1).Trim(),
        CultureInfo.InvariantCulture, out var value) ? value : null;
}
