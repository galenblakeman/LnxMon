namespace LnxMon;

public partial class PreferencesWindow
{
    internal bool AutomaticUpdatesEnabled => AutomaticUpdates.IsChecked == true;

    internal void ConfigureUpdates(string version, string? packageManager, bool hasFeed, bool automatic,
        Func<Task> check, Func<Uri?> release)
    {
        InstalledVersion.Text = version;
        ApplyUpdateSource(packageManager, hasFeed, automatic);
        CheckUpdates.Click += async (_, _) => await check();
        ViewRelease.Click += async (_, _) =>
        {
            if (release() is { } uri && !await Launcher.LaunchUriAsync(uri))
                UpdateStatus.Text = "Could not open the release page in your browser.";
        };
    }

    private void ApplyUpdateSource(string? packageManager, bool hasFeed, bool automatic)
    {
        UpdateSource.Text = packageManager ?? (hasFeed ? "GitHub stable releases" : "Source build");
        GitHubUpdateControls.IsVisible = packageManager is null && hasFeed;
        ManagedUpdateStatus.IsVisible = !GitHubUpdateControls.IsVisible;
        ManagedUpdateStatus.Text = ManagedUpdateMessage(packageManager);
        AutomaticUpdates.IsChecked = GitHubUpdateControls.IsVisible && automatic;
    }

    private static string ManagedUpdateMessage(string? packageManager) => packageManager is null
        ? "This build has no public release feed. Rebuild from the latest source to update."
        : $"Use {packageManager} to check for and install LnxMon updates.";

    internal void SetUpdateStatus(string status, bool checking, bool releaseAvailable)
    {
        UpdateStatus.Text = status;
        CheckUpdates.IsEnabled = !checking;
        ViewRelease.IsVisible = releaseAvailable;
    }
}
