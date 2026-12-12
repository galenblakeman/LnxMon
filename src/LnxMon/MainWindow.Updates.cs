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
        if (UpdateRepository is not { } repository || !CanCheckForUpdates()) return;
        _checkingForUpdates = true;
        _availableRelease = null;
        _lastUpdateCheckUtc = DateTimeOffset.UtcNow;
        SavePreferences();
        ShowUpdateStatus();
        try
        {
            using var response = await ReleaseClient.GetAsync(
                $"https://api.github.com/repos/{repository}/releases/latest", _stopping.Token);
            await ApplyUpdateResponseAsync(response, repository, _stopping.Token);
        }
        catch (Exception ex) when (IsUpdateCheckError(ex))
        {
            HandleUpdateCheckError(ex);
        }
        finally
        {
            _checkingForUpdates = false;
            ShowUpdateStatus();
        }
    }

    private bool CanCheckForUpdates() =>
        PackageManager is null && !_checkingForUpdates && !_stopping.IsCancellationRequested;

    private async Task ApplyUpdateResponseAsync(HttpResponseMessage response, string repository, CancellationToken token)
    {
        if (UpdateFeedStatus(response) is { } status)
        {
            _updateStatus = status;
            return;
        }

        response.EnsureSuccessStatusCode();
        using var release = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        ApplyRelease(repository, release.RootElement);
    }

    private static string? UpdateFeedStatus(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.NotFound)
            return "No public stable release is available.";
        if (response.StatusCode == HttpStatusCode.TooManyRequests || IsRateLimitedForbidden(response))
            return "GitHub’s update check limit was reached. Try again later.";
        return null;
    }

    private static bool IsRateLimitedForbidden(HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.Forbidden &&
        response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0");

    private void ApplyRelease(string repository, JsonElement release)
    {
        var tag = ReleaseTag(release);
        if (tag is null || !TryReleaseVersion(tag, out var version))
        {
            _updateStatus = "GitHub returned an unrecognized release version.";
            return;
        }

        var normalized = new Version(version.Major, version.Minor, version.Build, Math.Max(0, version.Revision));
        if (normalized <= InstalledRelease)
        {
            _updateStatus = "LnxMon is up to date.";
            return;
        }

        _updateStatus = $"LnxMon {version} is available.";
        _availableRelease = new Uri($"https://github.com/{repository}/releases/tag/{Uri.EscapeDataString(tag)}");
    }

    private static string? ReleaseTag(JsonElement release) =>
        release.ValueKind == JsonValueKind.Object && release.TryGetProperty("tag_name", out var tag) &&
        tag.ValueKind == JsonValueKind.String ? tag.GetString() : null;

    private static bool TryReleaseVersion(string tag, out Version version)
    {
        var value = tag.StartsWith('v') || tag.StartsWith('V') ? tag[1..] : tag;
        if (Version.TryParse(value, out var parsed) && parsed.Build >= 0)
        {
            version = parsed;
            return true;
        }
        version = InstalledRelease;
        return false;
    }

    private static bool IsUpdateCheckError(Exception error) =>
        error is OperationCanceledException or HttpRequestException or JsonException;

    private void HandleUpdateCheckError(Exception error)
    {
        if (error is OperationCanceledException)
        {
            if (!_stopping.IsCancellationRequested) _updateStatus = "The update check timed out. Try again later.";
            return;
        }

        _updateStatus = error is HttpRequestException
            ? "Could not reach the update feed. Try again later."
            : "GitHub returned an unreadable release response.";
    }
}
