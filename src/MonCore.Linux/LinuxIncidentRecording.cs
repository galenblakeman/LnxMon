using System.Diagnostics;
using MonCore.Monitoring;

namespace MonCore.Linux;

/// <summary>Freeze the Linux session's retained observations into a portable incident.</summary>
public static class LinuxIncidentRecording
{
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
