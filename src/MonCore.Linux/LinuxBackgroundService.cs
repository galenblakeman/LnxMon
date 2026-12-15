namespace MonCore.Linux;

public static class LinuxBackgroundService
{
    private const string Unit = "lnxmon-collector.service";

    public sealed record Status(bool Available, bool Enabled, string Activity, string? Error);

    public static async Task<Status> ReadAsync()
    {
        var result = await RunAsync("show", "--property=LoadState,UnitFileState,ActiveState").ConfigureAwait(false);
        if (result.Error is { } error) return new(false, false, "", error);
        var properties = (result.Output ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (!properties.Contains("LoadState=loaded"))
            return new(false, false, "", "Install the LnxMon desktop Debian package to enable background collection.");

        const string activeKey = "ActiveState=";
        var activity = properties.FirstOrDefault(value => value.StartsWith(activeKey, StringComparison.Ordinal));
        return new(true, properties.Contains("UnitFileState=enabled") || properties.Contains("UnitFileState=enabled-runtime"),
            activity?[activeKey.Length..] ?? "", null);
    }

    public static async Task<string?> SetEnabledAsync(bool enabled)
    {
        var changed = await RunAsync(enabled ? "enable" : "disable").ConfigureAwait(false);
        if (changed.Error is not null) return changed.Error;
        var applied = await RunAsync(enabled ? "start" : "stop").ConfigureAwait(false);
        if (applied.Error is null) return null;
        var restored = await RunAsync(enabled ? "disable" : "enable").ConfigureAwait(false);
        return restored.Error is null ? applied.Error : $"{applied.Error}\nCould not restore the previous setting: {restored.Error}";
    }

    public static async Task<string?> ClearAsync()
    {
        var status = await ReadAsync().ConfigureAwait(false);
        var resume = status.Available && status.Activity is ("active" or "activating" or "reloading");
        if (resume)
        {
            var stopped = await RunAsync("stop").ConfigureAwait(false);
            if (stopped.Error is not null) return stopped.Error;
        }

        string? error = null;
        try { await Task.Run(LinuxBackgroundCollection.Clear).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { error = ex.Message; }
        finally
        {
            if (resume)
            {
                var started = await RunAsync("start").ConfigureAwait(false);
                if (started.Error is not null)
                    error = error is null ? $"History cleared. Could not restart collection: {started.Error}" :
                        $"{error}\nCould not restart collection: {started.Error}";
            }
        }
        return error;
    }

    private static Task<(string? Output, string? Error)> RunAsync(params string[] arguments) =>
        LinuxServiceInventory.RunAsync(LinuxServiceInventory.Executable, true, [.. arguments, "--", Unit], default,
            arguments[0] == "stop" ? TimeSpan.FromSeconds(20) : null);
}
