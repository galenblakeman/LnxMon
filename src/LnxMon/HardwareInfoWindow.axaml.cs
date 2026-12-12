using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using MonCore.Monitoring;
using MonCore.Linux;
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
        var model = await Task.Run(LinuxHardwareInventory.ReadProcessorModel) ?? "Unavailable";
        if (!IsVisible) return;

        ApplySnapshot(_latestSample(), model);
        RefreshButton.IsEnabled = CopyButton.IsEnabled = true;
    }

    private void ApplySnapshot(MonitorSample? sample, string model)
    {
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
        catch (Exception ex) when (IsClipboardError(ex))
        {
            SnapshotStatus.Text = $"Could not copy hardware details: {ex.Message}";
        }
    }

    private static bool IsClipboardError(Exception error) =>
        error is InvalidOperationException or IOException or TimeoutException;

    private HardwareSection[] Snapshot(MonitorSample? sample, string model)
    {
        var resource = sample?.Resources;
        return
        [
            new("System", RuntimeInformation.OSArchitecture.ToString(),
                $"{RuntimeInformation.OSDescription}\nArchitecture: {RuntimeInformation.OSArchitecture}\nRuntime: {RuntimeInformation.FrameworkDescription}", Expanded: true),
            ProcessorSection(sample, model),
            MemorySection(resource),
            GraphicsSection(resource),
            StorageSection(resource),
            NetworkSection(resource)
        ];
    }

    private HardwareSection ProcessorSection(MonitorSample? sample, string model)
    {
        var (logicalCount, logicalDetails) = LogicalCpuDetails(sample?.LogicalProcessorPercents);
        var temperature = Temperature(sample?.Resources.CpuTemperature?.Celsius);
        return new("Processor", model,
            $"{model}\nLogical CPUs sampled: {logicalCount}\nUtilization: {Percent(sample?.TotalCpuPercent)}\n" +
            $"Temperature: {temperature}" + logicalDetails);
    }

    private static (string Count, string Details) LogicalCpuDetails(IReadOnlyList<double?>? cores)
    {
        if (cores is not { Count: > 0 }) return ("—", "");
        return (cores.Count.ToString(), "\n\nLogical CPU utilization\n" +
            string.Join("   ", cores.Select((value, index) => $"{index + 1}: {Percent(value)}")));
    }

    private static HardwareSection MemorySection(ResourceSample? resource)
    {
        var total = Size(resource?.TotalMemoryBytes);
        return new("Memory", total, $"Total: {total}\nUsed: {MemoryUsage(resource)}\n" +
            $"Available: {Size(resource?.AvailableMemoryBytes)}\nCached: {Size(resource?.CachedBytes)}");
    }

    private static string MemoryUsage(ResourceSample? resource) =>
        $"{Size(resource?.UsedMemoryBytes)} ({Percent(resource?.MemoryPercent)})";

    private HardwareSection GraphicsSection(ResourceSample? resource)
    {
        var device = Available(resource?.GpuName);
        var gpu = resource?.GpuThermals.FirstOrDefault();
        return new("Graphics", device, $"Device: {device}\nUtilization: {Percent(resource?.GpuPercent)}\n" +
            $"VRAM: {GraphicsMemory(resource)}\nTemperature: {Temperature(gpu?.TemperatureCelsius)}");
    }

    private static string GraphicsMemory(ResourceSample? resource) =>
        $"{Size(resource?.GpuMemoryUsedBytes)} used / {Size(resource?.GpuMemoryTotalBytes)} total";

    private HardwareSection StorageSection(ResourceSample? resource) => new("Monitored storage", Available(resource?.DiskName),
        PrimaryDiskDetails(resource) + "\n\n" + SecondaryDiskDetails(resource));

    private string PrimaryDiskDetails(ResourceSample? resource) => resource is { } disk
        ? Disk("Disk 1", disk.DiskName, disk.DiskActivePercent, disk.DiskReadBytesPerSecond, disk.DiskWriteBytesPerSecond,
            disk.DiskFreeBytes, disk.DiskTotalBytes, disk.DiskTemperatureCelsius)
        : Disk("Disk 1", null, null, null, null, null, null, null);

    private string SecondaryDiskDetails(ResourceSample? resource) => resource is { } disk
        ? Disk("Disk 2", disk.SecondaryDiskName, disk.SecondaryDiskActivePercent, disk.SecondaryDiskReadBytesPerSecond,
            disk.SecondaryDiskWriteBytesPerSecond, disk.SecondaryDiskFreeBytes, disk.SecondaryDiskTotalBytes, disk.SecondaryDiskTemperatureCelsius)
        : Disk("Disk 2", null, null, null, null, null, null, null);

    private static HardwareSection NetworkSection(ResourceSample? resource)
    {
        var device = Available(resource?.NetworkName);
        return new("Network", device, $"Interface: {device}\nLink speed: {LinkSpeed(resource?.LinkBitsPerSecond)}" +
            $"\nReceive: {Rate(resource?.ReceiveBytesPerSecond)}\nSend: {Rate(resource?.SendBytesPerSecond)}");
    }

    private static string LinkSpeed(long? value) => value is > 0 and var speed ? $"{speed / 1_000_000d:0.##} Mbps" : "—";

    private string Disk(string label, string? name, double? activity, double? read, double? write, ulong? free, ulong? total, double? temperature) =>
        $"{label}: {Available(name)}\nActivity: {Percent(activity)}\nRead: {Rate(read)} · Write: {Rate(write)}\n" +
        $"Capacity: {Size(free)} free / {Size(total)} total\nTemperature: {Temperature(temperature)}";

    private static string Available(string? name) => string.IsNullOrWhiteSpace(name) ? "Unavailable" : name;
    private string Temperature(double? value) => TemperatureDisplay.Format(value, _temperatureUnit);

    private sealed class HardwareSection(string title, string summary, string details, bool Expanded = false)
    {
        public string Title { get; } = title;
        public string Summary { get; } = summary;
        public string Details { get; } = details;
        public bool Expanded { get; set; } = Expanded;
    }
}
