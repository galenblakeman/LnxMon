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
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
                desktop.Windows.LastOrDefault(window => window.IsVisible && window != this && window != _historyWindow) is { } dialog)
            {
                dialog.Activate();
                return;
            }
            if (!IsActive && _historyWindow?.IsActive != true)
            {
                Activate();
                return;
            }
            _restoreHistory = _historyWindow?.IsVisible == true;
            if (_restoreHistory) _historyWindow?.Hide();
            Hide();
            return;
        }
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
        if (args.Key == Key.M && args.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Alt))
            CompactMenu.IsChecked = !CompactMenu.IsChecked;
        else if (args.Key == Key.Escape && CompactMenu.IsChecked)
            CompactMenu.IsChecked = false;
        else if (args.Key == Key.F && args.KeyModifiers == KeyModifiers.Control)
        {
            RevealActivityForShortcut();
            ActivitySearchBox.Focus();
            ActivitySearchBox.SelectAll();
        }
        else if (TryGetTabCycle(args, out var step))
        {
            var keepSearchFocus = ActivitySearchBox.IsKeyboardFocusWithin;
            RevealActivityForShortcut();
            MainTabs.SelectedIndex = (MainTabs.SelectedIndex + MainTabs.ItemCount + step) % MainTabs.ItemCount;
            if (!keepSearchFocus && MainTabs.SelectedItem is TabItem tab) tab.Focus();
        }
        else if (args.Key == Key.Escape && args.KeyModifiers == KeyModifiers.None)
        {
            if (FocusManager?.GetFocusedElement() is ComboBox { IsDropDownOpen: true }) return;
            if (ActivitySearchBox.IsKeyboardFocusWithin && !string.IsNullOrEmpty(ActivitySearchBox.Text))
                ActivitySearchBox.Clear();
            else if (_selectedMoment is not null || LiveChart.Selected is not null)
                ResumeLiveChart();
            else return;
        }
        else return;
        args.Handled = true;
    }

    private void RevealActivityForShortcut()
    {
        if (CompactMenu.IsChecked) CompactMenu.IsChecked = false;
        if (_activityCollapsed) SetPanelCollapsed(chart: false, false);
    }

    private void SelectLiveChartSample(MonitorSample sample)
    {
        var retained = _session?.History.Samples.LastOrDefault(item => SampleKey.Of(item) == SampleKey.Of(sample));
        if (!TrendsVisible && _historyWindow is not null && _openedIncident is null && retained is not null)
        {
            if (TrySelectHistoryChartSample(retained)) return;
        }
        if (_openedIncident is null)
            InspectSample(retained ?? sample);
        else
            LiveChart.Selected = sample;
    }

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
        var cursor = chart.Selected?.Timestamp ?? DateTimeOffset.MaxValue;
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
