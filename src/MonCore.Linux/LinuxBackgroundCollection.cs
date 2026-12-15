using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using MonCore.Monitoring;

namespace MonCore.Linux;

public static class LinuxBackgroundCollection
{
    internal static string StateDirectory => LinuxUsageArchiveStore.StatePath("background");
    public static string TrendPath => Path.Combine(StateDirectory, "trends.json.gz");
    private static string HealthPath => Path.Combine(StateDirectory, "health.json");

    public sealed record Health(DateTimeOffset? LastSample, DateTimeOffset? LastCheckpoint, string? Error);

    public static async Task RunUntilTerminatedAsync(CancellationToken token = default)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Background collection requires Linux.");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true;
            stop.Cancel();
        });
        await RunAsync(stop.Token).ConfigureAwait(false);
    }

    private static async Task RunAsync(CancellationToken token)
    {
        using var lease = AcquireLease();
        File.Delete(HealthPath);
        RemoveAbandonedTrendWrites();
        RemoveRecentFiles(temporaryOnly: true);
        var recent = new LinuxRecentBackgroundRecorder(StateDirectory);
        await recent.RestoreAsync().ConfigureAwait(false);
        ResourceTrendArchive archive;
        try { archive = await ResourceTrendArchive.LoadAsync(TrendPath, token).ConfigureAwait(false); }
        catch (Exception error) when (IsFileError(error) || error is JsonException)
        {
            PublishHealth(new Health(null, null, $"Cannot reopen the saved archive. {error.Message}"));
            throw;
        }
        archive.BreakContinuity();
        using var source = new LinuxFrameSource(() => new LinuxMonitoringOptions(HardwareSensors: false,
            ProcessTraffic: false) { CollectConnections = false });
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        var options = new SamplingOptions();
        var health = new Health(null, File.Exists(TrendPath) ? File.GetLastWriteTimeUtc(TrendPath) : null, null);
        var lastHealth = Stopwatch.GetTimestamp();
        var lastSave = lastHealth;
        var dirty = false;
        Task<Health>? pending = null;
        PublishHealth(health, recent.Error);
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                var sample = source.CaptureResources(options).Full;
                recent.Record(sample.IntervalSeconds > 5 ? sample with { IsGap = true } : sample);
                if (sample.IntervalSeconds is > 0 and <= 5 && !sample.IsGap)
                {
                    archive.Add(sample);
                    health = health with { LastSample = sample.Timestamp };
                    dirty = true;
                }
                else archive.BreakContinuity();

                if (pending is { IsCompleted: true })
                {
                    var saved = await pending.ConfigureAwait(false);
                    health = health with { LastCheckpoint = saved.LastCheckpoint, Error = saved.Error };
                    dirty |= saved.Error is not null;
                    pending = null;
                }
                if (pending is null && dirty && (health.LastCheckpoint is null && health.Error is null ||
                    Stopwatch.GetElapsedTime(lastSave) >= TimeSpan.FromMinutes(1)))
                {
                    var snapshot = archive.Snapshot();
                    var previous = health;
                    pending = Task.Run(() => SaveAsync(snapshot, previous));
                    lastSave = Stopwatch.GetTimestamp();
                    dirty = false;
                }
                if (Stopwatch.GetElapsedTime(lastHealth) >= TimeSpan.FromSeconds(8))
                {
                    PublishHealth(health, recent.Error);
                    lastHealth = Stopwatch.GetTimestamp();
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (pending is not null)
            {
                var saved = await pending.ConfigureAwait(false);
                health = health with { LastCheckpoint = saved.LastCheckpoint, Error = saved.Error };
                dirty |= saved.Error is not null;
            }
            if (dirty) health = await SaveAsync(archive.Snapshot(), health).ConfigureAwait(false);
            await recent.FlushAsync().ConfigureAwait(false);
            PublishHealth(health, recent.Error);
        }
    }

    private static async Task<Health> SaveAsync(ResourceTrendArchiveState snapshot, Health health)
    {
        try
        {
            await ResourceTrendArchive.SaveAsync(TrendPath, snapshot).ConfigureAwait(false);
            return health with { LastCheckpoint = DateTimeOffset.UtcNow, Error = null };
        }
        catch (Exception error) when (IsFileError(error))
        {
            Console.Error.WriteLine($"Background trends checkpoint failed: {error.Message}");
            return health with { Error = error.Message };
        }
    }

    public static void Clear()
    {
        if (!Directory.Exists(StateDirectory)) return;
        using var lease = AcquireLease();
        RemoveAbandonedTrendWrites();
        RemoveRecentFiles(temporaryOnly: false);
        foreach (var path in new[] { TrendPath, HealthPath, HealthPath + ".tmp" })
            File.Delete(path);
    }

    private static void RemoveRecentFiles(bool temporaryOnly)
    {
        var prefix = LinuxRecentBackgroundHistory.Prefix;
        foreach (var path in Directory.EnumerateFiles(StateDirectory))
        {
            var name = Path.GetFileName(path);
            if (!temporaryOnly && LinuxLiveHistoryStore.IsCheckpointName(name, prefix))
            {
                File.Delete(path);
                continue;
            }
            var temporaryName = name.Split('.');
            if (temporaryName is ["", var boot, "lnxincident", var id, "tmp"] &&
                LinuxLiveHistoryStore.IsCheckpointName(boot + ".lnxincident", prefix) &&
                Guid.TryParseExact(id, "N", out _))
                File.Delete(path);
        }
    }

    private static void RemoveAbandonedTrendWrites()
    {
        const string prefix = "trends.json.gz.";
        const string suffix = ".tmp";
        foreach (var path in Directory.EnumerateFiles(StateDirectory, prefix + "*" + suffix))
        {
            var name = Path.GetFileName(path);
            if (name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(suffix, StringComparison.Ordinal) &&
                name.Length == prefix.Length + 32 + suffix.Length &&
                Guid.TryParseExact(name.AsSpan(prefix.Length, 32), "N", out _))
                File.Delete(path);
        }
    }

    public static Health? ReadHealth()
    {
        try { return JsonSerializer.Deserialize<Health>(File.ReadAllText(HealthPath)); }
        catch (Exception error) when (IsFileError(error) || error is JsonException) { return null; }
    }

    private static void PublishHealth(Health health, string? recentError = null)
    {
        try
        {
            var temporary = HealthPath + ".tmp";
            var error = health.Error is null ? recentError :
                recentError is null ? health.Error : $"{health.Error} {recentError}";
            File.WriteAllText(temporary, JsonSerializer.Serialize(health with { Error = error }));
            File.Move(temporary, HealthPath, overwrite: true);
        }
        catch (Exception error) when (IsFileError(error))
        {
            Console.Error.WriteLine($"Background collector status could not be saved: {error.Message}");
        }
    }

    private static FileStream AcquireLease()
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Background collection requires Linux.");
        Directory.CreateDirectory(StateDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new FileStream(Path.Combine(StateDirectory, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static bool IsFileError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException;
}
