using MonCore.Monitoring;

namespace MonCore.Linux;

/// <summary>Linux user-state location and boot-safe persistence for observed usage days.</summary>
public sealed class LinuxUsageArchiveStore
{
    public string Path { get; }
    public string LifetimeEpoch { get; }

    public LinuxUsageArchiveStore(string? path = null, string? lifetimeEpoch = null)
    {
        Path = path ?? StatePath("usage.json");
        LifetimeEpoch = lifetimeEpoch ?? ReadBootId();
    }

    public Task<UsageArchive> LoadAsync(CancellationToken token = default) =>
        UsageArchive.LoadAsync(Path, requireExisting: false, token,
            ProcessIdentityPolicy.ExactPaths, LifetimeEpoch);

    public Task SaveAsync(UsageArchiveState state, CancellationToken token = default) =>
        UsageArchive.SaveAsync(Path, state, token);

    internal static string StatePath(string fileName)
    {
        var stateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        if (string.IsNullOrWhiteSpace(stateHome) || !System.IO.Path.IsPathRooted(stateHome))
            stateHome = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".local", "state");
        return System.IO.Path.Combine(stateHome, "lnxmon", fileName);
    }

    internal static string ReadBootId()
    {
        try
        {
            var id = File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim();
            if (Guid.TryParse(id, out var bootId)) return bootId.ToString("D");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return Guid.NewGuid().ToString("D");
    }
}
