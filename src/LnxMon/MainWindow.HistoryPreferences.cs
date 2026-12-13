using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MonCore.Monitoring;

namespace LnxMon;

internal sealed record HistoryPreferences(int RetentionMinutes = 30, bool KeepAcrossRestarts = true, bool KeepTrends = true)
{
    internal HistoryPreferences Normalize() => MainWindow.ChartRangeMinutes.Contains(RetentionMinutes)
        ? this : this with { RetentionMinutes = 30 };
}

public partial class MainWindow
{
    private HistoryPreferences _historyPreferences = new();
    private int _trendArchiveGeneration;

    private void ApplyHistoryRetention()
    {
        if (_session is not { } session) return;
        var capacity = _historyPreferences.RetentionMinutes * 60;
        session.History.Resize(capacity);
        session.UsageHistory.Resize(capacity);
        if (_openedIncident is null && _selectedMoment is { } selected &&
            !session.History.Samples.Any(sample => sample.MonotonicTimestamp == selected))
            ReturnToLive();
        else
            ShowHistory();
    }

    private async Task ApplyHistoryStorageChangesAsync(HistoryPreferences previous)
    {
        if (!OperatingSystem.IsLinux()) return;
        await Task.WhenAll(ApplyLiveHistoryStorageChanges(previous), ApplyTrendStorageChanges(previous));
    }

    private Task ApplyLiveHistoryStorageChanges(HistoryPreferences previous)
    {
        if (!_historyPreferences.KeepAcrossRestarts)
            return previous.KeepAcrossRestarts ? QueueLiveHistoryDeleteAsync() : Task.CompletedTask;
        if (!previous.KeepAcrossRestarts || previous.RetentionMinutes != _historyPreferences.RetentionMinutes)
            return SaveLiveHistoryAsync();
        return Task.CompletedTask;
    }

    private Task ApplyTrendStorageChanges(HistoryPreferences previous)
    {
        if (previous.KeepTrends == _historyPreferences.KeepTrends) return Task.CompletedTask;
        if (!_historyPreferences.KeepTrends) return ClearTrendArchiveAsync();

        _trendArchiveGeneration++;
        _trends = new ResourceTrendArchive();
        _lastTrendSave = Environment.TickCount64;
        RefreshTrendControls();
        return Task.CompletedTask;
    }

    private Task QueueLiveHistoryDeleteAsync()
    {
        if (_liveHistoryStore is not { } store) return Task.CompletedTask;
        return _historySaveTask = DeleteLiveHistoryAsync(_historySaveTask, store.Path);
    }

    private async Task DeleteLiveHistoryAsync(Task previous, string path)
    {
        try
        {
            await previous;
            await Task.Run(() => File.Delete(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowHistoryNotice($"Live history could not be removed: {ex.Message}");
        }
    }

    private async Task<string?> ConfirmClearTrendsAsync(Window owner)
    {
        if (!OperatingSystem.IsLinux()) return "Resource Trends are available on Linux.";
        if (!await ConfirmHistoryClearAsync(owner, "Clear resource trends", "Clear trends",
                "Delete all saved resource trends? If Trends is enabled, new observations will start a fresh archive.")) return null;
        return await ClearTrendArchiveAsync() ? "Resource trends cleared." : _trendError;
    }

    internal static async Task<bool> ConfirmHistoryClearAsync(Window owner, string title, string button, string message)
    {
        var cancel = MonitorButton.Create(MonitorIcon.Close, "Cancel");
        cancel.IsDefault = cancel.IsCancel = true;
        var clear = MonitorButton.Create(MonitorIcon.Delete, button, danger: true);
        var dialog = new Window
        {
            Classes = { "monitorDialog" },
            Title = title,
            Width = 410,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(16), Spacing = 14,
                Children =
                {
                    new TextBlock
                    {
                        Text = message,
                        TextWrapping = TextWrapping.Wrap
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8, Children = { cancel, clear }
                    }
                }
            }
        };
        cancel.Click += (_, _) => dialog.Close(false);
        clear.Click += (_, _) => dialog.Close(true);
        return await dialog.ShowDialog<bool>(owner);
    }

    private Task<bool> ClearTrendArchiveAsync()
    {
        _trendArchiveGeneration++;
        _trends = _historyPreferences.KeepTrends ? new ResourceTrendArchive() : null;
        _pendingProbe = null;
        if (!_historyPreferences.KeepTrends) _probe?.Cancel();
        _lastTrendSave = Environment.TickCount64;
        _trendError = _trendExportResult = null;
        _trendExportResultUntil = 0;
        RefreshTrendControls();
        var deletion = DeleteTrendArchiveAsync(_trendSaveTask);
        _trendSaveTask = deletion;
        return deletion;
    }

    private async Task<bool> DeleteTrendArchiveAsync(Task previous)
    {
        try
        {
            await previous;
            await Task.Run(() => File.Delete(_trendPath));
            _trendError = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _trendError = $"Resource trends could not be removed: {ex.Message}";
            if (TrendsVisible) ShowTrends();
            return false;
        }
    }

    private void RefreshTrendControls()
    {
        ProbeButton.IsEnabled = !BackgroundTrendsSelected && _historyPreferences.KeepTrends;
        ExportTrendButton.IsEnabled = BackgroundTrendsSelected || _historyPreferences.KeepTrends;
        if (TrendsVisible) ShowTrends();
    }
}
