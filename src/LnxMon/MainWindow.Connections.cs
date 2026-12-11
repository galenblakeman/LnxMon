using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using MonCore.Monitoring;
using MonCore.Linux;

namespace LnxMon;

public partial class MainWindow
{
    private ConnectionFilter? _connectionDrilldown;
    private readonly ConditionalWeakTable<ConnectionCapture, EndpointCounts> _connectionCounts = new();

    private sealed record EndpointCounts(Dictionary<(string Key, TransportProtocol Protocol), int> ByProcess,
        Dictionary<(string Key, TransportProtocol Protocol), int> ByApp);

    private sealed record ConnectionFilter(string Key, bool Grouped, string Name);

    private sealed record ConnectionRow(ProcessUsage? Owner, ProcessLifetimeIdentity? Lifetime, int Pid,
        string Process, TransportProtocol Protocol, string Local, string Remote, string State, DateTimeOffset ObservedAt)
    {
        public bool Matches(string query) => Process.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            Pid.ToString().Contains(query, StringComparison.Ordinal) ||
            Owner?.ImagePath.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
            Protocol.ToString().Contains(query, StringComparison.OrdinalIgnoreCase) ||
            Local.Contains(query, StringComparison.OrdinalIgnoreCase) || Remote.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            State.Contains(query, StringComparison.OrdinalIgnoreCase);

        internal string Key(bool grouped) => grouped && Owner is { ImagePath.Length: > 0 } owner
            ? $"app:{ProcessRanking.GroupKey(owner, ProcessIdentityPolicy.ExactPaths)}"
            : $"pid:{Pid}:{Lifetime?.StartToken}";
    }

    private sealed record ConnectionSummary(ConnectionFilter Filter, ProcessUsage? Owner, string Subtitle,
        int Tcp, int Udp, bool Pinned, DateTimeOffset ObservedAt, IReadOnlyList<double?>? Trail = null, TcpTrafficReading? Traffic = null)
    {
        public string Name => Filter.Name;
        public int Total => Tcp + Udp;
        public string LastSeen => ObservedAt.ToLocalTime().ToString("T");
        public bool CanPin => Owner is not null;
        public string PinAction => Pinned ? $"Unpin {Name}" : $"Pin {Name}";
        public string SentRate => Rate(Traffic?.SentRate);
        public string ReceivedRate => Rate(Traffic?.ReceivedRate);
        public string SentTotal => Size(Traffic?.SentBytes);
        public string ReceivedTotal => Size(Traffic?.ReceivedBytes);
        public string SentTip => $"TCP sent: {SentRate} · {SentTotal} observed at this sample";
        public string ReceivedTip => $"TCP received: {ReceivedRate} · {ReceivedTotal} observed at this sample";
    }

    private TcpTrafficSnapshot? CurrentTraffic(NetworkConnectionsFrame? frame)
    {
        var traffic = _monitoring.ProcessTraffic ? TcpTrafficSnapshot.For(frame) : null;
        return traffic?.Epoch == _monitoring.TrafficEpoch ? traffic : null;
    }

    private void ShowConnections()
    {
        if (_session is null || CurrentActivity != ActivityTab.Connections) return;
        var endpoints = _connectionView == 2;
        ConnectionSummaryTable.IsVisible = ConnectionSortBox.IsVisible = !endpoints;
        ConnectionEndpointTable.IsVisible = EndpointSortBox.IsVisible = endpoints;
        ClearConnectionDrilldown.IsVisible = endpoints && _connectionDrilldown is not null;
        IReadOnlyList<ConnectionCapture> history = _openedIncident is null
            ? _session.Connections.Captures : _openedConnections;
        var historical = _selectedMoment is not null;
        var capture = !historical ? _session.Connections.Latest : _current is { } moment
            ? history.LastOrDefault(item => SampleKey.Of(item.Sample).Matches(moment)) : null;
        TcpTrafficSnapshot? TrafficAt(ConnectionCapture item) => _openedIncident is not null
            ? _openedTraffic.GetValueOrDefault(SampleKey.Of(item.Sample))
            : historical ? TcpTrafficSnapshot.For(item.Connections) : CurrentTraffic(item.Connections);
        if (capture?.Connections is not { Available: true } frame)
        {
            ClearConnectionRows(capture is null ? "No endpoint observation for this moment" : "Connection tables unavailable");
            return;
        }

        var query = ActivityQuery;
        var protocol = ConnectionProtocolBox.SelectedIndex switch
        {
            1 => TransportProtocol.Tcp,
            2 => TransportProtocol.Udp,
            _ => (TransportProtocol?)null
        };
        IEnumerable<ConnectionCapture> captures = [capture];
        if (ConnectionPeriodBox.SelectedIndex is 1 or 2)
        {
            var cutoff = capture.Sample.Timestamp.AddMinutes(ConnectionPeriodBox.SelectedIndex == 1 ? -1 : -5);
            captures = history.TakeWhile(item => !ReferenceEquals(item, capture))
                .Where(item => item.Sample.Timestamp >= cutoff && item.Sample.Timestamp <= capture.Sample.Timestamp && item.Available)
                .Reverse().Prepend(capture);
        }
        IEnumerable<ConnectionRow> ReadRows(TransportProtocol? protocolFilter)
        {
            var observations = captures.SelectMany(item => ConnectionRows(item, protocolFilter));
            return ConnectionPeriodBox.SelectedIndex > 0 ? observations.DistinctBy(EndpointIdentity) : observations;
        }

        var rows = ReadRows(protocol);
        if (ConnectionAppsOnlyBox.IsChecked == true)
            rows = rows.Where(row => row.Owner is { } owner && IsDesktopApplication(owner.ImagePath));
        if (ConnectionPinsOnlyBox.IsChecked == true)
        {
            var grouped = _connectionView == 1 || _connectionDrilldown?.Grouped == true;
            rows = rows.Where(row => row.Owner is { } owner &&
                (_pins.Contains(owner, grouped) || (endpoints && _connectionDrilldown is null && _pins.Contains(owner, true))));
        }

        var traffic = TrafficAt(capture);
        Dictionary<DateTimeOffset, ConnectionCapture>? trafficHistory = null;
        TcpTrafficReading? RowTraffic(ConnectionRow row, bool grouped)
        {
            if (protocol == TransportProtocol.Udp || row.Lifetime is not { } identity) return null;
            TcpTrafficReading? Find(TcpTrafficSnapshot? snapshot) => grouped && row.Owner is { ImagePath.Length: > 0 } owner
                ? snapshot?.ByApp.GetValueOrDefault(owner.ImagePath) : snapshot?.ByProcess.GetValueOrDefault(identity);
            if (Find(traffic) is { } currentTraffic) return currentTraffic;
            // Rows retained by the period selector can outlive their live sockets.
            if (row.ObservedAt >= capture.Sample.Timestamp) return null;
            trafficHistory ??= captures.DistinctBy(item => item.Sample.Timestamp).ToDictionary(item => item.Sample.Timestamp);
            var earlier = trafficHistory.GetValueOrDefault(row.ObservedAt);
            return earlier is not null && Find(TrafficAt(earlier)) is { } old
                ? old with { SentRate = null, ReceivedRate = null } : null;
        }

        string visibleCount;
        if (endpoints)
        {
            if (_connectionDrilldown is { } filter)
                rows = rows.Where(row => row.Key(filter.Grouped) == filter.Key);
            var matching = rows.Where(row => row.Matches(query)).ToArray();
            Func<ConnectionRow, string> key = EndpointSortBox.SelectedIndex switch
            {
                1 => row => row.Protocol.ToString(),
                2 => row => row.Local,
                3 => row => row.Remote,
                4 => row => row.State,
                _ => row => row.Process
            };
            var sorted = SortAscending(EndpointSortBox) ? matching.OrderBy(key, StringComparer.OrdinalIgnoreCase)
                : matching.OrderByDescending(key, StringComparer.OrdinalIgnoreCase);
            var visible = sorted.Take(ActivityLimit).ToArray();
            visibleCount = visible.Length < matching.Length
                ? $"{visible.Length} of {matching.Length} endpoints" : $"{visible.Length} observed endpoints";
            ReplaceActivityRows(ConnectionsList, visible, EndpointIdentity, ReadRows(null));
        }
        else
        {
            var grouped = _connectionView == 1;
            ConnectionSummary BuildSummary(IGrouping<string, ConnectionRow> group)
            {
                var first = group.First();
                var owner = first.Owner;
                var canGroup = grouped && owner is { ImagePath.Length: > 0 };
                var name = canGroup ? System.IO.Path.GetFileName(owner!.ImagePath) : first.Process;
                var subtitle = canGroup ? owner!.ImagePath : $"PID {first.Pid}";
                return new ConnectionSummary(new ConnectionFilter(group.Key, canGroup, name), owner, subtitle,
                    group.Count(row => row.Protocol == TransportProtocol.Tcp),
                    group.Count(row => row.Protocol == TransportProtocol.Udp),
                    owner is not null && _pins.Contains(owner, canGroup), group.Max(row => row.ObservedAt),
                    Traffic: RowTraffic(first, canGroup));
            }

            var summaries = rows.GroupBy(row => row.Key(grouped), StringComparer.Ordinal)
                .Where(group => group.Any(row => row.Matches(query)))
                .Select(BuildSummary).OrderByDescending(row => row.Pinned);
            IEnumerable<ConnectionSummary> HiddenSummary()
            {
                if (_activitySelections.GetValueOrDefault(ConnectionSummaryList) is not ConnectionSummary selected)
                    yield break;
                var matches = ReadRows(null).Where(row => row.Key(grouped) == selected.Filter.Key)
                    .GroupBy(row => row.Key(grouped), StringComparer.Ordinal);
                foreach (var group in matches) yield return BuildSummary(group);
            }
            var sorted = ConnectionSortBox.SelectedIndex switch
            {
                1 => summaries.ThenByDescending(row => row.Tcp),
                2 => summaries.ThenByDescending(row => row.Udp),
                3 => SortAscending(ConnectionSortBox) ? summaries.ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
                    : summaries.ThenByDescending(row => row.Name, StringComparer.OrdinalIgnoreCase),
                4 => summaries.ThenByDescending(row => row.ObservedAt),
                5 => summaries.ThenByDescending(row => row.Traffic?.SentRate),
                6 => summaries.ThenByDescending(row => row.Traffic?.ReceivedRate),
                7 => summaries.ThenByDescending(row => row.Traffic?.SentBytes),
                8 => summaries.ThenByDescending(row => row.Traffic?.ReceivedBytes),
                _ => summaries.ThenByDescending(row => row.Total)
            };
            var visible = sorted.ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase).Take(ActivityLimit).ToArray();
            var recent = history.TakeWhile(item => !ReferenceEquals(item, capture))
                .TakeLast(19).Append(capture).Select(item =>
                    item.Connections?.Available == true ? _connectionCounts.GetValue(item, BuildEndpointCounts) : null).ToArray();
            for (var index = 0; index < visible.Length; index++)
            {
                var key = visible[index].Filter.Key;
                var counts = recent.Select(item =>
                {
                    if (item is null) return (double?)null;
                    var values = grouped ? item.ByApp : item.ByProcess;
                    return (protocol != TransportProtocol.Udp ? values.GetValueOrDefault((key, TransportProtocol.Tcp)) : 0) +
                           (protocol != TransportProtocol.Tcp ? values.GetValueOrDefault((key, TransportProtocol.Udp)) : 0);
                }).ToArray();
                var maximum = Math.Max(1, counts.Max() ?? 0);
                visible[index] = visible[index] with { Trail = counts.Select(count => count * 100 / maximum).ToArray() };
            }
            ReplaceActivityRows(ConnectionSummaryList, visible, row => row.Filter.Key, HiddenSummary());
            visibleCount = ConnectionPeriodBox.SelectedIndex > 0
                ? $"{visible.Length} shown · retained endpoint observations"
                : $"{visible.Length} shown · {frame.Connections.Count} observed endpoints";
        }

        var scope = endpoints && _connectionDrilldown is { } selected ? $"{selected.Name} · " : "";
        var coverage = endpoints ? "" : !historical && !_monitoring.ProcessTraffic ? "TCP traffic off · " : traffic is { Available: true }
            ? $"TCP partial · {traffic.ObservedSockets} counted · " : "TCP counters unavailable · ";
        var momentLabel = historical ? $"At {capture.Sample.Timestamp.ToLocalTime():T} · " : "";
        ConnectionsStatusText.Text = momentLabel + scope + coverage + visibleCount +
            (frame.PartiallyAvailable ? " · endpoints partial" : "");
        var coverageTip = endpoints ? "" : !historical && !_monitoring.ProcessTraffic
            ? "TCP traffic collection is off in Preferences. Endpoint monitoring continues.\n" :
            "TCP partial coverage. Sent counts acknowledged payload bytes. Rates use consecutive observations; " +
            "totals count observed bytes up to this observation. UDP/QUIC is excluded. Short-lived sockets and unreadable or shared owners can be missed. " +
            (traffic is null ? "" : $"{traffic.ObservedSockets} attributable TCP sockets · {traffic.UnattributedSockets} unmatched or unreadable." +
                (traffic.ScanIncomplete ? " · scan incomplete." : "")) + "\n";
        ToolTip.SetTip(ConnectionsStatusText, coverageTip +
            $"{frame.UnavailableSockets} unmatched endpoints · {frame.UnavailableProcesses} unreadable processes" +
            (frame.LimitReached ? " · scan limit reached" : ""));

    }

    private static IEnumerable<ConnectionRow> ConnectionRows(ConnectionCapture capture, TransportProtocol? protocol)
    {
        var owners = capture.Owners.GroupBy(process => process.Identity)
            .ToDictionary(group => group.Key, group => group.First());
        if (capture.Connections is not { Available: true } frame) return [];
        return frame.Connections.Where(connection => protocol is null || connection.Protocol == protocol)
            .Select(connection =>
            {
                var owner = connection.Identity is { } identity ? owners.GetValueOrDefault(identity) : null;
                return new ConnectionRow(owner, connection.Identity, connection.ProcessId,
                    owner?.Name ?? $"PID {connection.ProcessId}", connection.Protocol, connection.LocalEndpoint.ToString(),
                    connection.RemoteEndpoint?.ToString() ?? "—", connection.State?.ToString() ?? "", capture.Sample.Timestamp);
            });
    }

    private static EndpointCounts BuildEndpointCounts(ConnectionCapture capture)
    {
        var rows = ConnectionRows(capture, protocol: null).ToArray();
        var individual = rows.GroupBy(row => (row.Key(false), row.Protocol)).ToDictionary(group => group.Key, group => group.Count());
        var grouped = rows.GroupBy(row => (row.Key(true), row.Protocol)).ToDictionary(group => group.Key, group => group.Count());
        return new EndpointCounts(individual, grouped);
    }

    private void ClearConnectionRows(string status)
    {
        ConnectionsStatusText.Text = status;
        ToolTip.SetTip(ConnectionsStatusText, null);
        ClearActivityRows(ConnectionsList);
        ClearActivityRows(ConnectionSummaryList);
    }

    private static (ProcessLifetimeIdentity?, int, TransportProtocol, string, string) EndpointIdentity(ConnectionRow row) =>
        (row.Lifetime, row.Pid, row.Protocol, row.Local, row.Remote);

    private void OpenConnectionEndpoints(ConnectionSummary row)
    {
        _connectionDrilldown = row.Filter;
        _connectionView = 2;
        ShowActivityToolbar();
        ShowConnections();
    }

    private void OnConnectionPinClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ConnectionSummary row }) ToggleConnectionPin(row);
    }

    private void ToggleConnectionPin(ConnectionSummary row)
    {
        if (row.Owner is not { } owner) return;
        _pins.Toggle(owner, row.Filter.Grouped);
        SavePreferences();
        UpdateProcessRetention();
        ShowConnections();
        ShowProcesses();
    }
}
