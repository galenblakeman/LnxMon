using System.Diagnostics;
using MonCore.Monitoring;

namespace MonCore.Linux;

/// <summary>Restart checkpoints using the portable incident codec, scoped to a Linux boot.</summary>
public sealed class LinuxLiveHistoryStore(string? path = null)
{
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(10);
    public string Path { get; } = path ?? LinuxUsageArchiveStore.StatePath(
        System.IO.Path.Combine("history", $"live-{LinuxUsageArchiveStore.ReadBootId()}.lnxincident"));

    private const string Extension = ".lnxincident";

    public static bool IsCheckpointName(string name, string prefix) =>
        name.Length == prefix.Length + 36 + Extension.Length &&
        name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(Extension, StringComparison.Ordinal) &&
        Guid.TryParseExact(name.AsSpan(prefix.Length, 36), "D", out _);

    public void PrunePreviousBoots(string prefix)
    {
        var directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path))!;
        if (!Directory.Exists(directory)) return;

        var current = System.IO.Path.GetFileName(Path);
        foreach (var file in Directory.EnumerateFiles(directory, $"{prefix}*{Extension}"))
        {
            var name = System.IO.Path.GetFileName(file);
            if (name != current && IsCheckpointName(name, prefix) &&
                (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                File.Delete(file);
        }
    }

    public Task<MonitorSample[]> LoadAsync(TimeSpan? retention = null) => Task.Run(() =>
    {
        if (!File.Exists(Path)) return [];
        return Recover(IncidentRecording.Load(Path), DateTimeOffset.UtcNow, Stopwatch.GetTimestamp(), retention);
    });

    public static MonitorSample[] Recover(IncidentRecording recording, DateTimeOffset now, long clock, TimeSpan? retention = null)
    {
        var window = retention ?? Retention;
        var observations = recording.Observations;
        if (observations.Length == 0) return [];
        var last = observations[^1].Sample;
        var age = now - last.Timestamp;
        if (age < TimeSpan.Zero || age >= window || last.MonotonicTimestamp <= 0) return [];

        var cutoff = now - window;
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
