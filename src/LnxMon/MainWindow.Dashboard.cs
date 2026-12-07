using Avalonia.Controls;
using MonCore.Monitoring;

namespace LnxMon;

public partial class MainWindow
{
    private double _expandedHeight = 730;

    private void InitializeDashboard()
    {
        HistoryModeBox.ItemsSource = new[] { "Overview", "CPU", "Memory", "Disk activity", "Disk I/O", "Disk latency", "Network" };
        HistoryModeBox.SelectionChanged += (_, _) => UpdateHistoryPlot();
        HistoryModeBox.SelectedIndex = 0;
        ProcessorDetailsButton.IsCheckedChanged += (_, _) =>
        {
            ProcessorDetailsText.IsVisible = ProcessorDetailsButton.IsChecked == true;
            if (_current is { } sample) ShowDashboardSample(sample);
        };
        HardwareDetailsButton.IsCheckedChanged += (_, _) =>
        {
            HardwareDetailsText.IsVisible = HardwareDetailsButton.IsChecked == true;
            if (_current is { } sample) ShowDashboardSample(sample);
        };
        CompactBox.IsCheckedChanged += (_, _) => SetCompact(CompactBox.IsChecked == true);
    }

    private void SetCompact(bool compact)
    {
        if (compact)
        {
            _expandedHeight = Bounds.Height > 0 ? Bounds.Height : Height;
            ReturnToLive();
        }
        MainTabs.IsVisible = DeviceControls.IsVisible = DashboardFooter.IsVisible =
            ExportButton.IsVisible = ExportKindBox.IsVisible = !compact;
        MinHeight = compact ? 240 : 510;
        SizeToContent = compact ? SizeToContent.Height : SizeToContent.Manual;
        if (!compact) Height = _expandedHeight;
    }

    private void UpdateHistoryPlot()
    {
        var mode = (HistoryChartMode)Math.Max(HistoryModeBox.SelectedIndex, 0);
        HistoryChart.Mode = mode;
        HistoryLegend.Text = mode switch
        {
            HistoryChartMode.Overview => "CPU · blue   Memory · teal   Disk 1 · orange",
            HistoryChartMode.Cpu => "All processors · %",
            HistoryChartMode.Memory => "Used memory · %",
            HistoryChartMode.DiskActivity => "Disk 1 · blue   Disk 2 · teal   %",
            HistoryChartMode.DiskThroughput => "Disk 1 · blue   Disk 2 · teal   total bytes/s",
            HistoryChartMode.DiskLatency => "Disk 1 · blue   Disk 2 · teal   ms per completed I/O",
            _ => "Receive · blue   Send · teal   bytes/s"
        };
    }

    private void ShowDashboardSample(MonitorSample sample)
    {
        var resources = sample.Resources;
        CpuText.Text = Percent(sample.TotalCpuPercent);
        CpuBar.Value = sample.TotalCpuPercent ?? 0;
        var memoryPercent = resources.MemoryPercent;
        MemoryText.Text = memoryPercent is null ? "—" : $"{memoryPercent:0}% · {Size(resources.UsedMemoryBytes)}";
        MemoryBar.Value = memoryPercent ?? 0;
        DiskText.Text = Percent(resources.DiskActivePercent);
        DiskBar.Value = resources.DiskActivePercent ?? 0;
        NetworkText.Text = resources.NetworkName.Length == 0 ? "—" :
            $"{resources.NetworkName}  ↓ {Rate(resources.ReceiveBytesPerSecond)}  ↑ {Rate(resources.SendBytesPerSecond)}" +
            (resources.LinkBitsPerSecond is { } speed ? $" · link {speed / 1_000_000d:0.##} Mbps" : "");
        DiskRateText.Text = DiskSummary("Disk 1", resources.DiskName, resources.DiskReadBytesPerSecond,
            resources.DiskWriteBytesPerSecond, resources.DiskResponseSeconds, resources.DiskFreeBytes, resources.DiskTotalBytes);
        SecondaryDiskRateText.Text = DiskSummary("Disk 2", resources.SecondaryDiskName,
            resources.SecondaryDiskReadBytesPerSecond, resources.SecondaryDiskWriteBytesPerSecond,
            resources.SecondaryDiskResponseSeconds, resources.SecondaryDiskFreeBytes, resources.SecondaryDiskTotalBytes);
        DashboardMomentText.IsVisible = _selectedMoment is not null;
        DashboardMomentText.Text = $"Selected observation {sample.Timestamp.ToLocalTime():G}";
        if (HardwareDetailsText.IsVisible)
        {
            var cpu = resources.CpuTemperature is { } cpuTemperature ? $"{cpuTemperature.Celsius:0.#} °C" : "—";
            var gpu = resources.GpuName.Length == 0 ? "GPU —" : $"{resources.GpuName} · {Percent(resources.GpuPercent)}" +
                $" · VRAM {Size(resources.GpuMemoryUsedBytes)} / {Size(resources.GpuMemoryTotalBytes)}";
            if (resources.GpuThermals.FirstOrDefault()?.TemperatureCelsius is { } temperature) gpu += $" · {temperature:0.#} °C";
            HardwareDetailsText.Text = $"CPU temperature {cpu}   {gpu}";
        }
        if (ProcessorDetailsText.IsVisible)
            ProcessorDetailsText.Text = sample.LogicalProcessorPercents is { Count: > 0 } processors
                ? string.Join("   ", processors.Select((percent, index) => $"{index + 1}: {Percent(percent)}")) : "Unavailable";
    }

    private static string DiskSummary(string label, string name, double? read, double? write, double? response,
        ulong? free, ulong? capacity)
    {
        if (name.Length == 0) return $"{label} —";
        var latency = response is { } time ? $" · {time * 1000:0.##} ms" : "";
        var volume = capacity is { } total ? $" · {Size(free)} of {Size(total)} available" : "";
        return $"{name}  read {Rate(read)}  write {Rate(write)}{latency}{volume}";
    }
}
