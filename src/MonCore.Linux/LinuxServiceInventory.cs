using System.Diagnostics;
using System.Text.Json;

namespace MonCore.Linux;

public sealed record LinuxService(string Unit, string Load, string Active, string Sub, string Description);

public sealed record LinuxServiceInventoryResult(IReadOnlyList<LinuxService> Services, string? Error)
{
    public bool Available => Error is null;
}

/// <summary>Read-only snapshot of service units currently known to the systemd system manager.</summary>
public static class LinuxServiceInventory
{
    public static async Task<LinuxServiceInventoryResult> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsLinux()) return new([], "systemd service inventory requires Linux");
        var executable = File.Exists("/usr/bin/systemctl") ? "/usr/bin/systemctl" : "/bin/systemctl";
        if (!File.Exists(executable)) return new([], "systemctl is unavailable");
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
                ArgumentList = { "list-units", "--type=service", "--all", "--output=json", "--no-pager" }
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
            if (process.ExitCode != 0) return new([], string.IsNullOrWhiteSpace(stderr) ? "systemctl failed" : stderr.Trim());
            if (json.Length > 2_000_000) return new([], "systemctl output exceeds scan limit");
            return Parse(json);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new([], "systemctl timed out");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new([], $"systemctl unavailable: {ex.Message}");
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
                string Get(string key) => item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? "" : "";
                var unit = Get("unit");
                if (!unit.EndsWith(".service", StringComparison.Ordinal)) continue;
                services.Add(new LinuxService(unit, Get("load"), Get("active"), Get("sub"), Get("description")));
                if (services.Count > 4096) return new([], "Too many service units");
            }
            return new(services.OrderByDescending(service => service.Active == "failed")
                .ThenByDescending(service => service.Active == "active")
                .ThenBy(service => service.Unit, StringComparer.OrdinalIgnoreCase).ToArray(), null);
        }
        catch (JsonException) { return new([], "Invalid systemctl response"); }
    }
}
