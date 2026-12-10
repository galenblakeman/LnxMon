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
        if (height > 0 && _session?.LatestFull is { } sample) UpdateMeterReadouts(sample);
        if (settled) SavePreferences();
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

    private static string CpuSpeed(CpuFrequencyReading? frequency) => frequency is null ? "—" : $"{frequency.Gigahertz:0.00} GHz";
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
        var r = sample.Resources;
        var readings = LiveMeterReadings(sample);
        string Text(string value) => string.IsNullOrWhiteSpace(value) ? "—" : value;
        void Row(int col, int row, string label, string value, string? tip = null) =>
            MeterDetails.SetRow(col, row, label, value, tip);
        if (readings?.CpuFanRpm is { } rpm)
            Row(0, 0, "Fan", $"{rpm:N0} RPM");
        else
            Row(0, 0, "Processes", r.ProcessCount?.ToString("N0") ?? "—");
        Row(0, 1, "User", GaugePercent(readings?.UserCpuPercent), "CPU time in user mode, including nice");
        Row(0, 2, "System", Percent(r.CpuKernelPercent), "CPU time in kernel mode and interrupt handlers");

        Row(1, 0, "Pressure", readings?.MemoryPressure is { } pressure ? $"{pressure:0.##}%" : "—",
            "Share of the last 10 seconds when at least one task stalled on memory");
        Row(1, 1, "Compressed", Size(r.CompressionStoreBytes), "Memory occupied by zswap and zram where reported");
        Row(1, 2, "Cached", Size(r.CachedBytes));

        void Disk(int col, double? io, double? read, double? write, double? latency, ulong? free)
        {
            Row(col, 0, "I/O", Rate(io), $"Read: {Rate(read)}\nWrite: {Rate(write)}");
            Row(col, 1, "Latency", latency is { } seconds ? $"{seconds * 1000:0.##} ms" : "—",
                "Average latency of completed I/O in the sampling interval");
            Row(col, 2, "Free", Size(free));
        }
        Disk(2, r.DiskBytesPerSecond, r.DiskReadBytesPerSecond, r.DiskWriteBytesPerSecond, r.DiskResponseSeconds, r.DiskFreeBytes);
        if (SecondaryDiskMeter.IsVisible)
            Disk(3, r.SecondaryDiskBytesPerSecond, r.SecondaryDiskReadBytesPerSecond, r.SecondaryDiskWriteBytesPerSecond,
                r.SecondaryDiskResponseSeconds, r.SecondaryDiskFreeBytes);

        Row(4, 0, "Session", Size(r.ReceivedBytesSinceStart), "Bytes received since monitoring of this interface began");
        Row(4, 1, "Link", MeterLink(r.LinkBitsPerSecond));
        Row(4, 2, "Interface", Text(r.NetworkName));

        var fan = readings?.GpuFanRpm is { } gpuFan ? $"{gpuFan:N0} RPM" : null;
        var fanLabel = "Fan";
        if (fan is null && readings?.GpuFanTargetPercent is { } target)
        {
            fan = $"{target}%";
            fanLabel = "Fan target";
        }
        var power = readings?.GpuWatts is { } watts ? $"{watts:0.#} W" : "—";
        var hasVram = r.GpuMemoryUsedBytes is not null || r.GpuMemoryTotalBytes is > 0;
        var memory = hasVram ? Size(r.GpuMemoryUsedBytes) : Size(r.GpuSharedMemoryUsedBytes);
        var memoryLabel = hasVram || r.GpuSharedMemoryUsedBytes is null ? "VRAM" : "Shared";
        if (fan is not null)
        {
            Row(5, 0, fanLabel, fan);
            Row(5, 1, "Power", power);
            Row(5, 2, memoryLabel, memory);
        }
        else
        {
            Row(5, 0, "Power", power);
            Row(5, 1, memoryLabel, memory);
            Row(5, 2, "GPU", Text(r.GpuName));
        }
    }
}
