using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using MonCore.Monitoring;

namespace LnxMon;

public partial class MainWindow
{
    private readonly Queue<MonitorSample> _captureMarkers = new();

    private bool _restoreHistory;
    internal Func<string> GlobalShortcutStatus { get; set; } = () => "Unavailable";

    internal void ToggleVisibilityFromShortcut()
    {
        if (_stopping.IsCancellationRequested) return;
        if (IsVisible && WindowState != WindowState.Minimized)
            HandleVisibleShortcutWindow();
        else
            RestoreShortcutWindow();
    }

    internal void ActivateFromLaunch()
    {
        if (_stopping.IsCancellationRequested) return;
        if (ShortcutDialog() is { } dialog) dialog.Activate();
        else RestoreShortcutWindow();
    }

    private void HandleVisibleShortcutWindow()
    {
        if (ShortcutDialog() is { } dialog)
        {
            dialog.Activate();
            return;
        }
        if (!IsActive && _historyWindow?.IsActive != true)
        {
            Activate();
            return;
        }

        HideShortcutWindow();
    }

    private void HideShortcutWindow()
    {
        _restoreHistory = _historyWindow?.IsVisible == true;
        if (_restoreHistory) _historyWindow?.Hide();
        Hide();
    }

    private Window? ShortcutDialog() =>
        Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            ? desktop.Windows.LastOrDefault(IsVisibleShortcutDialog) : null;

    private bool IsVisibleShortcutDialog(Window window) =>
        window.IsVisible && window != this && window != _historyWindow;

    private void RestoreShortcutWindow()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (_restoreHistory && _historyWindow is { } history)
        {
            history.Show(this);
            history.Activate();
        }
        _restoreHistory = false;
    }

    internal static bool TryGetTabCycle(KeyEventArgs args, out int step)
    {
        step = args.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift) ? -1 : 1;
        return args.Key == Key.Tab &&
            args.KeyModifiers is KeyModifiers.Control or (KeyModifiers.Control | KeyModifiers.Shift);
    }

    private void OnDashboardKeyDown(object? sender, KeyEventArgs args)
    {
        if (HandleDashboardShortcut(args)) args.Handled = true;
    }

    private bool HandleDashboardShortcut(KeyEventArgs args) => args.Key switch
    {
        Key.M => ToggleCompactShortcut(args.KeyModifiers),
        Key.Escape => CloseDashboardSelection(args.KeyModifiers),
        Key.F => OpenActivitySearch(args.KeyModifiers),
        Key.Tab => CycleActivityTab(args),
        _ => false
    };

    private bool ToggleCompactShortcut(KeyModifiers modifiers)
    {
        if (modifiers != (KeyModifiers.Control | KeyModifiers.Alt)) return false;
        CompactMenu.IsChecked = !CompactMenu.IsChecked;
        return true;
    }

    private bool OpenActivitySearch(KeyModifiers modifiers)
    {
        if (modifiers != KeyModifiers.Control) return false;
        RevealActivityForShortcut();
        ActivitySearchBox.Focus();
        ActivitySearchBox.SelectAll();
        return true;
    }

    private bool CycleActivityTab(KeyEventArgs args)
    {
        if (!TryGetTabCycle(args, out var step)) return false;

        var keepSearchFocus = ActivitySearchBox.IsKeyboardFocusWithin;
        RevealActivityForShortcut();
        MainTabs.SelectedIndex = (MainTabs.SelectedIndex + MainTabs.ItemCount + step) % MainTabs.ItemCount;
        if (!keepSearchFocus && MainTabs.SelectedItem is TabItem tab) tab.Focus();
        return true;
    }

    private bool CloseDashboardSelection(KeyModifiers modifiers)
    {
        if (CompactMenu.IsChecked)
        {
            CompactMenu.IsChecked = false;
            return true;
        }

        return modifiers == KeyModifiers.None && DismissDashboardSelection();
    }

    private bool DismissDashboardSelection()
    {
        if (FocusManager?.GetFocusedElement() is ComboBox { IsDropDownOpen: true }) return false;
        return DismissActivitySearch() || DismissChartInspection();
    }

    private bool DismissActivitySearch()
    {
        if (!ActivitySearchBox.IsKeyboardFocusWithin || string.IsNullOrEmpty(ActivitySearchBox.Text)) return false;
        ActivitySearchBox.Clear();
        return true;
    }

    private bool DismissChartInspection()
    {
        if (_selectedMoment is null && LiveChart.Selected is null) return false;
        ResumeLiveChart();
        return true;
    }

    private void RevealActivityForShortcut()
    {
        if (CompactMenu.IsChecked) CompactMenu.IsChecked = false;
        if (_activityCollapsed) SetPanelCollapsed(chart: false, false);
    }

    private void SelectLiveChartSample(MonitorSample sample)
    {
        if (_openedIncident is not null || IsBackgroundChartSample(sample))
        {
            LiveChart.Selected = sample;
            return;
        }

        var retained = _session?.History.Samples.LastOrDefault(item => SampleKey.Of(item) == SampleKey.Of(sample));
        if (!TryRouteLiveSelectionToHistory(retained)) InspectSample(retained ?? sample);
    }

    private bool TryRouteLiveSelectionToHistory(MonitorSample? retained) =>
        retained is not null && _historyWindow is not null && !TrendsVisible && TrySelectHistoryChartSample(retained);

    private void OpenLiveChartSnapshot(MonitorSample sample)
    {
        SelectLiveChartSample(sample);
        _liveChartSnapshot = true;
        if (_pausedChartSamples is null) SetChartPaused(true);
        ShowDashboardSample(sample);
    }

    private void SelectHistoryChartSample(MonitorSample sample) => TrySelectHistoryChartSample(sample);

    private bool TrySelectHistoryChartSample(MonitorSample sample)
    {
        for (var index = 0; index < HistoryList.ItemCount; index++)
        {
            if (HistoryList.Items[index] is not HistoryRow row || SampleKey.Of(row.Sample) != SampleKey.Of(sample)) continue;
            HistoryList.SelectedIndex = index;
            HistoryList.ScrollIntoView(row);
            return true;
        }
        return false;
    }

    private void ResumeLiveChart()
    {
        _liveChartSnapshot = false;
        if (_pausedChartSamples is not null) SetChartPaused(false);
        if (_selectedMoment is not null) ReturnToLive();
        LiveChart.Selected = null;
    }

    private static void StepChartMarker(ResourceHistoryChart chart, bool previous, Action<MonitorSample> select)
    {
        if (chart.Samples.Count == 0) return;
        var cursor = chart.Selected is { } sample ? sample.Timestamp : DateTimeOffset.MaxValue;
        var visible = chart.Markers.Where(marker =>
            marker.Timestamp >= chart.Samples[0].Timestamp && marker.Timestamp <= chart.Samples[^1].Timestamp);
        var next = previous
            ? visible.Where(marker => marker.Timestamp < cursor).MaxBy(marker => marker.Timestamp)
            : visible.Where(marker => marker.Timestamp > cursor).MinBy(marker => marker.Timestamp);
        if (next is not null) select(next);
    }

    private void RecordCaptureMarker(MonitorSample sample)
    {
        while (_captureMarkers.TryPeek(out var oldest) && oldest.Timestamp < sample.Timestamp.AddHours(-1))
            _captureMarkers.Dequeue();
        if (_captureMarkers.Count >= 3600) _captureMarkers.Dequeue();
        _captureMarkers.Enqueue(sample with { Processes = [] });
        LiveChart.Markers = _captureMarkers.ToArray();
        LiveChart.InvalidateVisual();
    }
}
