using MonCore.Monitoring;
using MonCore.Linux;

namespace LnxMon;

public partial class MainWindow
{
    private void SetMeterDetailsHeight(double height, bool settled)
    {
        MeterDetails.ShowHeight(height);
        UpdateMeterWindowMinimum();
        if (CompactMenu.IsChecked) Height = MinHeight;
        if (height > 0) RefreshMeterReadouts();
        if (settled) SavePreferences();
    }

    private void RefreshMeterReadouts()
    {
        if (_session?.LatestFull is { } sample) UpdateMeterReadouts(sample);
    }

    private void UpdateMeterWindowMinimum()
    {
        MinHeight = (CompactMenu.IsChecked ? 155 : 600) + MeterDetails.DetailsHeight;
        UpdateDashboardMinimumHeights();
    }

    private void ApplyMeterAppearance()
    {
        foreach (var gauge in new[] { CpuGauge, MemoryGauge, DiskGauge, SecondaryDiskMeter, NetworkGauge, GpuGauge })
            gauge.SetPresentation(_appearance.Gauge, CompactMenu.IsChecked);
    }

    private static string GaugePercent(double? value) => value is { } percent ? $"{percent:F1}%" : "—";

    private static double MeterNetworkScale(double peakBytesPerSecond)
    {
        var bits = Math.Max(1_000_000, peakBytesPerSecond * 8);
        var decade = Math.Pow(10, Math.Floor(Math.Log10(bits)));
        var relative = bits / decade;
        var step = relative <= 1 ? 1 : relative <= 2 ? 2 : relative <= 5 ? 5 : 10;
        return step * decade / 8;
    }

    private string DiskSubtitle(string name, double? io, double? temperature)
    {
        if (name.Length == 0) return "Unavailable";
        if (temperature is { } celsius) return $"{Rate(io)} · {Temperature(celsius)}";
        return io is null ? name : Rate(io);
    }

    private LinuxMeterReadings? LiveMeterReadings(MonitorSample? sample)
    {
        var readings = Volatile.Read(ref _linuxSource)?.MeterReadings;
        return sample is { IsGap: false } && readings?.Timestamp == sample.Timestamp ? readings : null;
    }

    private static string CpuSpeed(CpuFrequencyReading? frequency) => frequency is null ? "—" : CpuSpeed(frequency.Gigahertz);
    internal static string CpuSpeed(double gigahertz) => $"{gigahertz:0.00} GHz";
    internal static string MemorySubtitle(ResourceSample resources) =>
        $"{Size(resources.UsedMemoryBytes)} / {Size(resources.TotalMemoryBytes)}";
    private static string GpuClock(double clockMhz) => $"{clockMhz:0.#} MHz";
    private string Temperature(double? celsius) => TemperatureDisplay.Format(celsius, _appearance.Temperature);

    private static string MeterLink(long? bits) => bits switch
    {
        >= 1_000_000_000 and var gbps => $"{gbps / 1_000_000_000d:0.##} Gbps",
        > 0 and var mbps => $"{mbps / 1_000_000d:0.##} Mbps",
        _ => "—"
    };

    private void UpdateMeterReadouts(MonitorSample sample)
    {
        var resources = sample.Resources;
        var readings = LiveMeterReadings(sample);
        UpdateCpuReadouts(resources, readings);
        UpdateMemoryReadouts(resources, readings);
        UpdateDiskReadouts(2, resources.DiskBytesPerSecond, resources.DiskReadBytesPerSecond,
            resources.DiskWriteBytesPerSecond, resources.DiskResponseSeconds, resources.DiskFreeBytes);
        if (SecondaryDiskMeter.IsVisible)
            UpdateDiskReadouts(3, resources.SecondaryDiskBytesPerSecond, resources.SecondaryDiskReadBytesPerSecond,
                resources.SecondaryDiskWriteBytesPerSecond, resources.SecondaryDiskResponseSeconds, resources.SecondaryDiskFreeBytes);
        UpdateNetworkReadouts(resources);
        UpdateGpuReadouts(resources, readings);
    }

    private void UpdateCpuReadouts(ResourceSample resources, LinuxMeterReadings? readings)
    {
        if (readings?.CpuFanRpm is { } rpm)
            MeterDetails.SetRow(0, 0, "Fan", $"{rpm:N0} RPM");
        else
            MeterDetails.SetRow(0, 0, "Processes", ProcessCount(resources));
        MeterDetails.SetRow(0, 1, "User", GaugePercent(readings?.UserCpuPercent), "CPU time in user mode, including nice");
        MeterDetails.SetRow(0, 2, "System", Percent(resources.CpuKernelPercent), "CPU time in kernel mode and interrupt handlers");
    }

    private void UpdateMemoryReadouts(ResourceSample resources, LinuxMeterReadings? readings)
    {
        MeterDetails.SetRow(1, 0, "Pressure", readings?.MemoryPressure is { } pressure ? $"{pressure:0.##}%" : "—",
            "Share of the last 10 seconds when at least one task stalled on memory");
        MeterDetails.SetRow(1, 1, "Compressed", Size(resources.CompressionStoreBytes), "Memory occupied by zswap and zram where reported");
        MeterDetails.SetRow(1, 2, "Cached", Size(resources.CachedBytes));
    }

    private void UpdateDiskReadouts(int column, double? io, double? read, double? write, double? latency, ulong? free)
    {
        MeterDetails.SetRow(column, 0, "I/O", Rate(io), $"Read: {Rate(read)}\nWrite: {Rate(write)}");
        MeterDetails.SetRow(column, 1, "Latency", latency is { } seconds ? $"{seconds * 1000:0.##} ms" : "—",
            "Average latency of completed I/O in the sampling interval");
        MeterDetails.SetRow(column, 2, "Free", Size(free));
    }

    private void UpdateNetworkReadouts(ResourceSample resources)
    {
        MeterDetails.SetRow(4, 0, "Session", Size(resources.ReceivedBytesSinceStart),
            "Bytes received since monitoring of this interface began");
        MeterDetails.SetRow(4, 1, "Link", MeterLink(resources.LinkBitsPerSecond));
        MeterDetails.SetRow(4, 2, "Interface", MeterName(resources.NetworkName));
    }

    private void UpdateGpuReadouts(ResourceSample resources, LinuxMeterReadings? readings)
    {
        var (fanLabel, fan) = GpuFanReadout(readings);
        var (memoryLabel, memory) = GpuMemoryReadout(resources);
        var power = readings?.GpuWatts is { } watts ? $"{watts:0.#} W" : "—";
        if (fan is not null)
        {
            MeterDetails.SetRow(5, 0, fanLabel, fan);
            MeterDetails.SetRow(5, 1, "Power", power);
            MeterDetails.SetRow(5, 2, memoryLabel, memory);
        }
        else
        {
            MeterDetails.SetRow(5, 0, "Power", power);
            MeterDetails.SetRow(5, 1, memoryLabel, memory);
            MeterDetails.SetRow(5, 2, "GPU", MeterName(resources.GpuName));
        }
    }

    private static (string Label, string? Value) GpuFanReadout(LinuxMeterReadings? readings)
    {
        if (readings?.GpuFanRpm is { } rpm) return ("Fan", $"{rpm:N0} RPM");
        return readings?.GpuFanTargetPercent is { } target ? ("Fan target", $"{target}%") : ("Fan", null);
    }

    private static (string Label, string Value) GpuMemoryReadout(ResourceSample resources)
    {
        if (resources.GpuMemoryUsedBytes is not null || resources.GpuMemoryTotalBytes is > 0)
            return ("VRAM", Size(resources.GpuMemoryUsedBytes));
        return (resources.GpuSharedMemoryUsedBytes is null ? "VRAM" : "Shared", Size(resources.GpuSharedMemoryUsedBytes));
    }

    private static string MeterName(string value) => string.IsNullOrWhiteSpace(value) ? "—" : value;
}
