using Avalonia.Controls;
using MonCore.Linux;
using MonCore.Monitoring;
using static LnxMon.MainWindow;

namespace LnxMon;

public partial class PreferencesWindow
{
    internal event Action? DeviceDiscoveryRequested;
    private IReadOnlyList<LinuxGpuDevice> _gpuDevices = [];
    private ResourceSample? _deviceReadings;
    private string? _networkSelection;
    private long _nextDeviceRefresh;
    private bool _refreshingDeviceChoices;

    private sealed record DeviceChoice(string? Id, string Label, bool Disconnected = false)
    {
        public override string ToString() => Disconnected ? $"{Label} (disconnected)" : Label;
    }

    private void SetDeviceChoices(MonitoredDevices devices)
    {
        var disks = LinuxHardwareInventory.Disks();
        var interfaces = LinuxHardwareInventory.Interfaces();
        var diskChoices = disks.Select(name => new DeviceChoice(name, name)).ToArray();
        _refreshingDeviceChoices = true;
        try
        {
            SetChoices(PrimaryDiskBox, diskChoices, devices.PrimaryDisk);
            SetChoices(SecondaryDiskBox, diskChoices, devices.SecondaryDisk, allowNone: true);
            SetChoices(NetworkInterfaceBox, interfaces.Select(name => new DeviceChoice(name, name)), devices.NetworkInterface);
            RefreshGpuChoices(devices);
        }
        finally { _refreshingDeviceChoices = false; }
        ShowDeviceStatus();
    }

    private void RefreshGpuChoices(MonitoredDevices devices)
    {
        var choices = _gpuDevices.Select(device => new DeviceChoice(device.Id, device.Name));
        SetChoices(GpuChoice, choices, devices.GpuId, savedLabel: devices.GpuName);
    }

    private static void SetChoices(ComboBox box, IEnumerable<DeviceChoice> available, string? selected,
        bool allowNone = false, string? savedLabel = null)
    {
        var choices = new List<DeviceChoice> { new(null, "Automatic") };
        if (allowNone) choices.Add(new DeviceChoice("", "None"));
        choices.AddRange(available);
        var choice = FindOrAddDeviceChoice(choices, selected, savedLabel);
        if (HasSameDeviceChoices(box, choices, choice)) return;
        box.ItemsSource = choices;
        box.SelectedItem = choice;
    }

    private static DeviceChoice FindOrAddDeviceChoice(List<DeviceChoice> choices, string? selected, string? savedLabel)
    {
        var choice = choices.FirstOrDefault(option => option.Id == selected);
        if (choice is not null) return choice;
        choice = new DeviceChoice(selected, savedLabel ?? selected ?? "Saved device", Disconnected: true);
        choices.Add(choice);
        return choice;
    }

    private static bool HasSameDeviceChoices(ComboBox box, List<DeviceChoice> choices, DeviceChoice choice) =>
        box.ItemsSource is IEnumerable<DeviceChoice> old && old.SequenceEqual(choices) &&
        box.SelectedItem is DeviceChoice current && current == choice;

    private MonitoredDevices SelectedDevices()
    {
        var gpu = GpuChoice.SelectedItem as DeviceChoice;
        return new MonitoredDevices(SelectedDeviceId(PrimaryDiskBox), SelectedDeviceId(SecondaryDiskBox),
            SelectedDeviceId(NetworkInterfaceBox), gpu?.Id, gpu is { Id: not null } ? gpu.Label : null);
    }

    private static string? SelectedDeviceId(ComboBox box) => (box.SelectedItem as DeviceChoice)?.Id;

    private void UpdateDeviceReadings(ResourceSample resources, LinuxMeterReadings? readings)
    {
        _deviceReadings = resources;
        _networkSelection = readings?.NetworkSelection;
        if (readings is not null) _gpuDevices = readings.GpuDevices;
        if (!DevicesPage.IsVisible) return;

        RefreshDeviceChoicesIfDue();
        ShowDeviceStatus();
    }

    private void RefreshDeviceChoicesIfDue()
    {
        var now = Environment.TickCount64;
        if (now < _nextDeviceRefresh || DeviceChoiceDropDownOpen()) return;
        _nextDeviceRefresh = now + 2_000;
        SetDeviceChoices(SelectedDevices());
    }

    private bool DeviceChoiceDropDownOpen() =>
        PrimaryDiskBox.IsDropDownOpen || SecondaryDiskBox.IsDropDownOpen ||
        NetworkInterfaceBox.IsDropDownOpen || GpuChoice.IsDropDownOpen;

    private void ShowDeviceStatus()
    {
        if (!DevicesPage.IsVisible || _refreshingDeviceChoices) return;
        var primary = PrimaryDiskStatus(PrimaryDiskBox.SelectedItem as DeviceChoice, _deviceReadings);
        var secondary = SecondaryDiskStatus(SecondaryDiskBox.SelectedItem as DeviceChoice, _deviceReadings);
        DiskReadings.Text = primary + "\n" + secondary;
        NetworkReadings.Text = NetworkStatus(NetworkInterfaceBox.SelectedItem as DeviceChoice, _deviceReadings);
        GpuReadings.Text = GpuStatus(GpuChoice.SelectedItem as DeviceChoice, _deviceReadings);
    }

    private static string PrimaryDiskStatus(DeviceChoice? selected, ResourceSample? readings) => readings is { } disk
        ? DiskStatus(selected, "Disk 1", disk.DiskName, disk.DiskReadBytesPerSecond, disk.DiskWriteBytesPerSecond,
            disk.DiskResponseSeconds, disk.DiskFreeBytes, disk.DiskTotalBytes)
        : DiskStatus(selected, "Disk 1", null, null, null, null, null, null);

    private static string SecondaryDiskStatus(DeviceChoice? selected, ResourceSample? readings) => readings is { } disk
        ? DiskStatus(selected, "Disk 2", disk.SecondaryDiskName, disk.SecondaryDiskReadBytesPerSecond, disk.SecondaryDiskWriteBytesPerSecond,
            disk.SecondaryDiskResponseSeconds, disk.SecondaryDiskFreeBytes, disk.SecondaryDiskTotalBytes)
        : DiskStatus(selected, "Disk 2", null, null, null, null, null, null);

    private static string DiskStatus(DeviceChoice? selected, string name, string? active, double? read, double? write,
        double? latency, ulong? free, ulong? total)
    {
        var unavailable = DiskUnavailable(selected, active);
        if (unavailable is not null) return $"{name} · {unavailable}";
        var response = latency is { } seconds ? $" · {seconds * 1000:0.##} ms" : "";
        var capacity = total is { } bytes ? $" · {Size(free)} of {Size(bytes)} available" : "";
        return $"{name} · {active} · ↓ {Rate(read)} · ↑ {Rate(write)}{response}{capacity}";
    }

    private static string? DiskUnavailable(DeviceChoice? selected, string? active)
    {
        if (selected is { Disconnected: true }) return selected.ToString();
        if (selected is { Id: "" }) return "None";
        return HasSelectedDisk(selected, active) ? null : "Waiting for readings";
    }

    private static bool HasSelectedDisk(DeviceChoice? selected, string? active) =>
        !string.IsNullOrEmpty(active) && MatchesSelection(selected, active);

    private string NetworkStatus(DeviceChoice? selected, ResourceSample? readings)
    {
        if (selected is { Disconnected: true }) return $"{selected.Label} is disconnected.";
        if (readings is not { } resource || !HasSelectedNetwork(selected, resource))
            return "No readings for the selected interface.";
        return $"{NetworkMode(selected)}{resource.NetworkName} · ↓ {Rate(resource.ReceiveBytesPerSecond)} · ↑ {Rate(resource.SendBytesPerSecond)}";
    }

    private static bool HasSelectedNetwork(DeviceChoice? selected, ResourceSample readings) =>
        !string.IsNullOrEmpty(readings.NetworkName) && MatchesSelection(selected, readings.NetworkId);

    private string NetworkMode(DeviceChoice? selected) =>
        selected?.Id is null && _networkSelection is { } reason ? $"Automatic · {reason} · " : "";

    private string GpuStatus(DeviceChoice? selected, ResourceSample? readings)
    {
        if (selected is { Disconnected: true }) return $"{selected.Label} is disconnected.";
        if (_gpuDevices.Count == 0) return "No supported AMD or NVIDIA GPU detected.";
        return readings is { GpuName.Length: > 0 } && MatchesSelection(selected, readings.GpuId)
            ? $"{readings.GpuName} · {Percent(readings.GpuPercent)} utilization"
            : "No readings for the selected graphics processor.";
    }

    private static bool MatchesSelection(DeviceChoice? selected, string? activeId) =>
        selected?.Id is null || selected.Id == activeId;
}
