namespace MonCore.Linux;

public sealed record LinuxMonitoringOptions(bool HardwareSensors = true, string? CpuFan = null, string? GpuFan = null,
    bool ProcessTraffic = true, long TrafficEpoch = 0);

public sealed record LinuxFanChannel(string Id, string Name, bool IsGpu);

public sealed record LinuxGpuDevice(string Id, string Name);
