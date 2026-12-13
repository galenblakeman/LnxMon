using System.Diagnostics;
using System.Globalization;
using MonCore.Monitoring;
using System.Text.Json;

namespace MonCore.Linux;

public sealed record LinuxService(string Unit, string Load, string Active, string Sub, string Description,
    string? Enablement = null)
{
    public ProcessLifetimeIdentity? MainProcess { get; init; }
}

public sealed record LinuxServiceInventoryResult(IReadOnlyList<LinuxService> Services, string? Error,
    string? Warning = null)
{
    public bool Available => Error is null;
}

public enum LinuxServiceAction { Start, Stop, Restart }

public sealed record LinuxServiceJob(uint Id, string Unit, string Type, string State);

public sealed record LinuxServiceJobsResult(IReadOnlyList<LinuxServiceJob> Jobs, string? Error);

public sealed record LinuxStartupUnit(string Unit, string Enablement);
public sealed record LinuxStartupUnitsResult(IReadOnlyList<LinuxStartupUnit> Units, string? Error);

/// <summary>Systemd service inventory, pending jobs and explicitly requested actions.</summary>
public static class LinuxServiceInventory
{
    internal static string Executable => File.Exists("/usr/bin/systemctl") ? "/usr/bin/systemctl" : "/bin/systemctl";

    public static Task<LinuxServiceInventoryResult> ReadAsync(CancellationToken cancellationToken = default) =>
        ReadAsync(user: false, cancellationToken);

    public static async Task<LinuxServiceInventoryResult> ReadAsync(bool user, CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsLinux()) return new([], "systemd service inventory requires Linux");
        var executable = Executable;
        if (!File.Exists(executable)) return new([], "systemctl is unavailable");
        return await ReadInventoryAsync((arguments, token) => RunAsync(executable, user, arguments, token), cancellationToken);
    }

    internal static async Task<LinuxServiceInventoryResult> ReadInventoryAsync(
        Func<string[], CancellationToken, Task<(string? Output, string? Error)>> run,
        CancellationToken token, string procRoot = "/proc", long? ticksPerSecond = null)
    {
        var liveResponse = await run(["list-units", "--type=service", "--all", "--output=json"], token);
        var live = ParseLiveResponse(liveResponse);
        var filesResponse = await run(["list-unit-files", "--type=service", "--all", "--output=json"], token);
        var merged = Merge(live, filesResponse.Output, filesResponse.Error);
        var activeUnits = live.Services.Where(IsActiveService).Select(service => service.Unit).Where(IsControllableUnit).ToArray();
        if (activeUnits.Length == 0) return merged;

        var identities = await ReadServiceIdentitiesAsync(run, activeUnits, procRoot,
            ticksPerSecond ?? LinuxFrameSource.ReadClockTicksPerSecond(), token);
        return merged with
        {
            Services = merged.Services.Select(service => AttachServiceIdentity(service, identities)).ToArray()
        };
    }

    private static LinuxServiceInventoryResult ParseLiveResponse((string? Output, string? Error) response) =>
        response.Output is { } output ? Parse(output) : new([], response.Error);

    private static bool IsActiveService(LinuxService service) => service.Active is "active" or "activating" or "reloading";

    private static async Task<Dictionary<string, ProcessLifetimeIdentity>> ReadServiceIdentitiesAsync(
        Func<string[], CancellationToken, Task<(string? Output, string? Error)>> run, string[] units,
        string procRoot, long ticksPerSecond, CancellationToken token)
    {
        var identities = new Dictionary<string, ProcessLifetimeIdentity>(StringComparer.Ordinal);
        foreach (var batch in units.Chunk(64))
        {
            var response = await run(["show", "--property=Id,MainPID,ControlGroup", "--", .. batch], token);
            if (response.Output is not { } output) continue;
            foreach (var pair in ParseMainProcesses(output, procRoot, ticksPerSecond))
                identities[pair.Key] = pair.Value;
        }
        return identities;
    }

    private static LinuxService AttachServiceIdentity(LinuxService service,
        Dictionary<string, ProcessLifetimeIdentity> identities) =>
        identities.TryGetValue(service.Unit, out var identity) ? service with { MainProcess = identity } : service;

    internal static async Task<ProcessLifetimeIdentity?> ReadMainProcessAsync(string unit, bool user, CancellationToken token)
    {
        var response = await RunAsync(Executable, user,
            ["show", "--property=Id,MainPID,ControlGroup", "--", unit], token);
        if (response.Output is not { } output) return null;
        var processes = ParseMainProcesses(output, "/proc", LinuxFrameSource.ReadClockTicksPerSecond());
        return processes.TryGetValue(unit, out var identity) ? identity : null;
    }

    internal static IReadOnlyDictionary<string, ProcessLifetimeIdentity> ParseMainProcesses(string output, string procRoot,
        long ticksPerSecond)
    {
        var identities = new Dictionary<string, ProcessLifetimeIdentity>(StringComparer.Ordinal);
        var unit = "";
        var cgroup = "";
        var pid = 0;
        foreach (var line in output.Replace("\r", "", StringComparison.Ordinal).Split('\n').Append(""))
        {
            if (line.Length == 0)
            {
                if (IsControllableUnit(unit) && pid > 0 && cgroup.Length > 1 && cgroup[0] == '/' &&
                    VerifyMainProcess(procRoot, pid, cgroup, ticksPerSecond) is { } identity)
                    identities[unit] = identity;
                unit = cgroup = "";
                pid = 0;
            }
            else if (line.StartsWith("Id=", StringComparison.Ordinal)) unit = line[3..];
            else if (line.StartsWith("ControlGroup=", StringComparison.Ordinal)) cgroup = line[13..];
            else if (line.StartsWith("MainPID=", StringComparison.Ordinal))
                int.TryParse(line.AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out pid);
        }
        return identities;
    }

    private static ProcessLifetimeIdentity? VerifyMainProcess(string procRoot, int pid, string cgroup, long ticksPerSecond)
    {
        var start = LinuxProcReader.ReadStartMicroseconds(procRoot, pid, ticksPerSecond);
        if (start is null) return null;

        try
        {
            var path = Path.Combine(procRoot, pid.ToString(CultureInfo.InvariantCulture), "cgroup");
            var verified = File.ReadLines(path).Any(line =>
            {
                var fields = line.Split(':', 3);
                return fields.Length == 3 && (fields[1] is "" or "name=systemd") &&
                    (fields[2] == cgroup || fields[2].StartsWith(cgroup + "/", StringComparison.Ordinal));
            });
            if (verified && LinuxProcReader.ReadStartMicroseconds(procRoot, pid, ticksPerSecond) == start)
                return new ProcessLifetimeIdentity(pid, start.Value, ProcessLifetimeDomain.UnixMicroseconds);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    public static string? ReadUnifiedProcessGroup(ProcessLifetimeIdentity identity) =>
        ReadUnifiedProcessGroup(identity, "/proc", LinuxFrameSource.ReadClockTicksPerSecond());

    internal static string? ReadUnifiedProcessGroup(ProcessLifetimeIdentity identity, string procRoot, long ticks)
    {
        var pid = identity.ProcessId;
        if (LinuxProcReader.ReadStartMicroseconds(procRoot, pid, ticks) != identity.StartToken) return null;
        try
        {
            var path = Path.Combine(procRoot, pid.ToString(CultureInfo.InvariantCulture), "cgroup");
            var group = File.ReadLines(path).FirstOrDefault(line => line.StartsWith("0::/", StringComparison.Ordinal));
            return group is not null && LinuxProcReader.ReadStartMicroseconds(procRoot, pid, ticks) == identity.StartToken
                ? group[3..] : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public static async Task<LinuxStartupUnitsResult> ReadStartupUnitsAsync(bool user,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(Executable)) return new([], "systemctl is unavailable");
        var response = await RunAsync(Executable, user,
            ["list-unit-files", "--type=service,socket,timer,path,target", "--all", "--output=json"], cancellationToken);
        return ParseUnitFiles(response.Output, response.Error);
    }

    public static Task<LinuxServiceJobsResult> ReadJobsAsync(bool user, CancellationToken cancellationToken = default)
    {
        var executable = Executable;
        if (!OperatingSystem.IsLinux() || !File.Exists(executable))
            return Task.FromResult(new LinuxServiceJobsResult([], "systemctl is unavailable"));
        return ReadJobsAsync((arguments, token) => RunAsync(executable, user, arguments, token), cancellationToken);
    }

    internal static async Task<LinuxServiceJobsResult> ReadJobsAsync(
        Func<string[], CancellationToken, Task<(string? Output, string? Error)>> run, CancellationToken token)
    {
        var response = await run(["list-jobs", "--no-legend", "--plain"], token);
        return response.Error is { } error ? new([], error) : ParseJobs(response.Output ?? "");
    }

    internal static LinuxServiceJobsResult ParseJobs(string output)
    {
        var jobs = new List<LinuxServiceJob>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 4 || !uint.TryParse(fields[0], out var id))
                return new(jobs, "Unexpected systemctl job output");
            if (jobs.Count >= 4096) return new(jobs, "Too many queued jobs");
            jobs.Add(new(id, fields[1], fields[2], fields[3]));
        }
        return new(jobs, null);
    }

    public static Task<string?> QueueActionAsync(bool user, LinuxServiceAction action, string unit,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists(Executable))
            return Task.FromResult<string?>("systemctl is unavailable");
        var executable = Executable;
        return QueueActionAsync(action, unit, (args, token) => RunAsync(executable, user, args, token), cancellationToken);
    }

    internal static async Task<string?> QueueActionAsync(LinuxServiceAction action, string unit,
        Func<string[], CancellationToken, Task<(string? Output, string? Error)>> run, CancellationToken token)
    {
        if (!IsControllableUnit(unit)) return "Select an exact, instantiated service unit.";
        var command = action switch
        {
            LinuxServiceAction.Start => "start",
            LinuxServiceAction.Stop => "stop",
            LinuxServiceAction.Restart => "restart",
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        var response = await run([command, "--no-block", "--", unit], token);
        return response.Error;
    }

    public static bool IsControllableUnit(string unit) =>
        unit.Length is > 8 and <= 255 && unit.EndsWith(".service", StringComparison.Ordinal) &&
        !unit.EndsWith("@.service", StringComparison.Ordinal) &&
        unit.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '@' or '\\');

    internal static async Task<(string? Output, string? Error)> RunAsync(string executable, bool user,
        string[] arguments, CancellationToken cancellationToken, TimeSpan? commandTimeout = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(commandTimeout ?? TimeSpan.FromSeconds(5));
        using var process = new Process { StartInfo = CreateStartInfo(executable, user, arguments) };
        var started = false;
        try
        {
            process.Start();
            started = true;
            return await ReadCommandResultAsync(process, timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, "systemctl timed out");
        }
        catch (Exception ex) when (IsCommandError(ex))
        {
            return (null, $"systemctl unavailable: {ex.Message}");
        }
        finally
        {
            if (started) StopRunningCommand(process);
        }
    }

    private static ProcessStartInfo CreateStartInfo(string executable, bool user, string[] arguments)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            ArgumentList = { user ? "--user" : "--system", "--no-pager", "--no-ask-password" }
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["LC_ALL"] = "C";
        return start;
    }

    private static async Task<(string? Output, string? Error)> ReadCommandResultAsync(Process process, CancellationToken token)
    {
        var output = process.StandardOutput.ReadToEndAsync(token);
        var error = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        var json = await output;
        var stderr = await error;
        if (process.ExitCode != 0) return (null, string.IsNullOrWhiteSpace(stderr) ? "systemctl failed" : stderr.Trim());
        if (json.Length > 2_000_000) return (null, "systemctl output exceeds scan limit");
        return (json, null);
    }

    private static bool IsCommandError(Exception error) =>
        error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException;

    private static void StopRunningCommand(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    internal static LinuxServiceInventoryResult Merge(LinuxServiceInventoryResult live, string? filesJson,
        string? filesError = null)
    {
        var installed = ParseUnitFiles(filesJson, filesError);
        var filesAvailable = installed.Error is null;
        if (!filesAvailable && live.Error is not null) return new([], $"{live.Error}; {installed.Error}");
        var merged = live.Services.ToDictionary(service => service.Unit, StringComparer.Ordinal);
        foreach (var (unit, state) in installed.Units)
        {
            if (!unit.EndsWith(".service", StringComparison.Ordinal)) continue;
            if (merged.TryGetValue(unit, out var service)) merged[unit] = service with { Enablement = state };
            else merged[unit] = new LinuxService(unit, "—", live.Error is null ? "not loaded" : "unknown", "—", "", state);
        }
        var warning = installed.Error ?? live.Error;
        return new(merged.Values.OrderByDescending(service => service.Active == "failed")
            .ThenByDescending(service => service.Active == "active")
            .ThenBy(service => service.Unit, StringComparer.OrdinalIgnoreCase).ToArray(), null, warning);
    }

    internal static LinuxStartupUnitsResult ParseUnitFiles(string? json, string? error = null)
    {
        if (json is null) return new([], error ?? "Installed unit files unavailable");
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return new([], "Invalid systemctl unit-file response");
            var units = new Dictionary<string, LinuxStartupUnit>(StringComparer.Ordinal);
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var unit = Get(item, "unit_file");
                var state = Get(item, "state");
                if (unit.Length == 0 || state.Length == 0) continue;
                units.TryAdd(unit, new LinuxStartupUnit(unit, state));
                if (units.Count > 4096) return new([], "Too many installed unit files");
            }
            return new(units.Values.OrderBy(unit => unit.Unit, StringComparer.OrdinalIgnoreCase).ToArray(), null);
        }
        catch (JsonException) { return new([], "Invalid systemctl unit-file response"); }
    }

    internal static LinuxServiceInventoryResult Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array) return new([], "Invalid systemctl response");
            var services = new List<LinuxService>();
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var unit = Get(item, "unit");
                if (!unit.EndsWith(".service", StringComparison.Ordinal)) continue;
                services.Add(new LinuxService(unit, Get(item, "load"), Get(item, "active"), Get(item, "sub"), Get(item, "description")));
                if (services.Count > 4096) return new([], "Too many service units");
            }
            return new(services.OrderByDescending(service => service.Active == "failed")
                .ThenByDescending(service => service.Active == "active")
                .ThenBy(service => service.Unit, StringComparer.OrdinalIgnoreCase).ToArray(), null);
        }
        catch (JsonException) { return new([], "Invalid systemctl response"); }
    }

    private static string Get(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";
}
