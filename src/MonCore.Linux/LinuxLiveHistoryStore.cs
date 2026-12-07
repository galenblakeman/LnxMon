using System.Diagnostics;
using MonCore.Monitoring;

namespace MonCore.Linux;

/// <summary>Restart checkpoints using the portable incident codec, scoped to a Linux boot.</summary>
public sealed class LinuxLiveHistoryStore(string? path = null)
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(10);
    public string Path { get; } = path ?? LinuxUsageArchiveStore.StatePath(
        System.IO.Path.Combine("history", $"live-{LinuxUsageArchiveStore.ReadBootId()}.lnxincident"));

    public Task<MonitorSample[]> LoadAsync() => Task.Run(() =>
    {
        if (!File.Exists(Path)) return [];
        return Recover(IncidentRecording.Load(Path), DateTimeOffset.UtcNow, Stopwatch.GetTimestamp());
    });

    public static MonitorSample[] Recover(IncidentRecording recording, DateTimeOffset now, long clock)
    {
        var observations = recording.Observations;
        if (observations.Length == 0) return [];
        var last = observations[^1].Sample;
        var age = now - last.Timestamp;
        if (age < TimeSpan.Zero || age >= Retention || last.MonotonicTimestamp <= 0) return [];

        var cutoff = now - Retention;
        // The collector’s first live observation already marks the restart as a gap.
        var anchor = clock - Math.Max(1, (long)(age.TotalSeconds * Stopwatch.Frequency));
        return observations.Select(frame => frame.Sample)
            .Where(sample => sample.Timestamp >= cutoff && sample.MonotonicTimestamp > 0)
            .Select(sample => sample with
            {
                MonotonicTimestamp = anchor -
                    (long)((last.MonotonicTimestamp - sample.MonotonicTimestamp) *
                           (decimal)Stopwatch.Frequency / recording.Frequency)
            })
            .Where(sample => sample.MonotonicTimestamp > 0)
            .ToArray();
    }

    public Task SaveAsync(IncidentRecording recording) => Task.Run(() =>
    {
        var directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!;
        if (OperatingSystem.IsLinux()) Directory.CreateDirectory(directory, UnixFileMode.UserRead |
            UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else Directory.CreateDirectory(directory);
        recording.Save(Path);
    });
}
