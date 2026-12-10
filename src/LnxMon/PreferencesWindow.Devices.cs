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
    private long _nextDeviceRefresh;
    private bool _refreshingDeviceChoices;

    private sealed record DeviceChoice(string? Id, string Label, bool Disconnected = false)
    {
        public override string ToString() => Disconnected ? $"{Label} (disconnected)" : Label;
    }

    private void SetDeviceChoices(MonitoredDevices devices)
    {
        var disks = DiscoverNames("/sys/block", name => !name.StartsWith("loop", StringComparison.Ordinal) &&
            !name.StartsWith("ram", StringComparison.Ordinal) && !name.StartsWith("zram", StringComparison.Ordinal));
        var interfaces = DiscoverNames("/sys/class/net", name => name != "lo");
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

    private static string[] DiscoverNames(string directory, Func<string, bool> include)
    {
        if (!OperatingSystem.IsLinux()) return [];
        try
        {
            return Directory.EnumerateDirectories(directory).Select(Path.GetFileName).OfType<string>()
                .Where(include).Order(StringComparer.Ordinal).ToArray();
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }

    private static void SetChoices(ComboBox box, IEnumerable<DeviceChoice> available, string? selected,
        bool allowNone = false, string? savedLabel = null)
    {
        var choices = new List<DeviceChoice> { new(null, "Automatic") };
        if (allowNone) choices.Add(new DeviceChoice("", "None"));
        choices.AddRange(available);
        var choice = choices.FirstOrDefault(option => option.Id == selected);
        if (choice is null)
        {
            choice = new DeviceChoice(selected, savedLabel ?? selected ?? "Saved device", Disconnected: true);
            choices.Add(choice);
        }
        if (box.ItemsSource is IEnumerable<DeviceChoice> old && old.SequenceEqual(choices) &&
            box.SelectedItem is DeviceChoice current && current == choice) return;
        box.ItemsSource = choices;
        box.SelectedItem = choice;
    }

    private MonitoredDevices SelectedDevices()
    {
        var gpu = GpuChoice.SelectedItem as DeviceChoice;
        return new MonitoredDevices((PrimaryDiskBox.SelectedItem as DeviceChoice)?.Id,
            (SecondaryDiskBox.SelectedItem as DeviceChoice)?.Id, (NetworkInterfaceBox.SelectedItem as DeviceChoice)?.Id,
            gpu?.Id, gpu?.Id is null ? null : gpu.Label);
    }

    private void UpdateDeviceReadings(ResourceSample resources, LinuxMeterReadings? readings)
    {
        _deviceReadings = resources;
        if (readings is not null) _gpuDevices = readings.GpuDevices;
        if (!DevicesPage.IsVisible) return;

        var now = Environment.TickCount64;
        if (now >= _nextDeviceRefresh && !PrimaryDiskBox.IsDropDownOpen && !SecondaryDiskBox.IsDropDownOpen &&
            !NetworkInterfaceBox.IsDropDownOpen && !GpuChoice.IsDropDownOpen)
        {
            _nextDeviceRefresh = now + 2_000;
            SetDeviceChoices(SelectedDevices());
        }
        ShowDeviceStatus();
    }

    private void ShowDeviceStatus()
    {
        if (!DevicesPage.IsVisible || _refreshingDeviceChoices) return;
        var r = _deviceReadings;
        string DiskStatus(ComboBox box, string name, string? active, double? read, double? write, double? latency, ulong? free, ulong? total)
        {
            var selected = box.SelectedItem as DeviceChoice;
            if (selected is { Disconnected: true }) return $"{name} · {selected}";
            if (selected?.Id == "") return $"{name} · None";
            if (string.IsNullOrEmpty(active) || selected?.Id is { } id && id != active)
                return $"{name} · Waiting for readings";
            var response = latency is { } seconds ? $" · {seconds * 1000:0.##} ms" : "";
            var capacity = total is { } bytes ? $" · {Size(free)} of {Size(bytes)} available" : "";
            return $"{name} · {active} · ↓ {Rate(read)} · ↑ {Rate(write)}{response}{capacity}";
        }

        DiskReadings.Text = DiskStatus(PrimaryDiskBox, "Disk 1", r?.DiskName, r?.DiskReadBytesPerSecond,
            r?.DiskWriteBytesPerSecond, r?.DiskResponseSeconds, r?.DiskFreeBytes, r?.DiskTotalBytes)
            + "\n" + DiskStatus(SecondaryDiskBox, "Disk 2", r?.SecondaryDiskName, r?.SecondaryDiskReadBytesPerSecond,
                r?.SecondaryDiskWriteBytesPerSecond, r?.SecondaryDiskResponseSeconds, r?.SecondaryDiskFreeBytes, r?.SecondaryDiskTotalBytes);

        var network = NetworkInterfaceBox.SelectedItem as DeviceChoice;
        NetworkReadings.Text = network is { Disconnected: true } ? $"{network.Label} is disconnected."
            : !string.IsNullOrEmpty(r?.NetworkName) && (network?.Id is null || network.Id == r.NetworkId)
                ? $"{r.NetworkName} · ↓ {Rate(r.ReceiveBytesPerSecond)} · ↑ {Rate(r.SendBytesPerSecond)}"
                : "No readings for the selected interface.";

        var gpu = GpuChoice.SelectedItem as DeviceChoice;
        GpuReadings.Text = gpu is { Disconnected: true } ? $"{gpu.Label} is disconnected."
            : _gpuDevices.Count == 0 ? "No supported AMD or NVIDIA GPU detected."
            : r is { GpuName.Length: > 0 } && (gpu?.Id is null || gpu.Id == r.GpuId)
                ? $"{r.GpuName} · {Percent(r.GpuPercent)} utilization"
                : "No readings for the selected graphics processor.";
    }
}
