using MonCore.Linux;
using MonCore.Monitoring;

namespace LnxMon;

public partial class MainWindow
{
    private IncidentActivity _openedActivity = IncidentActivity.Empty;
    private ConnectionCapture[] _openedConnections = [];
    private Dictionary<SampleKey, TcpTrafficSnapshot> _openedTraffic = new();

    private int SelectedHistoryIndex => HistoryList.ItemCount - 1 - HistoryList.SelectedIndex;

    private IncidentActivity CaptureActivity(MonitorSession session, IncidentRecording recording)
    {
        var connections = session.Connections.Captures.ToDictionary(frame => SampleKey.Of(frame.Sample));
        var frames = new List<IncidentConnectionFrame>();
        var services = new List<IncidentServiceChange>();
        var previous = new IncidentServiceSnapshot?[2];
        for (var index = 0; index < recording.Observations.Length; index++)
        {
            var observation = recording.Observations[index];
            var key = SampleKey.Of(observation.Sample);
            if (connections.GetValueOrDefault(key) is { Connections: { } frame } capture)
                frames.Add(new(index, frame, IncidentTraffic.Capture(frame, capture.Owners)));
            AddIncidentServiceChanges(index, _serviceActivity.GetValueOrDefault(key), previous, services);
        }
        return new(frames.ToArray(), services.ToArray());
    }

    private static void AddIncidentServiceChanges(int index, IncidentServiceSnapshot?[]? snapshots,
        IncidentServiceSnapshot?[] previous, List<IncidentServiceChange> services)
    {
        for (var manager = 0; manager < previous.Length; manager++)
        {
            var current = snapshots?[manager];
            if (ReferenceEquals(previous[manager], current)) continue;
            services.Add(new(index, manager, current));
            previous[manager] = current;
        }
    }

    private void LoadIncidentActivity(IncidentRecording recording, IncidentActivity activity)
    {
        _openedActivity = activity;
        _openedConnections = activity.RestoreConnections(recording);
        _openedTraffic = activity.Connections.Where(point => point.Traffic is not null)
            .ToDictionary(point => SampleKey.Of(recording.Observations[point.Index].Sample), point => point.Traffic!.Restore());
    }

    private void ShowMomentActivity(ActivityTab tab)
    {
        if (_selectedMoment is null) return;
        CompactMenu.IsChecked = false;
        if (_activityCollapsed) SetPanelCollapsed(chart: false, false);
        MainTabs.SelectedIndex = (int)tab;
        RefreshActivityRows(tab);
        _historyWindow?.Hide();
        Activate();
    }
}
