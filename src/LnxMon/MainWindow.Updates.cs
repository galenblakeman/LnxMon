using System.Net;
using System.Reflection;
using System.Text.Json;

namespace LnxMon;

public partial class MainWindow
{
    private static readonly string? UpdateRepository = BuildMetadata("LnxMon.UpdateRepository");
    private static readonly Version InstalledRelease = typeof(MainWindow).Assembly.GetName().Version!;
    private static readonly string? PackageManager = GetPackageManager();
    private static readonly HttpClient ReleaseClient = new()
    {
        Timeout = TimeSpan.FromSeconds(8),
        MaxResponseContentBufferSize = 512 * 1024,
        DefaultRequestHeaders =
        {
            { "User-Agent", $"LnxMon/{InstalledRelease.ToString(3)}" },
            { "Accept", "application/vnd.github+json" }
        }
    };

    private bool _automaticUpdateChecks;
    private bool _checkingForUpdates;
    private DateTimeOffset? _lastUpdateCheckUtc;
    private string? _updateStatus;
    private Uri? _availableRelease;

    private static string? GetPackageManager()
    {
        var manager = BuildMetadata("LnxMon.PackageManager");
        if (!string.IsNullOrWhiteSpace(manager)) return manager;
        if (File.Exists("/.flatpak-info")) return "Flatpak";
        return string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SNAP")) ? null : "Snap";
    }

    private static string? BuildMetadata(string key) =>
        typeof(MainWindow).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(attribute => attribute.Key == key)?.Value;

    private void InitializeUpdatePreferences(PreferencesWindow window)
    {
        window.ConfigureUpdates(InstalledRelease.ToString(3), PackageManager, UpdateRepository is not null, _automaticUpdateChecks,
            CheckForUpdatesAsync, () => _availableRelease);
        ShowUpdateStatus();
    }

    private void ShowUpdateStatus()
    {
        _preferencesWindow?.SetUpdateStatus(
            _checkingForUpdates ? "Checking for updates…" :
            _updateStatus ?? (_lastUpdateCheckUtc is { } last ? $"Last checked {last.ToLocalTime():g}." : "Ready to check for updates."),
            _checkingForUpdates, _availableRelease is not null);
    }

    private Task CheckUpdatesIfDueAsync()
    {
        var now = DateTimeOffset.UtcNow;
        return _automaticUpdateChecks &&
            (_lastUpdateCheckUtc is not { } last || last > now || now - last >= TimeSpan.FromDays(1))
            ? CheckForUpdatesAsync()
            : Task.CompletedTask;
    }

    private async Task CheckForUpdatesAsync()
    {
        if (PackageManager is not null || UpdateRepository is not { } repository || _checkingForUpdates || _stopping.IsCancellationRequested) return;
        _checkingForUpdates = true;
        _availableRelease = null;
        _lastUpdateCheckUtc = DateTimeOffset.UtcNow;
        SavePreferences();
        ShowUpdateStatus();
        try
        {
            using var response = await ReleaseClient.GetAsync(
                $"https://api.github.com/repos/{repository}/releases/latest", _stopping.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                _updateStatus = "No public stable release is available.";
                return;
            }
            if (response.StatusCode == HttpStatusCode.TooManyRequests ||
                response.StatusCode == HttpStatusCode.Forbidden &&
                response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0"))
            {
                _updateStatus = "GitHub’s update check limit was reached. Try again later.";
                return;
            }

            response.EnsureSuccessStatusCode();
            using var release = JsonDocument.Parse(await response.Content.ReadAsStringAsync(_stopping.Token));
            if (release.RootElement.ValueKind != JsonValueKind.Object ||
                !release.RootElement.TryGetProperty("tag_name", out var tagElement) ||
                tagElement.ValueKind != JsonValueKind.String ||
                tagElement.GetString() is not { } tag ||
                !Version.TryParse(tag.StartsWith('v') || tag.StartsWith('V') ? tag[1..] : tag, out var version) ||
                version.Build < 0)
            {
                _updateStatus = "GitHub returned an unrecognized release version.";
                return;
            }

            var normalized = new Version(version.Major, version.Minor, version.Build, Math.Max(0, version.Revision));
            if (normalized > InstalledRelease)
            {
                _updateStatus = $"LnxMon {version} is available.";
                _availableRelease = new Uri($"https://github.com/{repository}/releases/tag/{Uri.EscapeDataString(tag)}");
            }
            else
            {
                _updateStatus = "LnxMon is up to date.";
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        catch (OperationCanceledException)
        {
            _updateStatus = "The update check timed out. Try again later.";
        }
        catch (HttpRequestException)
        {
            _updateStatus = "Could not reach the update feed. Try again later.";
        }
        catch (JsonException)
        {
            _updateStatus = "GitHub returned an unreadable release response.";
        }
        finally
        {
            _checkingForUpdates = false;
            ShowUpdateStatus();
        }
    }
}
