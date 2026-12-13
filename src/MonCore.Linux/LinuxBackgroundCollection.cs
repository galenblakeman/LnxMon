using System.Diagnostics;
using System.Text.Json;
using MonCore.Monitoring;

namespace MonCore.Linux;

public static class LinuxBackgroundCollection
{
    private static string DirectoryPath => LinuxUsageArchiveStore.StatePath("background");
    public static string TrendPath => Path.Combine(DirectoryPath, "trends.json.gz");
    private static string HealthPath => Path.Combine(DirectoryPath, "health.json");

    public sealed record Health(DateTimeOffset? LastSample, DateTimeOffset? LastCheckpoint, string? Error);

    public static async Task RunAsync(CancellationToken token)
    {
        using var lease = AcquireLease();
        File.Delete(HealthPath);
        RemoveAbandonedTrendWrites();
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
        PublishHealth(health);
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                var sample = source.CaptureResources(options).Full;
                if (sample.IsGap) archive.BreakContinuity();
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
                    PublishHealth(health);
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
            PublishHealth(health);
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
        if (!Directory.Exists(DirectoryPath)) return;
        using var lease = AcquireLease();
        RemoveAbandonedTrendWrites();
        foreach (var path in new[] { TrendPath, HealthPath, HealthPath + ".tmp" })
            File.Delete(path);
    }

    private static void RemoveAbandonedTrendWrites()
    {
        const string prefix = "trends.json.gz.";
        const string suffix = ".tmp";
        foreach (var path in Directory.EnumerateFiles(DirectoryPath, prefix + "*" + suffix))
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

    private static void PublishHealth(Health health)
    {
        try
        {
            var temporary = HealthPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(health));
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
        Directory.CreateDirectory(DirectoryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new FileStream(Path.Combine(DirectoryPath, "writer.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static bool IsFileError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException;
}
