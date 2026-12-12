using MonCore.Linux;
using MonCore.Monitoring;

namespace LnxMon;

public partial class MainWindow
{
    private void InitializeMeterToolTips()
    {
        CpuGauge.EnableDetails("Share of total processor capacity.", CpuDetails);
        MemoryGauge.EnableDetails("Estimated physical memory in use.", MemoryDetails);
        DiskGauge.EnableDetails("Share of the sampling interval the disk was busy.", sample => DiskDetails(sample, false));
        SecondaryDiskMeter.EnableDetails("Share of the sampling interval the disk was busy.", sample => DiskDetails(sample, true));
        NetworkGauge.EnableDetails("Download rate on the selected interface.", NetworkDetails);
        GpuGauge.EnableDetails("Device-wide utilization of the monitored GPU.", GpuDetails);
    }

    private MeterDetails CpuDetails(MonitorSample sample)
    {
        var sensors = LiveMeterReadings(sample);
        var r = sample.Resources;
        var (frequency, userCpu, fanRpm) = CpuSensorDetails(sensors);
        return new MeterDetails(sample.Timestamp,
        [
            ("CPU speed", CpuSpeed(frequency)),
            ("Temperature", Temperature(r.CpuTemperature?.Celsius)),
            ("User CPU", GaugePercent(userCpu)),
            ("System CPU", GaugePercent(r.CpuKernelPercent)),
            ("Logical CPUs", LogicalProcessorCount(sample)),
            ("Processes", ProcessCount(r)),
            ("CPU fan", FanRpm(fanRpm))
        ], frequency?.Source);
    }

    private static (CpuFrequencyReading? Frequency, double? UserCpu, int? FanRpm)
        CpuSensorDetails(LinuxMeterReadings? sensors) => sensors is { } readings
            ? (readings.CpuFrequency, readings.UserCpuPercent, readings.CpuFanRpm) : default;

    private static string LogicalProcessorCount(MonitorSample sample) =>
        (sample.LogicalProcessorPercents?.Count ?? Environment.ProcessorCount).ToString("N0");

    private static string ProcessCount(ResourceSample resources) =>
        resources.ProcessCount?.ToString("N0") ?? "—";

    private static string FanRpm(int? reading) => reading is { } rpm ? $"{rpm:N0} RPM" : "—";

    private MeterDetails MemoryDetails(MonitorSample sample)
    {
        var r = sample.Resources;
        return new MeterDetails(sample.Timestamp,
        [
            ("Used", Size(r.UsedMemoryBytes)), ("Installed", Size(r.TotalMemoryBytes)),
            ("Available", Size(r.AvailableMemoryBytes)), ("Cached", Size(r.CachedBytes)),
            ("Compressed", Size(r.CompressionStoreBytes)),
            ("Pressure (10 s)", LiveMeterReadings(sample)?.MemoryPressure is { } pressure ? $"{pressure:0.##}%" : "—")
        ]);
    }

    private MeterDetails NetworkDetails(MonitorSample sample)
    {
        var r = sample.Resources;
        var name = DeviceName(r.NetworkName);
        if (LiveMeterReadings(sample)?.NetworkSelection is { } reason)
            name = $"Automatic · {name} · {reason}";
        return new MeterDetails(sample.Timestamp,
        [
            ("Interface", name), ("Link speed", MeterLink(r.LinkBitsPerSecond)),
            ("Download", Rate(r.ReceiveBytesPerSecond)), ("Upload", Rate(r.SendBytesPerSecond)),
            ("Session received", Size(r.ReceivedBytesSinceStart))
        ], "Gauge scale follows recent download peaks.");
    }

    private MeterDetails GpuDetails(MonitorSample sample)
    {
        var r = sample.Resources;
        var (clock, watts, rpm, target) = GpuSensorDetails(LiveMeterReadings(sample));
        return new MeterDetails(sample.Timestamp,
        [
            ("Adapter", DeviceName(r.GpuName)), ("Temperature", Temperature(r.GpuThermals.FirstOrDefault()?.TemperatureCelsius)),
            ("Graphics clock", GpuClockDetail(clock)),
            ("VRAM used", Size(r.GpuMemoryUsedBytes)), ("VRAM total", Size(r.GpuMemoryTotalBytes)),
            ("Shared memory", Size(r.GpuSharedMemoryUsedBytes)), ("Power", GpuPowerDetail(watts)),
            GpuFanDetail(rpm, target)
        ]);
    }

    private static (double? Clock, double? Watts, int? FanRpm, uint? Target)
        GpuSensorDetails(LinuxMeterReadings? sensors) => sensors is { } readings
            ? (readings.GpuClockMhz, readings.GpuWatts, readings.GpuFanRpm, readings.GpuFanTargetPercent) : default;

    private static string GpuClockDetail(double? reading) => reading is { } clock ? GpuClock(clock) : "—";

    private static string GpuPowerDetail(double? reading) => reading is { } watts ? $"{watts:0.#} W" : "—";

    private static (string, string) GpuFanDetail(int? rpm, uint? target)
    {
        var label = target is not null ? "Fan target" : "Fan";
        return (label, rpm is not null ? FanRpm(rpm) : target is { } percent ? $"{percent}%" : "—");
    }

    private sealed record DiskMeterDetails(string Name, double? Read, double? Write, double? Latency, ulong? Free,
        ulong? Capacity, double? Temperature);

    private MeterDetails DiskDetails(MonitorSample sample, bool second)
    {
        var disk = SelectDiskDetails(sample.Resources, second);
        return new MeterDetails(sample.Timestamp,
        [
            ("Device", DeviceName(disk.Name)),
            ("Read", Rate(disk.Read)),
            ("Write", Rate(disk.Write)),
            ("Latency", disk.Latency is { } seconds ? $"{seconds * 1000:0.##} ms" : "—"),
            ("Free", Size(disk.Free)),
            ("Capacity", Size(disk.Capacity)),
            ("Temperature", Temperature(disk.Temperature))
        ]);
    }

    private static DiskMeterDetails SelectDiskDetails(ResourceSample sample, bool second) => second
        ? new(sample.SecondaryDiskName, sample.SecondaryDiskReadBytesPerSecond, sample.SecondaryDiskWriteBytesPerSecond,
            sample.SecondaryDiskResponseSeconds, sample.SecondaryDiskFreeBytes, sample.SecondaryDiskTotalBytes,
            sample.SecondaryDiskTemperatureCelsius)
        : new(sample.DiskName, sample.DiskReadBytesPerSecond, sample.DiskWriteBytesPerSecond, sample.DiskResponseSeconds,
            sample.DiskFreeBytes, sample.DiskTotalBytes, sample.DiskTemperatureCelsius);

    private static string DeviceName(string? name) => string.IsNullOrWhiteSpace(name) ? "—" : name;
}
