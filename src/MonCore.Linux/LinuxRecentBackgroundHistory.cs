using System.Diagnostics;
using MonCore.Monitoring;

namespace MonCore.Linux;

/// <summary>The collector's boot-scoped resource samples for the desktop chart.</summary>
public static class LinuxRecentBackgroundHistory
{
    internal const string Prefix = "recent-";
    internal static readonly TimeSpan Retention = TimeSpan.FromHours(1);
    private static readonly string BootId = LinuxUsageArchiveStore.ReadBootId();

    internal static LinuxLiveHistoryStore Store(string directory) =>
        new(Path.Combine(directory, $"{Prefix}{BootId}.lnxincident"));

    public static Task<MonitorSample[]> LoadAsync() =>
        Store(LinuxBackgroundCollection.StateDirectory).LoadAsync(Retention);

    public static bool Exists => File.Exists(Store(LinuxBackgroundCollection.StateDirectory).Path);

    public static IReadOnlyCollection<MonitorSample> FillChartGap(IReadOnlyCollection<MonitorSample> desktop,
        IReadOnlyList<MonitorSample> background, DateTimeOffset desktopRestoredThrough, DateTimeOffset liveFrom)
    {
        var fill = background.Where(sample => sample.Timestamp > desktopRestoredThrough && sample.Timestamp < liveFrom).ToArray();
        if (fill.Length == 0) return desktop;

        var tail = fill[^1];
        var connects = !tail.IsGap && liveFrom - tail.Timestamp <= TimeSpan.FromSeconds(3);
        // Desktop warm-up contributes no readings. Keep a trailing gap if background coverage stopped early.
        return desktop.TakeWhile(sample => sample.Timestamp <= desktopRestoredThrough)
            .Concat(fill)
            .Concat(desktop.SkipWhile(sample => sample.Timestamp <= desktopRestoredThrough)
                .Where(sample => !sample.IsGap || sample.Timestamp >= liveFrom ||
                    (!connects && sample.Timestamp > tail.Timestamp)))
            .ToArray();
    }
}

internal sealed class LinuxRecentBackgroundRecorder
{
    private readonly LinuxLiveHistoryStore _store;
    private readonly Queue<MonitorSample> _samples = new();
    private Task _pending = Task.CompletedTask;
    private long? _lastWrite;
    private bool _dirty;
    private DateTimeOffset _lastSample;
    private string? _readError;
    private volatile string? _writeError;

    internal LinuxRecentBackgroundRecorder(string directory) => _store = LinuxRecentBackgroundHistory.Store(directory);

    internal string? Error => _readError ?? _writeError;

    internal async Task RestoreAsync()
    {
        try
        {
            _store.PrunePreviousBoots(LinuxRecentBackgroundHistory.Prefix);
            foreach (var sample in await _store.LoadAsync(LinuxRecentBackgroundHistory.Retention).ConfigureAwait(false))
            {
                _samples.Enqueue(sample);
                _lastSample = sample.Timestamp;
            }
        }
        catch (Exception error) when (IsArchiveError(error))
        {
            _readError = $"Cannot reopen recent background history. {error.Message}";
            Console.Error.WriteLine(_readError);
        }
    }

    internal void Record(MonitorSample sample)
    {
        if (_readError is not null) return;
        if (_lastSample >= sample.Timestamp)
            _samples.Clear();
        _samples.Enqueue(sample);
        _lastSample = sample.Timestamp;
        while (_samples.Count > 1801 ||
               sample.Timestamp - _samples.Peek().Timestamp > LinuxRecentBackgroundHistory.Retention)
            _samples.Dequeue();
        _dirty = true;
        if (_pending.IsCompleted && (_lastWrite is null ||
            Stopwatch.GetElapsedTime(_lastWrite.Value) >= TimeSpan.FromSeconds(8)))
            QueueSave();
    }

    internal async Task FlushAsync()
    {
        await _pending.ConfigureAwait(false);
        if (_dirty || _writeError is not null) QueueSave();
        await _pending.ConfigureAwait(false);
    }

    private void QueueSave()
    {
        if (_samples.Count == 0) return;
        var observations = _samples.Select(sample => new IncidentObservation(sample, null, [], [], [])).ToArray();
        var recording = new IncidentRecording(IncidentRecording.CurrentVersion, Stopwatch.Frequency, observations,
            CaptureMetric.Cpu, observations.Length - 1);
        _lastWrite = Stopwatch.GetTimestamp();
        _dirty = false;
        _pending = SaveAsync(recording);
    }

    private async Task SaveAsync(IncidentRecording recording)
    {
        try
        {
            await _store.SaveAsync(recording).ConfigureAwait(false);
            _writeError = null;
        }
        catch (Exception error) when (IsArchiveError(error))
        {
            _writeError = $"Recent background checkpoint failed. {error.Message}";
            Console.Error.WriteLine(_writeError);
        }
    }

    private static bool IsArchiveError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or OverflowException or System.Text.Json.JsonException;
}
