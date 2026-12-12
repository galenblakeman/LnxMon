using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using MonCore.Monitoring;
using MonCore.Linux;

namespace LnxMon;

public partial class MainWindow
{
    private ConnectionFilter? _connectionDrilldown;
    private string? _connectionEmptyMessage;
    private readonly ConditionalWeakTable<ConnectionCapture, EndpointCounts> _connectionCounts = new();

    private sealed record EndpointCounts(Dictionary<(string Key, TransportProtocol Protocol), int> ByProcess,
        Dictionary<(string Key, TransportProtocol Protocol), int> ByApp);

    private sealed record ConnectionFilter(string Key, bool Grouped, string Name);

    private sealed record ConnectionRow(ProcessUsage? Owner, ProcessLifetimeIdentity? Lifetime, int Pid,
        string Process, TransportProtocol Protocol, string Local, string Remote, string State, DateTimeOffset ObservedAt)
    {
        public bool Matches(string query) => MatchesOwner(query) || MatchesEndpoint(query);

        private bool MatchesOwner(string query) => Process.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            Pid.ToString().Contains(query, StringComparison.Ordinal) ||
            Owner?.ImagePath.Contains(query, StringComparison.OrdinalIgnoreCase) == true;

        private bool MatchesEndpoint(string query) =>
            Protocol.ToString().Contains(query, StringComparison.OrdinalIgnoreCase) ||
            Local.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            Remote.Contains(query, StringComparison.OrdinalIgnoreCase) ||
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
        SetConnectionView(endpoints);
        var (capture, history, historical) = SelectConnectionCapture(_session);
        if (capture?.Connections is not { Available: true } frame)
        {
            ShowMissingConnectionCapture(capture);
            return;
        }

        RenderConnections(capture, frame, history, endpoints, historical);
    }

    private (ConnectionCapture? Capture, IReadOnlyList<ConnectionCapture> History, bool Historical)
        SelectConnectionCapture(MonitorSession session)
    {
        var history = _openedIncident is null ? session.Connections.Captures : _openedConnections;
        var historical = _selectedMoment is not null;
        return (historical ? FindMomentCapture(history) : session.Connections.Latest, history, historical);
    }

    private ConnectionCapture? FindMomentCapture(IReadOnlyList<ConnectionCapture> history) => _current is { } moment
        ? history.LastOrDefault(item => SampleKey.Of(item.Sample).Matches(moment)) : null;

    private void SetConnectionView(bool endpoints)
    {
        ConnectionSummaryTable.IsVisible = ConnectionSortBox.IsVisible = !endpoints;
        ConnectionEndpointTable.IsVisible = EndpointSortBox.IsVisible = endpoints;
        ClearConnectionDrilldown.IsVisible = endpoints && _connectionDrilldown is not null;
    }

    private void ShowMissingConnectionCapture(ConnectionCapture? capture)
    {
        var moment = _selectedMoment is not null && _current is { } sample
            ? $"At {sample.Timestamp.ToLocalTime():G} · " : "";
        _connectionEmptyMessage = capture is null ? "No endpoint observation" : "Connection tables unavailable";
        ClearConnectionRows(moment + _connectionEmptyMessage);
        if (SelectedActivityRow is null) UpdateActivitySelection(null);
    }

    private void RenderConnections(ConnectionCapture capture, NetworkConnectionsFrame frame,
        IReadOnlyList<ConnectionCapture> history, bool endpoints, bool historical)
    {
        TcpTrafficSnapshot? TrafficAt(ConnectionCapture item) => _openedIncident is not null
            ? _openedTraffic.GetValueOrDefault(SampleKey.Of(item.Sample))
            : historical ? TcpTrafficSnapshot.For(item.Connections) : CurrentTraffic(item.Connections);
        var query = ActivityQuery;
        var protocol = SelectedConnectionProtocol();
        var captures = CapturesForPeriod(history, capture, ConnectionPeriodBox.SelectedIndex);
        IEnumerable<ConnectionRow> ReadRows(TransportProtocol? protocolFilter)
        {
            var observations = captures.SelectMany(item => ConnectionRows(item, protocolFilter));
            return ConnectionPeriodBox.SelectedIndex > 0 ? observations.DistinctBy(EndpointIdentity) : observations;
        }

        var rows = FilterConnectionOwners(ReadRows(protocol), endpoints);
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
            return RetainedTraffic(row.ObservedAt, Find);
        }

        TcpTrafficReading? RetainedTraffic(DateTimeOffset observedAt, Func<TcpTrafficSnapshot?, TcpTrafficReading?> find)
        {
            trafficHistory ??= captures.DistinctBy(item => item.Sample.Timestamp).ToDictionary(item => item.Sample.Timestamp);
            var earlier = trafficHistory.GetValueOrDefault(observedAt);
            return earlier is not null && find(TrafficAt(earlier)) is { } old
                ? old with { SentRate = null, ReceivedRate = null } : null;
        }

        IEnumerable<ConnectionRow> ReadAllRows() => ReadRows(null);
        var visibleCount = endpoints
            ? ShowConnectionEndpoints(rows, query, ReadAllRows)
            : ShowConnectionSummaries(rows, query, ReadAllRows, RowTraffic, history, capture, protocol, frame.Connections.Count);
        _connectionEmptyMessage = (endpoints ? ConnectionsList : ConnectionSummaryList).ItemCount > 0 ? null
            : !ReadAllRows().Any() ? "No endpoints observed" : "No connections match the current filters";
        ShowConnectionStatus(capture, frame, traffic, endpoints, historical, visibleCount);
        if (SelectedActivityRow is null) UpdateActivitySelection(null);
    }

    private TransportProtocol? SelectedConnectionProtocol() => ConnectionProtocolBox.SelectedIndex switch
    {
        1 => TransportProtocol.Tcp,
        2 => TransportProtocol.Udp,
        _ => null
    };

    private static IEnumerable<ConnectionCapture> CapturesForPeriod(IReadOnlyList<ConnectionCapture> history,
        ConnectionCapture capture, int selectedPeriod)
    {
        if (selectedPeriod is not (1 or 2)) return [capture];
        var current = capture.Sample.Timestamp;
        var cutoff = current.AddMinutes(selectedPeriod == 1 ? -1 : -5);
        return history.TakeWhile(item => !ReferenceEquals(item, capture))
            .Where(item => item.Sample.Timestamp >= cutoff && item.Sample.Timestamp <= current && item.Available)
            .Reverse().Prepend(capture);
    }

    private IEnumerable<ConnectionRow> FilterConnectionOwners(IEnumerable<ConnectionRow> rows, bool endpoints)
    {
        if (ConnectionAppsOnlyBox.IsChecked == true)
            rows = rows.Where(row => row.Owner is { } owner && IsDesktopApplication(owner.ImagePath));
        return ConnectionPinsOnlyBox.IsChecked == true ? KeepPinnedConnections(rows, endpoints) : rows;
    }

    private IEnumerable<ConnectionRow> KeepPinnedConnections(IEnumerable<ConnectionRow> rows, bool endpoints)
    {
        var grouped = _connectionView == 1 || _connectionDrilldown?.Grouped == true;
        var includeGroupPins = endpoints && _connectionDrilldown is null;
        return rows.Where(row => row.Owner is { } owner &&
            (_pins.Contains(owner, grouped) || (includeGroupPins && _pins.Contains(owner, true))));
    }

    private static readonly Func<ConnectionRow, string>[] EndpointSortKeys =
        [row => row.Process, row => row.Protocol.ToString(), row => row.Local, row => row.Remote, row => row.State];

    private string ShowConnectionEndpoints(IEnumerable<ConnectionRow> rows, string query,
        Func<IEnumerable<ConnectionRow>> readAllRows)
    {
        if (_connectionDrilldown is { } filter)
            rows = rows.Where(row => row.Key(filter.Grouped) == filter.Key);
        var matching = rows.Where(row => row.Matches(query)).ToArray();
        var key = EndpointSortKeys.ElementAtOrDefault(EndpointSortBox.SelectedIndex) ?? EndpointSortKeys[0];
        var sorted = SortAscending(EndpointSortBox) ? matching.OrderBy(key, StringComparer.OrdinalIgnoreCase)
            : matching.OrderByDescending(key, StringComparer.OrdinalIgnoreCase);
        var visible = sorted.Take(ActivityLimit).ToArray();
        ReplaceActivityRows(ConnectionsList, visible, EndpointIdentity, readAllRows());
        return visible.Length < matching.Length
            ? $"{visible.Length} of {matching.Length} endpoints" : $"{visible.Length} observed endpoints";
    }

    private string ShowConnectionSummaries(IEnumerable<ConnectionRow> rows, string query,
        Func<IEnumerable<ConnectionRow>> readAllRows, Func<ConnectionRow, bool, TcpTrafficReading?> readTraffic,
        IReadOnlyList<ConnectionCapture> history, ConnectionCapture capture, TransportProtocol? protocol, int endpointCount)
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
                Traffic: readTraffic(first, canGroup));
        }

        var summaries = rows.GroupBy(row => row.Key(grouped), StringComparer.Ordinal)
            .Where(group => group.Any(row => row.Matches(query)))
            .Select(BuildSummary).OrderByDescending(row => row.Pinned);
        IEnumerable<ConnectionSummary> HiddenSummary()
        {
            if (_activitySelections.GetValueOrDefault(ConnectionSummaryList) is not ConnectionSummary selected)
                yield break;
            var matches = readAllRows().Where(row => row.Key(grouped) == selected.Filter.Key)
                .GroupBy(row => row.Key(grouped), StringComparer.Ordinal);
            foreach (var group in matches) yield return BuildSummary(group);
        }
        var sorted = SortConnectionSummaries(summaries);
        var visible = sorted.ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase).Take(ActivityLimit).ToArray();
        SetConnectionSummaryTrails(visible, history, capture, grouped, protocol);
        ReplaceActivityRows(ConnectionSummaryList, visible, row => row.Filter.Key, HiddenSummary());
        return ConnectionPeriodBox.SelectedIndex > 0
            ? $"{visible.Length} shown · retained endpoint observations"
            : $"{visible.Length} shown · {endpointCount} observed endpoints";
    }

    private static readonly Func<IOrderedEnumerable<ConnectionSummary>, IOrderedEnumerable<ConnectionSummary>>[] SummarySorts =
    [
        rows => rows.ThenByDescending(row => row.Total),
        rows => rows.ThenByDescending(row => row.Tcp),
        rows => rows.ThenByDescending(row => row.Udp),
        rows => rows.ThenByDescending(row => row.Name, StringComparer.OrdinalIgnoreCase),
        rows => rows.ThenByDescending(row => row.ObservedAt),
        rows => rows.ThenByDescending(row => row.Traffic?.SentRate),
        rows => rows.ThenByDescending(row => row.Traffic?.ReceivedRate),
        rows => rows.ThenByDescending(row => row.Traffic?.SentBytes),
        rows => rows.ThenByDescending(row => row.Traffic?.ReceivedBytes)
    ];

    private IOrderedEnumerable<ConnectionSummary> SortConnectionSummaries(IOrderedEnumerable<ConnectionSummary> summaries)
    {
        const int sortByName = 3;
        var index = ConnectionSortBox.SelectedIndex;
        if (index == sortByName && SortAscending(ConnectionSortBox))
            return summaries.ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase);
        return (SummarySorts.ElementAtOrDefault(index) ?? SummarySorts[0])(summaries);
    }

    private void SetConnectionSummaryTrails(ConnectionSummary[] visible, IReadOnlyList<ConnectionCapture> history,
        ConnectionCapture capture, bool grouped, TransportProtocol? protocol)
    {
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
    }

    private void ShowConnectionStatus(ConnectionCapture capture, NetworkConnectionsFrame frame, TcpTrafficSnapshot? traffic,
        bool endpoints, bool historical, string visibleCount)
    {
        var scope = ConnectionScope(endpoints);
        var momentLabel = historical ? $"At {capture.Sample.Timestamp.ToLocalTime():G} · " : "";
        var trafficEnabled = historical || _monitoring.ProcessTraffic;
        ConnectionsStatusText.Text = momentLabel + scope + (_connectionEmptyMessage ?? visibleCount) +
            (frame.PartiallyAvailable ? " · Endpoint coverage partial" : "") +
            TrafficCoverage(endpoints, trafficEnabled, traffic);
        ToolTip.SetTip(ConnectionsStatusText, TrafficCoverageTip(endpoints, trafficEnabled, traffic) + EndpointCoverageTip(frame));
    }

    private string ConnectionScope(bool endpoints) =>
        endpoints && _connectionDrilldown is { } selected ? $"{selected.Name} · " : "";

    private static string TrafficCoverage(bool endpoints, bool trafficEnabled, TcpTrafficSnapshot? traffic)
    {
        if (endpoints) return "";
        if (!trafficEnabled) return " · TCP traffic off";
        return traffic is { Available: true }
            ? $" · TCP traffic partial ({traffic.ObservedSockets} counted; UDP bytes unavailable)"
            : " · TCP counters unavailable";
    }

    private static string TrafficCoverageTip(bool endpoints, bool trafficEnabled, TcpTrafficSnapshot? traffic)
    {
        if (endpoints) return "";
        if (!trafficEnabled) return "TCP traffic collection is off in Preferences. Endpoint monitoring continues.\n";
        return "TCP partial coverage. Sent counts acknowledged payload bytes. Rates use consecutive observations; " +
            "totals count observed bytes up to this observation. UDP/QUIC is excluded. Short-lived sockets and unreadable or shared owners can be missed. " +
            TrafficSocketCounts(traffic) + "\n";
    }

    private static string TrafficSocketCounts(TcpTrafficSnapshot? traffic) => traffic is null ? "" :
        $"{traffic.ObservedSockets} attributable TCP sockets · {traffic.UnattributedSockets} unmatched or unreadable." +
        (traffic.ScanIncomplete ? " · scan incomplete." : "");

    private static string EndpointCoverageTip(NetworkConnectionsFrame frame) =>
        $"{frame.UnavailableSockets} unmatched endpoints · {frame.UnavailableProcesses} unreadable processes" +
        (frame.LimitReached ? " · scan limit reached" : "");

    private static IEnumerable<ConnectionRow> ConnectionRows(ConnectionCapture capture, TransportProtocol? protocol)
    {
        var owners = capture.Owners.GroupBy(process => process.Identity)
            .ToDictionary(group => group.Key, group => group.First());
        if (capture.Connections is not { Available: true } frame) return [];
        return frame.Connections.Where(connection => protocol is null || connection.Protocol == protocol)
            .Select(connection => CreateConnectionRow(connection, owners, capture.Sample.Timestamp));
    }

    private static ConnectionRow CreateConnectionRow(NetworkConnection connection,
        Dictionary<ProcessLifetimeIdentity, ProcessUsage> owners, DateTimeOffset observedAt)
    {
        var owner = connection.Identity is { } identity ? owners.GetValueOrDefault(identity) : null;
        return new ConnectionRow(owner, connection.Identity, connection.ProcessId,
            ConnectionOwnerName(owner, connection.ProcessId),
            connection.Protocol, connection.LocalEndpoint.ToString(),
            connection.RemoteEndpoint is { } remote ? remote.ToString() : "—",
            connection.State is { } state ? state.ToString() : "", observedAt);
    }

    private static string ConnectionOwnerName(ProcessUsage? owner, int pid) => owner?.Name ?? $"PID {pid}";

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
