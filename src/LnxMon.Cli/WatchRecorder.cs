using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using MonCore.Linux;
using MonCore.Monitoring;

internal sealed class WatchRecorder : IDisposable
{
    private const int MaxRetainedEntries = 500_000;
    private const string HistoryPrefix = "cli-history-";
    private const string HistoryExtension = ".lnxincident";
    private const string HistoryBackup = "cli-history.unreadable";
    private const string TrendBackup = "cli-trends.unreadable";
    private readonly FileStream _lease;
    private readonly LinuxLiveHistoryStore _history;
    private readonly string _trendPath;
    private readonly TimeSpan _retention;
    private readonly TimeSpan _interval;
    private readonly object _gate = new();
    private readonly Queue<MonitorSample> _samples = new();
    private ResourceTrendArchive _trends = new();
    private bool _saveHistory = true;
    private bool _saveTrends = true;
    private int _entries;
    private bool _historyDirty;
    private bool _trendsDirty;
    private long _lastSave = Stopwatch.GetTimestamp();

    public WatchRecorder(string directory, int retention, int interval)
    {
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("--record-directory requires an absolute path.");
        directory = Path.GetFullPath(directory);
        if (OperatingSystem.IsLinux())
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else Directory.CreateDirectory(directory);
        string[] owned = [".lnxmon-cli.lock", "cli-trends.json.gz", HistoryBackup, TrendBackup];
        ValidateDirectory();
        var marker = Path.Combine(directory, ".lnxmon-cli.lock");
        _lease = new FileStream(marker, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            ValidateDirectory();
            _history = new(Path.Combine(directory, $"{HistoryPrefix}{LinuxUsageArchiveStore.ReadBootId()}{HistoryExtension}"));
            _trendPath = Path.Combine(directory, "cli-trends.json.gz");
            _retention = TimeSpan.FromSeconds(retention);
            _interval = TimeSpan.FromSeconds(interval);
        }
        catch
        {
            _lease.Dispose();
            throw;
        }

        void ValidateDirectory()
        {
            if (Directory.EnumerateFileSystemEntries(directory).Any(path =>
                (!owned.Contains(Path.GetFileName(path), StringComparer.Ordinal) && !LinuxLiveHistoryStore.IsCheckpointName(Path.GetFileName(path), HistoryPrefix)) ||
                (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0))
                throw new ArgumentException("Use an empty directory or an existing LnxMon CLI recording directory.");
        }
    }

    public async Task<MonitorSample[]> RecoverAsync(CancellationToken token)
    {
        try { _history.PrunePreviousBoots(HistoryPrefix); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not remove old Watch checkpoints: {ex.Message}");
        }

        try
        {
            _trends = await ResourceTrendArchive.LoadAsync(_trendPath, token);
            _trends.BreakContinuity();
        }
        catch (Exception ex) when (IsArchiveReadError(ex))
        {
            _saveTrends = PreserveUnreadableArchive(_trendPath, TrendBackup, ex);
        }

        try
        {
            foreach (var sample in await _history.LoadAsync(_retention)) AddToHistory(sample);
        }
        catch (Exception ex) when (IsArchiveReadError(ex))
        {
            _saveHistory = PreserveUnreadableArchive(_history.Path, HistoryBackup, ex);
        }
        return _samples.ToArray();
    }

    private static bool IsArchiveReadError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or OverflowException;

    private static bool PreserveUnreadableArchive(string path, string backupName, Exception error)
    {
        Console.Error.WriteLine($"Could not recover {path}: {error.Message}");
        var backup = Path.Combine(Path.GetDirectoryName(path)!, backupName);
        try
        {
            File.Move(path, backup);
            Console.Error.WriteLine($"Unreadable Watch archive moved to {backup}.");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Could not preserve {path}: {ex.Message}. Saving this archive is disabled for this run.");
            return false;
        }
    }

    public void Record(MonitorSample sample)
    {
        lock (_gate)
        {
            AddToHistory(sample);
            _trends.Add(sample);
            _historyDirty = _saveHistory;
            _trendsDirty = _saveTrends;
        }
    }

    private void AddToHistory(MonitorSample sample)
    {
        _samples.Enqueue(sample);
        _entries += sample.Processes.Count;
        while (_samples.Count > 1 && (_samples.Count > 3600 || _entries > MaxRetainedEntries ||
            Stopwatch.GetElapsedTime(_samples.Peek().MonotonicTimestamp, sample.MonotonicTimestamp) > _retention))
            _entries -= _samples.Dequeue().Processes.Count;
    }

    public bool CheckpointDue => Stopwatch.GetElapsedTime(_lastSave) >= _interval;

    public async Task CheckpointAsync()
    {
        MonitorSample[]? samples;
        ResourceTrendArchiveState? trends;
        lock (_gate)
        {
            samples = _historyDirty ? _samples.ToArray() : null;
            trends = _trendsDirty ? _trends.Snapshot() : null;
            _historyDirty = false;
            _trendsDirty = false;
        }

        Exception? historyError = null;
        try
        {
            if (samples is not null)
            {
                try
                {
                    var observations = samples.Select(sample => new IncidentObservation(sample, null, [], [], [])).ToArray();
                    await _history.SaveAsync(new(IncidentRecording.CurrentVersion, Stopwatch.Frequency, observations,
                        CaptureMetric.Cpu, observations.Length - 1));
                }
                catch (Exception ex)
                {
                    lock (_gate) _historyDirty = true;
                    historyError = ex;
                }
            }

            if (trends is not null)
            {
                try { await ResourceTrendArchive.SaveAsync(_trendPath, trends); }
                catch
                {
                    lock (_gate) _trendsDirty = true;
                    if (historyError is not null)
                        Console.Error.WriteLine($"Watch history checkpoint could not be saved: {historyError.Message}");
                    throw;
                }
            }

            if (historyError is not null) ExceptionDispatchInfo.Throw(historyError);
        }
        finally
        {
            _lastSave = Stopwatch.GetTimestamp();
        }
    }

    public void Dispose() => _lease.Dispose();
}
