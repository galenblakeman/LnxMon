using System.Diagnostics;
using System.Text.Json;

namespace MonCore.Linux;

public sealed record LinuxService(string Unit, string Load, string Active, string Sub, string Description,
    string? Enablement = null);

public sealed record LinuxServiceInventoryResult(IReadOnlyList<LinuxService> Services, string? Error,
    string? Warning = null)
{
    public bool Available => Error is null;
}

/// <summary>Read-only snapshot of loaded and installed systemd service units.</summary>
public static class LinuxServiceInventory
{
    public static async Task<LinuxServiceInventoryResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsLinux()) return new([], "systemd service inventory requires Linux");
        var executable = File.Exists("/usr/bin/systemctl") ? "/usr/bin/systemctl" : "/bin/systemctl";
        if (!File.Exists(executable)) return new([], "systemctl is unavailable");
        var liveResponse = await RunAsync(executable, "list-units", cancellationToken);
        var live = liveResponse.Json is null ? new LinuxServiceInventoryResult([], liveResponse.Error) : Parse(liveResponse.Json);
        var filesResponse = await RunAsync(executable, "list-unit-files", cancellationToken);
        return Merge(live, filesResponse.Json, filesResponse.Error);
    }

    private static async Task<(string? Json, string? Error)> RunAsync(string executable, string command,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                ArgumentList = { command, "--type=service", "--all", "--output=json", "--no-pager" }
            }
        };
        var started = false;
        try
        {
            process.Start();
            started = true;
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var json = await output;
            var stderr = await error;
            if (process.ExitCode != 0) return (null, string.IsNullOrWhiteSpace(stderr) ? "systemctl failed" : stderr.Trim());
            if (json.Length > 2_000_000) return (null, "systemctl output exceeds scan limit");
            return (json, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, "systemctl timed out");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return (null, $"systemctl unavailable: {ex.Message}");
        }
        finally
        {
            if (started)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
    }

    internal static LinuxServiceInventoryResult Merge(LinuxServiceInventoryResult live, string? filesJson,
        string? filesError = null)
    {
        Dictionary<string, string>? files = null;
        if (filesJson is not null)
        {
            try
            {
                using var document = JsonDocument.Parse(filesJson);
                if (document.RootElement.ValueKind == JsonValueKind.Array)
                {
                    files = new Dictionary<string, string>(StringComparer.Ordinal);
                    foreach (var item in document.RootElement.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object) continue;
                        var unit = Get(item, "unit_file");
                        if (unit.EndsWith(".service", StringComparison.Ordinal)) files.TryAdd(unit, Get(item, "state"));
                        if (files.Count > 4096) { files = null; filesError = "Too many installed service units"; break; }
                    }
                }
                else filesError = "Invalid systemctl unit-file response";
            }
            catch (JsonException) { filesError = "Invalid systemctl unit-file response"; }
        }
        if (files is null && live.Error is not null) return new([], $"{live.Error}; {filesError ?? "unit files unavailable"}");
        var merged = live.Services.ToDictionary(service => service.Unit, StringComparer.Ordinal);
        if (files is not null)
        {
            foreach (var (unit, state) in files)
            {
                if (merged.TryGetValue(unit, out var service)) merged[unit] = service with { Enablement = state };
                else merged[unit] = new LinuxService(unit, "—", live.Error is null ? "not loaded" : "unknown", "—", "", state);
            }
        }
        var warning = files is null ? filesError ?? "Installed unit files unavailable" : live.Error;
        return new(merged.Values.OrderByDescending(service => service.Active == "failed")
            .ThenByDescending(service => service.Active == "active")
            .ThenBy(service => service.Unit, StringComparer.OrdinalIgnoreCase).ToArray(), null, warning);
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
