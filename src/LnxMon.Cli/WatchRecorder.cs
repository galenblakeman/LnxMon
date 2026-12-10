using System.Diagnostics;
using MonCore.Linux;
using MonCore.Monitoring;

internal sealed class WatchRecorder : IDisposable
{
    private const int MaxRetainedEntries = 500_000;
    private const string HistoryPrefix = "cli-history-";
    private const string HistoryExtension = ".lnxincident";
    private readonly FileStream _lease;
    private readonly LinuxLiveHistoryStore _history;
    private readonly string _trendPath;
    private readonly TimeSpan _retention;
    private readonly TimeSpan _interval;
    private readonly object _gate = new();
    private readonly Queue<MonitorSample> _samples = new();
    private ResourceTrendArchive _trends = new();
    private int _entries;
    private bool _dirty;
    private long _lastSave = Stopwatch.GetTimestamp();

    public WatchRecorder(string directory, int retention, int interval)
    {
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("--record-directory requires an absolute path.");
        directory = Path.GetFullPath(directory);
        if (OperatingSystem.IsLinux())
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else Directory.CreateDirectory(directory);
        string[] owned = [".lnxmon-cli.lock", "cli-trends.json.gz"];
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
                (!owned.Contains(Path.GetFileName(path), StringComparer.Ordinal) && !IsHistoryName(Path.GetFileName(path))) ||
                (File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0))
                throw new ArgumentException("Use an empty directory or an existing LnxMon CLI recording directory.");
        }
    }

    private static bool IsHistoryName(string name) => name.Length == HistoryPrefix.Length + 36 + HistoryExtension.Length &&
        name.StartsWith(HistoryPrefix, StringComparison.Ordinal) && name.EndsWith(HistoryExtension, StringComparison.Ordinal) &&
        Guid.TryParseExact(name.AsSpan(HistoryPrefix.Length, 36), "D", out _);

    public async Task<MonitorSample[]> RecoverAsync(CancellationToken token)
    {
        _trends = await ResourceTrendArchive.LoadAsync(_trendPath, token);
        _trends.BreakContinuity();
        var recovered = await _history.LoadAsync(_retention);
        foreach (var sample in recovered) AddToHistory(sample);
        return _samples.ToArray();
    }

    public void Record(MonitorSample sample)
    {
        lock (_gate)
        {
            AddToHistory(sample);
            _trends.Add(sample);
            _dirty = true;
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

    public async Task CheckpointAsync(bool force = false)
    {
        if (!force && Stopwatch.GetElapsedTime(_lastSave) < _interval) return;
        MonitorSample[] samples;
        ResourceTrendArchiveState trends;
        lock (_gate)
        {
            if (!_dirty || _samples.Count == 0) return;
            samples = _samples.ToArray();
            trends = _trends.Snapshot();
            _dirty = false;
        }
        var observations = samples.Select(sample => new IncidentObservation(sample, null, [], [], [])).ToArray();
        await _history.SaveAsync(new(IncidentRecording.CurrentVersion, Stopwatch.Frequency, observations,
            CaptureMetric.Cpu, observations.Length - 1));
        await ResourceTrendArchive.SaveAsync(_trendPath, trends);
        _lastSave = Stopwatch.GetTimestamp();
    }

    public void Dispose() => _lease.Dispose();
}
