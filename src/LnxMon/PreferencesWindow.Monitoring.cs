using Avalonia.Controls;
using MonCore.Linux;
using MonCore.Monitoring;

namespace LnxMon;

public partial class PreferencesWindow
{
    internal event Action? FanDiscoveryRequested;
    private LinuxFanChannel[] _fanChoices = [];
    private string? _sensorStatus;
    private string? _trafficStatus;

    private void InitializeMonitoringPreferences(LinuxMonitoringOptions monitoring)
    {
        SensorsEnabled.IsChecked = monitoring.HardwareSensors;
        TrafficEnabled.IsChecked = monitoring.ProcessTraffic;
        SetFanChoices(CpuFanChoice, [], monitoring.CpuFan);
        SetFanChoices(GpuFanChoice, [], monitoring.GpuFan);
        SensorsEnabled.IsCheckedChanged += (_, _) => RefreshMonitoringStatus();
        TrafficEnabled.IsCheckedChanged += (_, _) => RefreshMonitoringStatus();
        RetrySensorsButton.Click += (_, _) =>
        {
            _sensorStatus = "Checking for sensors…";
            RefreshMonitoringStatus();
            FanDiscoveryRequested?.Invoke();
        };
        RefreshMonitoringStatus();
    }

    private static void SetFanChoices(ComboBox box, IEnumerable<LinuxFanChannel> channels, string? selected)
    {
        var choices = new List<DeviceChoice> { new(null, "Automatic") };
        choices.AddRange(channels.Select(fan => new DeviceChoice(fan.Id, fan.Name)));
        var choice = choices.FirstOrDefault(item => item.Id == selected);
        if (choice is null)
        {
            choice = new DeviceChoice(selected, "Saved channel (unavailable)");
            choices.Add(choice);
        }
        box.ItemsSource = choices;
        box.SelectedItem = choice;
    }

    private static string? SelectedFan(ComboBox box) => (box.SelectedItem as DeviceChoice)?.Id;

    private LinuxMonitoringOptions SelectedMonitoring() => new(SensorsEnabled.IsChecked == true, SelectedFan(CpuFanChoice),
        SelectedFan(GpuFanChoice), TrafficEnabled.IsChecked == true);

    private void UpdateMonitoringReadings(MonitorSample sample, LinuxMeterReadings? readings, TcpTrafficSnapshot? traffic)
    {
        RefreshFanChannels(readings);
        _sensorStatus = SensorStatus(sample.Resources, readings);
        _trafficStatus = TrafficStatus(traffic);
        RefreshMonitoringStatus();
    }

    private void RefreshFanChannels(LinuxMeterReadings? readings)
    {
        if (readings is null || _fanChoices.SequenceEqual(readings.FanChannels)) return;

        _fanChoices = readings.FanChannels.ToArray();
        SetFanChoices(CpuFanChoice, _fanChoices.Where(fan => !fan.IsGpu), SelectedFan(CpuFanChoice));
        SetFanChoices(GpuFanChoice, _fanChoices.Where(fan => fan.IsGpu), SelectedFan(GpuFanChoice));
    }

    private static string SensorStatus(ResourceSample resources, LinuxMeterReadings? readings)
    {
        var available = HasTemperatureReadings(resources) || HasOtherHardwareReadings(readings);
        var status = available ? "Live hardware readings available." : "No live hardware readings available on this system.";
        return status + CpuFanStatus(readings) + GpuFanStatus(readings);
    }

    private static bool HasTemperatureReadings(ResourceSample resources) =>
        resources.CpuTemperature is not null || resources.DiskTemperatureCelsius is not null ||
        resources.SecondaryDiskTemperatureCelsius is not null || resources.GpuThermals.Count > 0;

    private static bool HasOtherHardwareReadings(LinuxMeterReadings? readings) =>
        HasFanReadings(readings) || readings is { GpuWatts: not null } or { GpuClockMhz: not null };

    private static bool HasFanReadings(LinuxMeterReadings? readings) =>
        readings is { CpuFanRpm: not null } or { GpuFanRpm: not null } or { GpuFanTargetPercent: not null };

    private static string CpuFanStatus(LinuxMeterReadings? readings) =>
        readings?.CpuFanRpm is { } cpu ? $" CPU fan: {cpu:N0} RPM." : "";

    private static string GpuFanStatus(LinuxMeterReadings? readings)
    {
        if (readings?.GpuFanRpm is { } gpu) return $" GPU fan: {gpu:N0} RPM.";
        return readings?.GpuFanTargetPercent is { } target ? $" GPU fan target: {target}%." : "";
    }

    private static string? TrafficStatus(TcpTrafficSnapshot? traffic) => traffic switch
    {
        { Available: true } => $"TCP partial · {traffic.ObservedSockets} attributable sockets",
        { Available: false } => "TCP counters unavailable",
        _ => null
    };

    private void RefreshMonitoringStatus()
    {
        RefreshSensorStatus();
        RefreshTrafficStatus();
    }

    private void RefreshSensorStatus()
    {
        var sensors = SensorsEnabled.IsChecked == true;
        CpuFanChoice.IsEnabled = GpuFanChoice.IsEnabled = RetrySensorsButton.IsEnabled = sensors;
        SensorNavigationStatus.Text = sensors ? "" : "Off";
        SensorDetectionStatus.Text = sensors ? _sensorStatus ?? "Waiting for sensor detection…" : "Off";
    }

    private void RefreshTrafficStatus()
    {
        var traffic = TrafficEnabled.IsChecked == true;
        TrafficNavigationStatus.Text = traffic ? "TCP" : "Off";
        TrafficCoverageStatus.Text = traffic ? _trafficStatus ?? "TCP partial · Waiting for an observation" : "Off";
    }
}
