using Avalonia.Threading;
using MonCore.Linux;

namespace LnxMon;

public partial class PreferencesWindow
{
    private LinuxBackgroundService.Status? _backgroundState;
    private bool _backgroundBusy;
    private bool _backgroundRefreshing;
    private string? _backgroundOperation;

    internal event Action? BackgroundHistoryCleared;

    private static bool HasBackgroundHistory => File.Exists(LinuxBackgroundCollection.TrendPath) ||
        LinuxRecentBackgroundHistory.Exists;

    private void InitializeBackgroundPreferences()
    {
        var refresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        refresh.Tick += async (_, _) => await RefreshBackgroundStatusAsync();
        Opened += async (_, _) =>
        {
            refresh.Start();
            await RefreshBackgroundStatusAsync();
        };
        Closing += (_, args) => args.Cancel = _backgroundBusy;
        Closed += (_, _) => refresh.Stop();
        OpenBackgroundTrends.Click += (_, _) => Close(new PreferenceSelection(
            SelectedAppearance(), [], SelectedDesktop(), OpenBackground: true));
        ClearBackgroundHistory.Click += async (_, _) => await ClearBackgroundAsync();
    }

    private async Task RefreshBackgroundStatusAsync(bool resetSelection = false)
    {
        if (_backgroundRefreshing) return;
        _backgroundRefreshing = true;
        try
        {
            var state = await LinuxBackgroundService.ReadAsync();
            var health = await Task.Run(LinuxBackgroundCollection.ReadHealth);
            if (!IsVisible) return;
            if (resetSelection || _backgroundState is null ||
                CollectInBackground.IsChecked == _backgroundState.Enabled)
                CollectInBackground.IsChecked = state.Enabled;
            _backgroundState = state;
            CollectInBackground.IsEnabled = state.Available && !_backgroundBusy;
            ClearBackgroundHistory.IsEnabled = HasBackgroundHistory && !_backgroundBusy;

            var fresh = health?.LastSample is { } reading &&
                DateTimeOffset.UtcNow - reading is { TotalSeconds: >= 0 and <= 20 };
            var active = state.Activity is "active" or "activating";
            BackgroundNavigationStatus.Text = state.Available && (state.Enabled || active)
                ? active && (fresh || health?.LastSample is null) ? "On" : "Unavailable"
                : state.Available ? "Off" : "Unavailable";
            var status = state.Error ?? state.Activity switch
            {
                "active" or "activating" when fresh => "Collecting",
                "active" or "activating" when health?.LastSample is null => "Waiting for resource readings",
                "active" or "activating" => "Resource readings are stale.",
                "failed" => "Collector failed.",
                _ => "Stopped"
            };
            BackgroundStatus.Text = string.Join('\n', new[]
            {
                status,
                health?.LastSample is { } sample ? $"Last reading {sample.ToLocalTime():g}" : null,
                health?.LastCheckpoint is { } checkpoint ? $"Last checkpoint {checkpoint.ToLocalTime():g}" : null,
                health?.Error is { } error ? $"Save failed. {error}" : null,
                _backgroundOperation
            }.OfType<string>());
        }
        finally { _backgroundRefreshing = false; }
    }

    private async Task<bool> ApplyBackgroundPreferenceAsync()
    {
        if (_backgroundBusy) return false;
        var enabled = CollectInBackground.IsChecked == true;
        if (_backgroundState is not { Available: true } state || enabled == state.Enabled) return true;

        SetBackgroundBusy(true);
        string? error;
        try { error = await LinuxBackgroundService.SetEnabledAsync(enabled); }
        finally { SetBackgroundBusy(false); }
        if (error is null) return true;
        _backgroundOperation = error;
        SaveStatus.Text = "Background collection could not be updated.";
        ShowSection(PreferenceSection.BackgroundCollection);
        await RefreshBackgroundStatusAsync(resetSelection: true);
        return false;
    }

    private async Task ClearBackgroundAsync()
    {
        if (_backgroundBusy || !await MainWindow.ConfirmHistoryClearAsync(this,
                "Clear background history", "Clear history",
                "Delete all saved background history? If the collector is running, it will start a fresh archive.")) return;
        SetBackgroundBusy(true);
        try
        {
            var error = await LinuxBackgroundService.ClearAsync();
            _backgroundOperation = error ?? "Background history cleared.";
            if (!LinuxRecentBackgroundHistory.Exists) BackgroundHistoryCleared?.Invoke();
        }
        finally { SetBackgroundBusy(false); }
        await RefreshBackgroundStatusAsync();
    }

    private void SetBackgroundBusy(bool busy)
    {
        _backgroundBusy = busy;
        SaveButton.IsEnabled = CancelButton.IsEnabled = OpenBackgroundTrends.IsEnabled = !busy;
        CollectInBackground.IsEnabled = !busy && _backgroundState?.Available == true;
        ClearBackgroundHistory.IsEnabled = !busy && HasBackgroundHistory;
    }
}
