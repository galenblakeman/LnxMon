using MonCore.Monitoring;

namespace LnxMon;

public partial class MainWindow
{
    private void InitializeMeterToolTips()
    {
        CpuGauge.EnableDetails("Share of total processor capacity.", sample =>
        {
            var sensors = LiveMeterReadings(sample);
            var r = sample.Resources;
            return new MeterDetails(sample.Timestamp,
            [
                ("CPU speed", CpuSpeed(sensors?.CpuFrequency)),
                ("Temperature", Temperature(r.CpuTemperature?.Celsius)),
                ("User CPU", GaugePercent(sensors?.UserCpuPercent)),
                ("System CPU", GaugePercent(r.CpuKernelPercent)),
                ("Logical CPUs", (sample.LogicalProcessorPercents?.Count ?? Environment.ProcessorCount).ToString("N0")),
                ("Processes", r.ProcessCount?.ToString("N0") ?? "—"),
                ("CPU fan", sensors?.CpuFanRpm is { } rpm ? $"{rpm:N0} RPM" : "—")
            ], sensors?.CpuFrequency?.Source);
        });
        MemoryGauge.EnableDetails("Estimated physical memory in use.", sample =>
        {
            var r = sample.Resources;
            return new MeterDetails(sample.Timestamp,
            [
                ("Used", Size(r.UsedMemoryBytes)), ("Installed", Size(r.TotalMemoryBytes)),
                ("Available", Size(r.AvailableMemoryBytes)), ("Cached", Size(r.CachedBytes)),
                ("Compressed", Size(r.CompressionStoreBytes)),
                ("Pressure (10 s)", LiveMeterReadings(sample)?.MemoryPressure is { } pressure ? $"{pressure:0.##}%" : "—")
            ]);
        });
        DiskGauge.EnableDetails("Share of the sampling interval the disk was busy.", sample => DiskDetails(sample, false));
        SecondaryDiskMeter.EnableDetails("Share of the sampling interval the disk was busy.", sample => DiskDetails(sample, true));
        NetworkGauge.EnableDetails("Download rate on the selected interface.", sample =>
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
        });
        GpuGauge.EnableDetails("Device-wide utilization of the monitored GPU.", sample =>
        {
            var r = sample.Resources;
            var sensors = LiveMeterReadings(sample);
            return new MeterDetails(sample.Timestamp,
            [
                ("Adapter", DeviceName(r.GpuName)), ("Temperature", Temperature(r.GpuThermals.FirstOrDefault()?.TemperatureCelsius)),
                ("Graphics clock", sensors?.GpuClockMhz is { } clockMhz ? GpuClock(clockMhz) : "—"),
                ("VRAM used", Size(r.GpuMemoryUsedBytes)), ("VRAM total", Size(r.GpuMemoryTotalBytes)),
                ("Shared memory", Size(r.GpuSharedMemoryUsedBytes)), ("Power", sensors?.GpuWatts is { } watts ? $"{watts:0.#} W" : "—"),
                (sensors?.GpuFanTargetPercent is not null ? "Fan target" : "Fan",
                    sensors?.GpuFanRpm is { } rpm ? $"{rpm:N0} RPM" :
                    sensors?.GpuFanTargetPercent is { } target ? $"{target}%" : "—")
            ]);
        });
    }

    private MeterDetails DiskDetails(MonitorSample sample, bool second)
    {
        var r = sample.Resources;
        var latency = second ? r.SecondaryDiskResponseSeconds : r.DiskResponseSeconds;
        return new MeterDetails(sample.Timestamp,
        [
            ("Device", DeviceName(second ? r.SecondaryDiskName : r.DiskName)),
            ("Read", Rate(second ? r.SecondaryDiskReadBytesPerSecond : r.DiskReadBytesPerSecond)),
            ("Write", Rate(second ? r.SecondaryDiskWriteBytesPerSecond : r.DiskWriteBytesPerSecond)),
            ("Latency", latency is { } seconds ? $"{seconds * 1000:0.##} ms" : "—"),
            ("Free", Size(second ? r.SecondaryDiskFreeBytes : r.DiskFreeBytes)),
            ("Capacity", Size(second ? r.SecondaryDiskTotalBytes : r.DiskTotalBytes)),
            ("Temperature", Temperature(second ? r.SecondaryDiskTemperatureCelsius : r.DiskTemperatureCelsius))
        ]);
    }

    private static string DeviceName(string? name) => string.IsNullOrWhiteSpace(name) ? "—" : name;
}
