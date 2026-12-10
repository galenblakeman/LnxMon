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
        if (readings is not null && !_fanChoices.SequenceEqual(readings.FanChannels))
        {
            _fanChoices = readings.FanChannels.ToArray();
            SetFanChoices(CpuFanChoice, _fanChoices.Where(fan => !fan.IsGpu), SelectedFan(CpuFanChoice));
            SetFanChoices(GpuFanChoice, _fanChoices.Where(fan => fan.IsGpu), SelectedFan(GpuFanChoice));
        }

        var anySensors = sample.Resources.CpuTemperature is not null ||
            sample.Resources.DiskTemperatureCelsius is not null || sample.Resources.SecondaryDiskTemperatureCelsius is not null ||
            sample.Resources.GpuThermals.Count > 0 || readings is { CpuFanRpm: not null } or { GpuFanRpm: not null } or
                { GpuFanTargetPercent: not null } or { GpuWatts: not null } or { GpuClockMhz: not null };
        _sensorStatus = anySensors ? "Live hardware readings available." : "No live hardware readings available on this system.";
        if (readings?.CpuFanRpm is { } cpu) _sensorStatus += $" CPU fan: {cpu:N0} RPM.";
        if (readings?.GpuFanRpm is { } gpu) _sensorStatus += $" GPU fan: {gpu:N0} RPM.";
        else if (readings?.GpuFanTargetPercent is { } target) _sensorStatus += $" GPU fan target: {target}%.";
        _trafficStatus = traffic switch
        {
            { Available: true } => $"TCP partial · {traffic.ObservedSockets} attributable sockets",
            { Available: false } => "TCP counters unavailable",
            _ => null
        };
        RefreshMonitoringStatus();
    }

    private void RefreshMonitoringStatus()
    {
        var sensors = SensorsEnabled.IsChecked == true;
        CpuFanChoice.IsEnabled = GpuFanChoice.IsEnabled = RetrySensorsButton.IsEnabled = sensors;
        SensorNavigationStatus.Text = sensors ? "" : "Off";
        SensorDetectionStatus.Text = sensors ? _sensorStatus ?? "Waiting for sensor detection…" : "Off";
        var traffic = TrafficEnabled.IsChecked == true;
        TrafficNavigationStatus.Text = traffic ? "TCP" : "Off";
        TrafficCoverageStatus.Text = traffic ? _trafficStatus ?? "TCP partial · Waiting for an observation" : "Off";
    }
}
