using System.Diagnostics;
using MonCore.Monitoring;

namespace MonCore.Linux;

/// <summary>Freeze the Linux session's retained observations into a portable incident.</summary>
public static class LinuxIncidentRecording
{
    private static readonly Dictionary<CaptureMetric, Func<MonitorSample, string?>> DeviceSelectors = new()
    {
        [CaptureMetric.PrimaryDisk] = PrimaryDisk,
        [CaptureMetric.PrimaryDiskTemperature] = PrimaryDisk,
        [CaptureMetric.PrimaryDiskLatency] = PrimaryDisk,
        [CaptureMetric.SecondaryDisk] = SecondaryDisk,
        [CaptureMetric.SecondaryDiskTemperature] = SecondaryDisk,
        [CaptureMetric.SecondaryDiskLatency] = SecondaryDisk,
        [CaptureMetric.Network] = sample => sample.Resources.NetworkId,
        [CaptureMetric.Gpu] = Gpu,
        [CaptureMetric.GpuTemperature] = Gpu,
    };

    private static string? PrimaryDisk(MonitorSample sample) => sample.Resources.DiskName;
    private static string? SecondaryDisk(MonitorSample sample) => sample.Resources.SecondaryDiskName;
    private static string? Gpu(MonitorSample sample) => sample.Resources.GpuId;

    /// <summary>Get the device identity reader for a capture metric that follows a selected device.</summary>
    public static Func<MonitorSample, string?>? CaptureDeviceSelector(CaptureMetric metric) =>
        DeviceSelectors.GetValueOrDefault(metric);

    /// <summary>Get the timeline metric that corresponds to a capture trigger.</summary>
    public static CaptureMetric TimelineMetric(CaptureMetric metric) => metric switch
    {
        CaptureMetric.Process or CaptureMetric.ApplicationCpu or CaptureMetric.ServiceCpu => CaptureMetric.Cpu,
        CaptureMetric.ApplicationMemory or CaptureMetric.ServiceMemory => CaptureMetric.Memory,
        CaptureMetric.ApplicationNetwork or CaptureMetric.ServiceNetwork => CaptureMetric.Network,
        _ => metric
    };

    public static IncidentRecording Capture(MonitorSession session, MonitorSample? selected, CaptureMetric metric)
    {
        ArgumentNullException.ThrowIfNull(session);
        var samples = session.History.Samples.ToArray();
        if (samples.Length == 0) throw new InvalidOperationException("No retained observations to save.");
        var selectedIndex = selected is null ? samples.Length - 1 :
            Array.FindIndex(samples, sample => SampleKey.Of(sample) == SampleKey.Of(selected));
        if (selectedIndex < 0) throw new InvalidOperationException("The selected observation is no longer retained.");

        var connections = session.Connections.Captures.ToDictionary(frame => SampleKey.Of(frame.Sample));
        var changes = IncidentTimeline.CaptureChanges(samples, session.UsageHistory);
        var observations = samples.Select(sample =>
        {
            var key = SampleKey.Of(sample);
            connections.TryGetValue(key, out var connection);
            changes.TryGetValue(key, out var change);
            return new IncidentObservation(sample, connection?.Network, connection?.Owners ?? [],
                change.Started, change.Stopped);
        }).ToArray();
        return new IncidentRecording(IncidentRecording.CurrentVersion, Stopwatch.Frequency,
            observations, metric, selectedIndex);
    }
}
