using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using MonCore.Monitoring;
using static LnxMon.MainWindow;

namespace LnxMon;

public partial class HardwareInfoWindow : Window
{
    private readonly Func<MonitorSample?> _latestSample;
    private readonly TemperatureUnit _temperatureUnit;
    private HardwareSection[] _sections = [];
    private string _snapshotLabel = "";

    public HardwareInfoWindow() : this(() => null, TemperatureUnit.Celsius) { }

    internal HardwareInfoWindow(Func<MonitorSample?> latestSample, TemperatureUnit temperatureUnit)
    {
        InitializeComponent();
        _latestSample = latestSample;
        _temperatureUnit = temperatureUnit;
        Opened += async (_, _) => await RefreshAsync();
        RefreshButton.Click += async (_, _) => await RefreshAsync();
        CopyButton.Click += async (_, _) => await CopyAsync();
        CloseButton.Click += (_, _) => Close();
    }

    private async Task RefreshAsync()
    {
        RefreshButton.IsEnabled = CopyButton.IsEnabled = false;
        var model = await Task.Run(ReadProcessorModel);
        if (!IsVisible) return;

        var sample = _latestSample();
        var expanded = _sections.ToDictionary(section => section.Title, section => section.Expanded);
        _sections = Snapshot(sample, model);
        foreach (var section in _sections)
        {
            if (expanded.TryGetValue(section.Title, out var open)) section.Expanded = open;
        }
        Sections.ItemsSource = _sections;
        _snapshotLabel = sample is { } snapshot
            ? $"Live sample from {snapshot.Timestamp.ToLocalTime():T}"
            : "Waiting for a live hardware sample.";
        SnapshotStatus.Text = _snapshotLabel;
        RefreshButton.IsEnabled = CopyButton.IsEnabled = true;
    }

    private async Task CopyAsync()
    {
        if (Clipboard is not { } clipboard)
        {
            SnapshotStatus.Text = "Clipboard unavailable.";
            return;
        }

        var report = string.Join(Environment.NewLine + Environment.NewLine,
            _sections.Select(section => $"{section.Title}{Environment.NewLine}{section.Details}"));
        try
        {
            await clipboard.SetTextAsync($"LnxMon Hardware Info{Environment.NewLine}{_snapshotLabel}{Environment.NewLine}{Environment.NewLine}{report}");
            SnapshotStatus.Text = "Hardware details copied.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException)
        {
            SnapshotStatus.Text = $"Could not copy hardware details: {ex.Message}";
        }
    }

    private HardwareSection[] Snapshot(MonitorSample? sample, string model)
    {
        var resource = sample?.Resources;
        var cpu = resource?.CpuTemperature;
        var gpu = resource?.GpuThermals.FirstOrDefault();
        var cores = sample?.LogicalProcessorPercents;
        var logicalCount = cores is { Count: > 0 } ? cores.Count.ToString() : "—";
        return
        [
            new("System", RuntimeInformation.OSArchitecture.ToString(),
                $"{RuntimeInformation.OSDescription}\nArchitecture: {RuntimeInformation.OSArchitecture}\nRuntime: {RuntimeInformation.FrameworkDescription}", Expanded: true),
            new("Processor", model,
                $"{model}\nLogical CPUs sampled: {logicalCount}\nUtilization: {Percent(sample?.TotalCpuPercent)}\n" +
                $"Temperature: {Temperature(cpu?.Celsius)}" +
                (cores is { Count: > 0 } ? "\n\nLogical CPU utilization\n" +
                    string.Join("   ", cores.Select((value, index) => $"{index + 1}: {Percent(value)}")) : "")),
            new("Memory", Size(resource?.TotalMemoryBytes),
                $"Total: {Size(resource?.TotalMemoryBytes)}\nUsed: {Size(resource?.UsedMemoryBytes)} ({Percent(resource?.MemoryPercent)})\n" +
                $"Available: {Size(resource?.AvailableMemoryBytes)}\nCached: {Size(resource?.CachedBytes)}"),
            new("Graphics", Available(resource?.GpuName),
                $"Device: {Available(resource?.GpuName)}\nUtilization: {Percent(resource?.GpuPercent)}\n" +
                $"VRAM: {Size(resource?.GpuMemoryUsedBytes)} used / {Size(resource?.GpuMemoryTotalBytes)} total\nTemperature: {Temperature(gpu?.TemperatureCelsius)}"),
            new("Monitored storage", Available(resource?.DiskName),
                Disk("Disk 1", resource?.DiskName, resource?.DiskActivePercent, resource?.DiskReadBytesPerSecond,
                    resource?.DiskWriteBytesPerSecond, resource?.DiskFreeBytes, resource?.DiskTotalBytes, resource?.DiskTemperatureCelsius) + "\n\n" +
                Disk("Disk 2", resource?.SecondaryDiskName, resource?.SecondaryDiskActivePercent,
                    resource?.SecondaryDiskReadBytesPerSecond, resource?.SecondaryDiskWriteBytesPerSecond,
                    resource?.SecondaryDiskFreeBytes, resource?.SecondaryDiskTotalBytes, resource?.SecondaryDiskTemperatureCelsius)),
            new("Network", Available(resource?.NetworkName),
                $"Interface: {Available(resource?.NetworkName)}\nLink speed: " +
                (resource?.LinkBitsPerSecond is > 0 and var speed ? $"{speed / 1_000_000d:0.##} Mbps" : "—") +
                $"\nReceive: {Rate(resource?.ReceiveBytesPerSecond)}\nSend: {Rate(resource?.SendBytesPerSecond)}")
        ];
    }

    private string Disk(string label, string? name, double? activity, double? read, double? write, ulong? free, ulong? total, double? temperature) =>
        $"{label}: {Available(name)}\nActivity: {Percent(activity)}\nRead: {Rate(read)} · Write: {Rate(write)}\n" +
        $"Capacity: {Size(free)} free / {Size(total)} total\nTemperature: {Temperature(temperature)}";

    private static string Available(string? name) => string.IsNullOrWhiteSpace(name) ? "Unavailable" : name;
    private string Temperature(double? value) => TemperatureDisplay.Format(value, _temperatureUnit);

    private static string ReadProcessorModel()
    {
        if (!OperatingSystem.IsLinux()) return "Unavailable";
        try
        {
            foreach (var line in File.ReadLines("/proc/cpuinfo"))
            {
                var separator = line.IndexOf(':');
                if (separator < 0 || line[..separator].Trim() is not ("model name" or "Hardware")) continue;
                var model = line[(separator + 1)..].Trim();
                if (model.Length > 0) return model;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return "Unavailable";
    }

    private sealed class HardwareSection(string title, string summary, string details, bool Expanded = false)
    {
        public string Title { get; } = title;
        public string Summary { get; } = summary;
        public string Details { get; } = details;
        public bool Expanded { get; set; } = Expanded;
    }
}
