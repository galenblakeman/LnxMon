using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using MonCore.Linux;
using MonCore.Monitoring;

internal sealed class TerminalDashboard
{
    private sealed record Frame(MonitorSample Sample, NetworkConnectionsFrame? Connections)
    {
        public int Entries => Sample.Processes.Count + (Connections?.Connections.Count ?? 0) +
            (TcpTrafficSnapshot.For(Connections)?.ByProcess.Count ?? 0);
    }

    private sealed record Row(string Line, string[] Details, ProcessUsage? Process = null, object? Identity = null);
    private readonly record struct ConnectionOwner(object Key, string Name, string? Path, int Pid, ProcessLifetimeIdentity? Lifetime);
    private sealed record ConnectionApp(ConnectionOwner[] Owners, NetworkConnection[] Endpoints, int Tcp, TcpTrafficReading? Traffic, TcpTrafficBytes? Totals)
    {
        public ConnectionOwner Owner => Owners[0];
        public int Udp => Endpoints.Length - Tcp;
    }

    private sealed class TabSelection
    {
        public int Cursor;
        public int Offset;
        public int Horizontal;
        public object? Identity;
    }

    private sealed record Column(string Label, int Width, int Sort = -1, bool RightAligned = true);

    private static readonly Column[][] Columns =
    [
        [new("Pin", 3, RightAligned: false), new("Name", 20, RightAligned: false), new("PID", 8),
            new("CPU", 9, 0), new("Resident", 11, 1), new("GPU", 8, 3), new("I/O", 12, 2),
            new("Threads", 10, 4), new("FDs", 7, 5)],
        [new("Unit", 24, 0, false), new("State", 13, 1, false), new("CPU", 9, 2),
            new("Resident", 11, 3), new("I/O", 12, 4)],
        [new("App", 20, 1, false), new("TCP", 7, 2), new("UDP", 7, 7),
            new("RX/s", 12, WatchOptions.ReceiveRateSort), new("TX/s", 12, 4),
            new("Received", 13, 5), new("Sent", 13, 6), new("Endpoints", 10, 0)],
        [new("Name", 20, 3, false), new("CPU time", 14, 0), new("CPU share", 9), new("Disk I/O", 13, 1),
            new("GPU time", 11, 2), new("Lifetimes", 13, 4), new("Last active", 18, 5), new("GPU share", 9)],
        []
    ];

    private static readonly string ProductName = "LnxMon " +
        (typeof(TerminalDashboard).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? typeof(TerminalDashboard).Assembly.GetName().Version?.ToString(3));

    private static readonly string HostName = Environment.MachineName;

    private const int MaxFrames = 1800;
    private const int MaxEntries = 500_000;
    private static readonly string[] Tabs = WatchOptions.Views;
    private static readonly string[] Sorts = WatchOptions.Sorts;
    // Shortcut order follows WinMon where the view exposes the same measurements.
    // Keep the saved sort indexes stable.
    private static readonly int[][] SortKeys =
    [
        [0, 1, 3, 2, 4, 5], [2, 3, 4, 0, 1], [WatchOptions.ReceiveRateSort, 4, 5, 6, 2, 7],
        [0, 1, 2, 3, 4, 5], []
    ];
    private static readonly string[] HelpLines =
    [
        "|F1–F5| / |Tab| / |Shift+Tab|: views   |1–6|: sort",
        "Connections: |1| sort by RX/s · |R| traffic period",
        "|S|: cycle sort (Services: cycle status filter)",
        "|Up/Down| / |PgUp/PgDn| / |Home/End|: select",
        "|Enter|: details · |?|: help · |Esc|: close or clear filter",
        "Details/help: |Up/Down| / |PgUp/PgDn| / |Home/End| scroll",
        "|Left/Right| or |H/L| pan tables and details",
        "|[ ]|: history   |Alt+Left/Right|: jump 60",
        "|Space|: pause/live   |Q|: quit",
        "|/|: search · |Backspace|: delete search text",
        "|A|: App Only · |T|: Top",
        "Processes: |G| group · |P| pin · |N| pinned only",
        "Services: |S| status · |W| workers · |U| manager · |R| refresh",
        "Usage: |U| period   |B|: toggle TCP traffic"
    ];

    private static readonly int[] Limits = [0, 5, 10, 15, 20, 50];
    private static readonly int[] UsageSeconds = [60, 300, 1800];
    private readonly WatchOptions _options;
    private readonly IWatchTerminal _terminal;
    private readonly Func<bool, CancellationToken, Task<LinuxServiceInventoryResult>> _readServices;
    private readonly ResourcePanels _panels;
    private readonly object _gate = new();
    private readonly Queue<Frame> _frames = new();
    private readonly UsageLedger _usage = new(DateTimeOffset.UtcNow, ProcessIdentityPolicy.ExactPaths);
    private readonly ProcessPins _pins = new(ProcessIdentityPolicy.ExactPaths);
    private readonly string _bootId = LinuxUsageArchiveStore.ReadBootId();
    private readonly string? _processor = LinuxHardwareInventory.ReadProcessorModel();
    private readonly string[] _filters;
    private readonly bool[] _appsOnly;
    private bool _serviceWorkers;
    private LinuxServiceStatus _serviceStatus;
    private readonly int[] _tabSorts = new int[Tabs.Length];
    private static readonly string[][] OtherSorts =
    [
        [], ["name", "state", "cpu", "memory", "io"], ["endpoints", "app", "TCP", "RX/s", "TX/s", "received", "sent", "UDP"],
        ["cpu time", "disk I/O", "GPU time", "name", "lifetimes", "last active"], []
    ];
    private readonly List<(DateTimeOffset At, bool User, LinuxServiceInventoryResult Data)> _serviceHistory = [];
    private Frame? _selected;
    private bool _expired;
    private int _entries;
    private long _frameVersion;
    private int _tab;
    private int _sort;
    private int _top;
    private readonly TabSelection[] _selections = Tabs.Select(_ => new TabSelection()).ToArray();
    private TabSelection Selection => _selections[_tab];
    private int _detailOffset;
    private int _detailHorizontal;
    private int _usagePeriod = 1;
    private int _trafficSeconds;
    private (Frame Anchor, Frame First, int Seconds, TcpTrafficPeriod Totals)? _trafficPeriod;
    private (Frame Anchor, Frame First, int Seconds, UsageLedger Ledger, double ObservedSeconds)? _historicalUsage;
    private bool _group;
    private bool _pinnedOnly;
    private bool _editing;
    private bool _help;
    private string _query = "";
    private Row? _visibleRow;
    private int _visibleRows = 1;
    private int _lastDrawWidth;
    private Row? _detail;
    private LinuxMonitoringOptions _monitoring;
    private bool _userServices;
    private Task<LinuxServiceInventoryResult>? _services;
    private bool _serviceRequestUser;

    public TerminalDashboard(WatchOptions options, IWatchTerminal? terminal = null,
        Func<bool, CancellationToken, Task<LinuxServiceInventoryResult>>? readServices = null)
    {
        _options = options;
        _terminal = terminal ?? new ConsoleWatchTerminal();
        _readServices = readServices ?? LinuxServiceInventory.ReadAsync;
        _panels = new(options.Color, options.Ascii);
        var saved = options.Preferences;
        _tab = saved.Tab;
        _sort = saved.Sort;
        _top = saved.Top;
        _group = saved.Group;
        _pinnedOnly = saved.PinnedOnly;
        _filters = saved.Filters ?? new string[Tabs.Length];
        _appsOnly = saved.AppsOnly ?? new bool[Tabs.Length];
        _serviceWorkers = saved.ServiceWorkers;
        _serviceStatus = saved.ServiceStatus;
        _trafficSeconds = saved.TrafficSeconds;
        for (var i = 1; i < Tabs.Length; i++)
            if (saved.TabSorts is { } sorts && i < sorts.Length && OtherSorts[i].Length > 0)
                _tabSorts[i] = Math.Clamp(sorts[i], 0, OtherSorts[i].Length - 1);
        _monitoring = new(HardwareSensors: options.Sensors, ProcessTraffic: options.Traffic)
        {
            CollectFileDescriptorCounts = true
        };
        _pins.Restore((saved.Pins ?? []).Where(pin => pin is not null && (pin.Grouped || saved.BootId == _bootId)));
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var writer = _options.RecordDirectory is { } path
            ? new WatchRecorder(path, _options.RetentionSeconds, _options.CheckpointSeconds) : null;
        if (writer is not null)
            foreach (var sample in await writer.RecoverAsync(stop.Token))
                AppendFrame(new(sample, null));
        var collector = Task.Run(() => LinuxLiveReports.ObserveAsync((sample, connections) =>
        {
            lock (_gate)
            {
                AppendFrame(new(sample, connections));
                _usage.Add(sample);
                writer?.Record(sample);
            }
        }, stop.Token, devices: _options.Devices, monitoring: () => Volatile.Read(ref _monitoring)));
        Task checkpoint = Task.CompletedTask;
        _terminal.Write("\u001b[?1049h\u001b[?25l");
        try
        {
            var state = (-1L, -1, -1, -1);
            while (!stop.IsCancellationRequested && !collector.IsCompleted)
            {
                var handledKey = false;
                while (_terminal.KeyAvailable)
                {
                    var input = _terminal.ReadKey();
                    if (handledKey && !_editing && _detail is null && !_help &&
                        input.Key is ConsoleKey.Enter or ConsoleKey.P)
                        Draw();
                    if (!HandleKey(input, stop.Token)) return;
                    handledKey = true;
                }
                await UpdateServicesAsync(stop.Token);
                if (writer is not null && checkpoint.IsCompleted)
                {
                    await checkpoint;
                    if (writer.CheckpointDue) checkpoint = Task.Run(() => SaveWatchCheckpointAsync(writer));
                }
                var current = (Volatile.Read(ref _frameVersion), _terminal.Width, _terminal.Height, _serviceHistory.Count);
                if (handledKey || current != state)
                {
                    Draw();
                    state = current;
                }
                await Task.Delay(150, stop.Token);
            }
            await collector;
        }
        finally
        {
            stop.Cancel();
            _terminal.Write("\u001b[?25h\u001b[?1049l");
            try
            {
                await collector;
                if (_services is not null) await _services;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally { await checkpoint; }
            if (writer is not null) await writer.CheckpointAsync();
            _options.Save(new(_tab, _sort, _top, _group, _pinnedOnly, _bootId, _pins.Snapshot(), _filters, _tabSorts,
                _appsOnly, _serviceWorkers, _serviceStatus, _trafficSeconds));
        }
    }

    private static async Task SaveWatchCheckpointAsync(WatchRecorder writer)
    {
        try { await writer.CheckpointAsync(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            Console.Error.WriteLine($"Watch checkpoint could not be saved: {ex.Message}");
        }
    }

    private void AppendFrame(Frame frame)
    {
        _frames.Enqueue(frame);
        Interlocked.Increment(ref _frameVersion);
        _entries += frame.Entries;
        while (_frames.Count > 1 && (_frames.Count > MaxFrames || _entries > MaxEntries ||
            Stopwatch.GetElapsedTime(_frames.Peek().Sample.MonotonicTimestamp, frame.Sample.MonotonicTimestamp).TotalMinutes > 30))
        {
            var removed = _frames.Dequeue();
            if (ReferenceEquals(_selected, removed)) { _selected = null; _expired = true; }
            _entries -= removed.Entries;
        }
    }

    private bool HandleKey(ConsoleKeyInfo input, CancellationToken token)
    {
        if (_editing)
        {
            EditFilter(input);
            return true;
        }

        if (input.Key == ConsoleKey.Q) return false;
        if (_detail is not null || _help)
        {
            if (input.Key is ConsoleKey.Escape or ConsoleKey.Enter || input.KeyChar == '?')
            { _detail = null; _help = false; }
            else NavigateDetails(input.Key);
            return true;
        }

        HandleShortcut(input, token);
        return true;
    }

    private void EditFilter(ConsoleKeyInfo input)
    {
        if (input.Key == ConsoleKey.Enter) { _filters[_tab] = _query; ResetSelection(); _editing = false; }
        else if (input.Key == ConsoleKey.Escape) _editing = false;
        else if (input.Key == ConsoleKey.Backspace && _query.Length > 0) _query = _query[..^1];
        else if (!char.IsControl(input.KeyChar) && _query.Length < 128) _query += input.KeyChar;
    }

    private void HandleShortcut(ConsoleKeyInfo input, CancellationToken token)
    {
        if (input.KeyChar == '/') { _query = _filters[_tab] ?? ""; _editing = true; return; }
        if (input.KeyChar == '?') { _help = true; _detailOffset = _detailHorizontal = 0; return; }
        if (input.KeyChar is '[' or ']')
        {
            Move(input.KeyChar == '[' ? -1 : 1);
            return;
        }
        var key = input.Key;
        switch (key)
        {
            case ConsoleKey.Escape:
                _filters[_tab] = "";
                ResetSelection();
                break;
            case ConsoleKey.Tab:
                SwitchTab((_tab + Tabs.Length + (input.Modifiers.HasFlag(ConsoleModifiers.Shift) ? -1 : 1)) % Tabs.Length);
                break;
            case >= ConsoleKey.D1 and <= ConsoleKey.D6 when input.KeyChar is >= '1' and <= '6':
                SelectSort(key - ConsoleKey.D1);
                break;
            case >= ConsoleKey.F1 and <= ConsoleKey.F5:
                SwitchTab(key - ConsoleKey.F1);
                break;
            case ConsoleKey.Enter when _visibleRow is not null:
                _detail = _visibleRow;
                _detailOffset = _detailHorizontal = 0;
                break;
            case ConsoleKey.Spacebar:
                lock (_gate)
                {
                    _selected = _selected is null && !_expired ? _frames.LastOrDefault() : null;
                    _expired = false;
                }
                break;
            default: NavigateRows(input, token); break;
        }
    }

    private void NavigateRows(ConsoleKeyInfo input, CancellationToken token)
    {
        switch (input.Key)
        {
            case ConsoleKey.DownArrow: SelectRow(Selection.Cursor + 1); break;
            case ConsoleKey.UpArrow: SelectRow(Selection.Cursor - 1); break;
            case ConsoleKey.PageDown: SelectRow(Selection.Cursor + _visibleRows); break;
            case ConsoleKey.PageUp: SelectRow(Selection.Cursor - _visibleRows); break;
            case ConsoleKey.Home: SelectRow(0); break;
            case ConsoleKey.End: SelectRow(int.MaxValue); break;
            case ConsoleKey.LeftArrow when input.Modifiers.HasFlag(ConsoleModifiers.Alt): Move(-60); break;
            case ConsoleKey.RightArrow when input.Modifiers.HasFlag(ConsoleModifiers.Alt): Move(60); break;
            case ConsoleKey.LeftArrow or ConsoleKey.H: Selection.Horizontal = Math.Max(0, Selection.Horizontal - 12); break;
            case ConsoleKey.RightArrow or ConsoleKey.L: Selection.Horizontal += 12; break;
            default: HandleViewShortcut(input.Key, token); break;
        }
    }

    private void HandleViewShortcut(ConsoleKey key, CancellationToken token)
    {
        if (_tab == 1 && key is ConsoleKey.R or ConsoleKey.U or ConsoleKey.W or ConsoleKey.S)
        {
            HandleServiceShortcut(key, token);
            return;
        }

        switch (key)
        {
            case ConsoleKey.B:
                Volatile.Write(ref _monitoring, _monitoring with
                { ProcessTraffic = !_monitoring.ProcessTraffic, TrafficEpoch = _monitoring.TrafficEpoch + 1 });
                break;
            case ConsoleKey.R when _tab == WatchOptions.ConnectionsTab:
                var periods = WatchOptions.TrafficPeriods;
                _trafficSeconds = periods[(Array.IndexOf(periods, _trafficSeconds) + 1) % periods.Length];
                break;
            case ConsoleKey.U when _tab == 3:
                _usagePeriod = (_usagePeriod + 1) % UsageSeconds.Length;
                break;
            case ConsoleKey.A when WatchOptions.SupportsAppsOnly(_tab):
                _appsOnly[_tab] = !_appsOnly[_tab];
                ResetSelection();
                break;
            case ConsoleKey.S:
                if (_tab == 0) _sort = (_sort + 1) % Sorts.Length;
                else if (OtherSorts[_tab].Length > 0) _tabSorts[_tab] = (_tabSorts[_tab] + 1) % OtherSorts[_tab].Length;
                RevealSortColumn();
                break;
            case ConsoleKey.T:
                _top = Limits[(Array.IndexOf(Limits, _top) + 1) % Limits.Length];
                ResetSelection();
                break;
            case ConsoleKey.G when _tab == 0:
                _group = !_group;
                ResetSelection();
                break;
            case ConsoleKey.N when _tab == 0:
                _pinnedOnly = !_pinnedOnly;
                ResetSelection();
                break;
            case ConsoleKey.P when _tab == 0 && _visibleRow?.Process is { } process:
                _pins.Toggle(process, _group);
                break;
        }
    }

    private void HandleServiceShortcut(ConsoleKey key, CancellationToken token)
    {
        switch (key)
        {
            case ConsoleKey.R:
                StartServiceQuery(token);
                break;
            case ConsoleKey.U:
                _userServices = !_userServices;
                StartServiceQuery(token);
                ResetSelection();
                break;
            case ConsoleKey.W:
                _serviceWorkers = !_serviceWorkers;
                break;
            case ConsoleKey.S:
                _serviceStatus = _serviceStatus == LinuxServiceStatus.Failed ? LinuxServiceStatus.All : _serviceStatus + 1;
                ResetSelection();
                break;
        }
    }

    private void SelectSort(int index)
    {
        var keys = SortKeys[_tab];
        if (index >= keys.Length) return;
        if (_tab == 0) _sort = keys[index];
        else _tabSorts[_tab] = keys[index];
        RevealSortColumn();
    }

    private void Move(int direction)
    {
        lock (_gate)
        {
            var frames = _frames.ToArray();
            if (frames.Length == 0) return;
            var index = _expired ? 0 : _selected is null ? frames.Length - 1 : Array.IndexOf(frames, _selected);
            _selected = frames[Math.Clamp(index + direction, 0, frames.Length - 1)];
            _expired = false;
        }
    }

    private void SwitchTab(int tab)
    {
        _tab = tab;
        _visibleRow = null;
    }

    private void ResetSelection()
    {
        SelectRow(0);
        Selection.Offset = 0;
    }

    private void SelectRow(int cursor)
    {
        Selection.Cursor = Math.Max(0, cursor);
        Selection.Identity = null;
        _visibleRow = null;
    }

    private void NavigateDetails(ConsoleKey key)
    {
        var page = Math.Max(1, _terminal.Height - 4);
        var lastPage = Math.Max(0, (_detail?.Details ?? HelpLines).Length - page);
        switch (key)
        {
            case ConsoleKey.UpArrow: _detailOffset--; break;
            case ConsoleKey.DownArrow: _detailOffset++; break;
            case ConsoleKey.PageUp: _detailOffset -= page; break;
            case ConsoleKey.PageDown: _detailOffset += page; break;
            case ConsoleKey.Home: _detailOffset = 0; break;
            case ConsoleKey.End: _detailOffset = lastPage; break;
            case ConsoleKey.LeftArrow or ConsoleKey.H: _detailHorizontal -= 12; break;
            case ConsoleKey.RightArrow or ConsoleKey.L: _detailHorizontal += 12; break;
        }
        _detailOffset = Math.Clamp(_detailOffset, 0, lastPage);
    }

    private int CurrentSort => _tab == 0 ? _sort : _tabSorts[_tab];

    private void RevealSortColumn()
    {
        var columns = Columns[_tab];
        var target = Array.FindIndex(columns, column => column.Sort == CurrentSort);
        if (target < 0) return;
        var start = columns.Take(target).Sum(column => column.Width + 1);
        var width = Math.Max(1, _terminal.Width - 3);
        var end = start + Math.Max(columns[target].Width, columns[target].Label.Length + 3);
        Selection.Horizontal = Math.Min(start, Math.Max(Selection.Horizontal, end - width));
    }

    private async Task UpdateServicesAsync(CancellationToken token)
    {
        if (_services is { IsCompleted: true })
        {
            _serviceHistory.Add((DateTimeOffset.UtcNow, _serviceRequestUser, await _services));
            if (_serviceHistory.Count > 360) _serviceHistory.RemoveAt(0);
            _services = null;
        }
        if (_tab == 1 && _selected is null && !_expired &&
            !_serviceHistory.Any(service => service.User == _userServices && DateTimeOffset.UtcNow - service.At < TimeSpan.FromSeconds(5)))
            StartServiceQuery(token);
    }

    private void StartServiceQuery(CancellationToken token)
    {
        if (_services is not null) return;
        _serviceRequestUser = _userServices;
        _services = _readServices(_userServices, token);
    }

    private void Draw()
    {
        var height = _terminal.Height;
        var width = _terminal.Width;
        if (width < 48 || height < 13)
        {
            _terminal.Write("\u001b[H" + Clean("Resize terminal to 48 x 13 cells", Math.Max(1, width - 1)) + "\u001b[J");
            return;
        }
        if (width < _lastDrawWidth && Selection.Horizontal == 0)
            RevealSortColumn();
        _lastDrawWidth = width;
        var tabs = Tabs.Select((name, index) =>
            (Marker: index == _tab ? "> " : "  ", Key: $"[F{index + 1}]", Label: $" {name}")).ToArray();
        IEnumerable<int> visibleTabs = tabs.Sum(tab => tab.Marker.Length + tab.Key.Length + tab.Label.Length) +
            2 * (tabs.Length - 1) < width ? Enumerable.Range(0, tabs.Length) : [_tab];
        var tabBar = string.Join("  ", visibleTabs.Select(index =>
        {
            var (marker, key, label) = tabs[index];
            return _panels.Style(marker, ResourcePanels.Heading) +
                _panels.Style(key, index == _tab ? ResourcePanels.SelectedKey : ResourcePanels.Key) +
                _panels.Style(label, index == _tab ? ResourcePanels.Selected : ResourcePanels.Heading);
        }));
        var lines = new List<string> { "", tabBar };
        lock (_gate)
        {
            var frame = _expired ? null : _selected ?? _frames.LastOrDefault();
            lines[0] = Header(frame, width);
            if (_detail is null && !_help)
                DrawView(lines, frame, height, width);
        }
        if (_detail is not null || _help)
        {
            var content = _detail?.Details ?? HelpLines;
            var page = height - 4;
            _detailOffset = Math.Clamp(_detailOffset, 0, Math.Max(0, content.Length - page));
            _detailHorizontal = Math.Clamp(_detailHorizontal, 0, Math.Max(0, content.Max(line => _help ? line.Replace("|", "").Length : line.Length) - width + 1));
            lines.AddRange(content.Skip(_detailOffset).Take(page).Select(line => _help
                ? StyleKeys(line, _detailHorizontal, width - 1) : Slice(line, _detailHorizontal, width - 1)));
            Render(lines, height, width, "|[Arrows/Pg]| scroll · |[←/→]| pan · |[Esc]| close");
            return;
        }

        var footer = _editing ? "|[Enter]| apply · |[Esc]| cancel" : width < 76
            ? "|[Tab]| views  |[/]| filter  |[?]| help  |[Q]| quit"
            : "|[1-6]| sort  |[/]| filter  |[Enter]| details  |[Space]| pause  |[?]| help  |[Q]| quit";
        Render(lines, height, width, footer);
    }

    private string Header(Frame? frame, int width)
    {
        var status = _expired ? "HISTORY EXPIRED" : _selected is not null ? "HISTORY" :
            frame is null || frame.Sample.IsGap ? "WARMING UP" : "LIVE";
        if (_selected is not null)
            status += $" {_selected.Sample.Timestamp.ToLocalTime():T}";
        var hostWidth = width - ProductName.Length - status.Length - 7;
        var title = ProductName + (hostWidth > 0 ? " · " + Clean(HostName, hostWidth) : "") + " · ";
        var color = !_expired && _selected is null && frame is { Sample.IsGap: false }
            ? ResourcePanels.Live : ResourcePanels.Held;
        return _panels.Style(title, ResourcePanels.Heading) +
            _panels.Style(Clean(status, width - title.Length - 1), color);
    }

    private void DrawView(List<string> lines, Frame? frame, int height, int width)
    {
        if (frame is null)
        {
            _visibleRow = null;
            lines.Add(_expired ? StyleKeys("Selected observation was evicted. Press |Space| for Live.", 0, width - 1) : "Waiting for samples…");
            return;
        }

        var sample = frame.Sample;
        lines.AddRange(_panels.Draw(sample, _frames.Select(point => point.Sample).ToArray(), width - 1, height));
        if (_editing || !string.IsNullOrEmpty(_filters[_tab]) || _appsOnly[_tab])
        {
            var filter = _editing ? $"/{_query}_" :
                string.IsNullOrEmpty(_filters[_tab]) ? "" : $"Filter: {_filters[_tab]}";
            lines.Add(_appsOnly[_tab]
                ? StyleKeys("App Only |[A]|  ", 0, width - 1) + Clean(filter, width - 1 - "App Only [A]  ".Length)
                : filter);
        }
        var rows = _tab switch
        {
            0 => ProcessRows(sample, lines),
            1 => ServiceRows(sample, lines),
            2 => ConnectionRows(frame, lines),
            3 => UsageRows(sample, lines),
            _ => HardwareRows(sample)
        };
        AddRows(lines, rows, height, width);
    }

    private void AddRows(List<string> lines, Row[] rows, int height, int width)
    {
        var columns = Columns[_tab];
        var header = columns.Length == 0 ? "" : TableLine(columns, columns.Select(ColumnHeading).ToArray());
        var viewport = width - 3;
        if (header.Length > 0) lines.Add("");
        var available = Math.Max(1, height - lines.Count - 2);
        _visibleRows = available;
        var selection = Selection;
        var maxLength = rows.Aggregate(header.Length, (length, row) => Math.Max(length, row.Line.Length));
        selection.Horizontal = Math.Clamp(selection.Horizontal, 0, Math.Max(0, maxLength - viewport));
        if (header.Length > 0)
        {
            var marker = selection.Horizontal > 0 ? "< " : maxLength > viewport ? "> " : "  ";
            lines[^1] = _panels.Style(marker + Slice(header, selection.Horizontal, viewport), ResourcePanels.Key);
        }

        if (rows.Length == 0) { lines.Add("No matching observations"); _visibleRow = null; return; }
        var retained = selection.Identity is { } identity
            ? Array.FindIndex(rows, row => Equals(row.Identity, identity)) : -1;
        selection.Cursor = retained >= 0 ? retained : Math.Min(selection.Cursor, rows.Length - 1);
        selection.Offset = Math.Clamp(selection.Offset, Math.Max(0, selection.Cursor - available + 1),
            Math.Min(selection.Cursor, Math.Max(0, rows.Length - available)));
        _visibleRow = rows[selection.Cursor];
        // Keep a stable selection while a background view refreshes or rankings change.
        selection.Identity = _visibleRow.Identity ?? selection.Identity;
        for (var i = selection.Offset; i < Math.Min(rows.Length, selection.Offset + available); i++)
        {
            var text = (i == selection.Cursor ? "> " : "  ") + Slice(rows[i].Line, selection.Horizontal, viewport);
            lines.Add(i == selection.Cursor ? _panels.Style(text.PadRight(width - 1), ResourcePanels.Selected) : text);
        }
    }

    private string ColumnHeading(Column column)
    {
        if (column.Sort < 0) return column.Label;
        var key = Array.IndexOf(SortKeys[_tab], column.Sort) + 1;
        var active = column.Sort == CurrentSort ? (_options.Ascii ? "*" : "▸") : "";
        return key > 0 ? $"{active}{key} {column.Label}" : active + column.Label;
    }

    private static string TableLine(Column[] columns, params string[] values) =>
        string.Join(" ", columns.Select((column, index) =>
        {
            var value = values[index];
            if (column.Width == 0) return value;
            value = Clean(value, column.Width);
            return column.RightAligned ? value.PadLeft(column.Width) : value.PadRight(column.Width);
        }));

    private static string Slice(string text, int offset, int width) =>
        offset >= text.Length ? "" : Clean(text.Substring(offset, Math.Min(width, text.Length - offset)), width);

    // Pipes mark shortcut spans in the dashboard's own text. Clip visible text before styling.
    private string StyleKeys(string text, int offset, int width)
    {
        var parts = text.Split('|');
        var result = "";
        for (var i = 0; i < parts.Length && width > 0; i++)
        {
            var part = Slice(parts[i], offset, width);
            offset = Math.Max(0, offset - parts[i].Length);
            if (part.Length == 0) continue;
            result += _panels.Style(part, i % 2 == 0 ? ResourcePanels.Default : ResourcePanels.Key);
            width -= part.Length;
        }
        return result;
    }

    private void Render(List<string> lines, int height, int width, string footer)
    {
        if (lines.Count > height - 2) lines.RemoveRange(height - 2, lines.Count - height + 2);
        while (lines.Count < height - 2) lines.Add("");
        lines.Add(StyleKeys(footer, 0, width - 1));
        _terminal.Write("\u001b[H" + string.Join("\n", lines.Select(line =>
            (line.StartsWith("\u001b[", StringComparison.Ordinal) ? line : Clean(line, width - 1)) + "\u001b[K")) + "\u001b[J");
    }

    private Row[] ProcessRows(MonitorSample sample, List<string> lines)
    {
        lines.Add($"{sample.Processes.Count} observed · {sample.UnavailableProcesses} unavailable · sort {Sorts[_sort]} · " +
            $"{(_group ? "grouped" : "individual")} · Top {(_top == 0 ? "All" : _top)}{(_pinnedOnly ? " · pinned only" : "")}");
        var ranked = _group ? ProcessRanking.Rank([sample], grouped: true, includeInactive: true,
            identityPolicy: ProcessIdentityPolicy.ExactPaths).Processes : sample.Processes;
        var sorted = ranked.OrderByDescending(process => Sorts[_sort] switch
        {
            "memory" => process.WorkingSetBytes,
            "io" => process.IoBytesPerSecond,
            "gpu" => process.GpuPercent,
            "threads" => process.ThreadCount,
            "handles" => process.HandleCount,
            _ => process.ObservedCpuPercent
        }).ThenBy(process => process.ProcessId).ToArray();
        bool Visible(ProcessUsage process) => MatchesApp(process.ImagePath) && Matches(process.Name, process.ProcessId);
        var pinned = _pins.Resolve(sample, sorted, _group, _selected is not null)
            .Select(item => item.Usage).Where(Visible);
        var unpinned = _pinnedOnly ? [] : Limit(sorted.Where(process => !_pins.Contains(process, _group) && Visible(process)));
        return pinned.Concat(unpinned).Select(process =>
        {
            var reading = LinuxLiveReports.Process(process);
            var pin = _pins.Contains(process, _group) ? "*" : " ";
            var name = reading.Name + (process.MemberCount > 1 ? $" ({process.MemberCount})" : "");
            var details = new List<string>
            {
                reading.Name, $"PID {reading.Pid}   Start token {reading.StartToken}   {reading.Domain}",
                $"CPU {Percent(reading.CpuPercent)}   Resident {Bytes(reading.ResidentBytes)}   I/O {ByteRate(reading.IoBytesPerSecond)}",
                $"GPU {Percent(reading.GpuPercent)}   Threads {Count(reading.ThreadCount)}   FDs {Count(process.HandleCount)}"
            };
            if (process.MemberIds is { Count: > 0 } members)
            {
                details.Add("Member PIDs:");
                details.AddRange(members.Chunk(8).Select(group => "  " + string.Join(", ", group)));
            }
            object identity = _group && !string.IsNullOrEmpty(process.ImagePath) ? process.ImagePath : process.Identity;
            return new Row(TableLine(Columns[0], pin, name, Count(reading.Pid), Percent(reading.CpuPercent),
                Bytes(reading.ResidentBytes), Percent(reading.GpuPercent), ByteRate(reading.IoBytesPerSecond),
                Count(reading.ThreadCount), Count(process.HandleCount)), details.ToArray(), process, identity);
        }).ToArray();
    }

    private Row[] ServiceRows(MonitorSample sample, List<string> lines)
    {
        var status = _serviceStatus switch
        {
            LinuxServiceStatus.Running => "Running",
            LinuxServiceStatus.NotRunning => "Not running",
            LinuxServiceStatus.Failed => "Failed",
            _ => "All states"
        };
        lines.Add(StyleKeys($"|[S]| {status} · |[W]| Workers {(_serviceWorkers ? "on" : "off")}", 0, _terminal.Width - 1));
        lines.Add(_userServices ? "Current-user systemd manager" : "System systemd manager");
        var at = _selected is null ? DateTimeOffset.UtcNow : sample.Timestamp;
        var item = _serviceHistory.LastOrDefault(row => row.User == _userServices && row.At <= at);
        if (item.Data is not { } inventory || (_selected is not null && at - item.At > TimeSpan.FromSeconds(15)))
            return [TextRow(_selected is null ? "Reading services…" : "Service inventory unavailable for this observation")];
        if (inventory.Error is { } error) return [TextRow(error)];
        if (inventory.Warning is { } warning) lines.Add(warning);
        return RankedServiceRows(sample, inventory);
    }

    private Row[] RankedServiceRows(MonitorSample sample, LinuxServiceInventoryResult inventory)
    {
        var processes = sample.IsGap ? [] : sample.Processes.ToDictionary(process => process.Identity);
        var byParent = _serviceWorkers && !sample.IsGap ? sample.Processes.ToLookup(process => process.ParentProcessId) : null;
        var hostPids = byParent is null ? [] : inventory.Services
            .Where(service => service.MainProcess.HasValue).Select(service => service.MainProcess!.Value.ProcessId).ToHashSet();
        var services = inventory.Services.Where(service => LinuxServiceProcesses.MatchesStatus(service, _serviceStatus))
            .Select(service =>
            {
                var host = service.MainProcess is { } identity ? processes.GetValueOrDefault(identity) : null;
                var members = host is not null && byParent is not null
                    ? LinuxServiceProcesses.FindWorkers(host, byParent, hostPids) : [];
                var totals = members.Count > 1 ? LinuxServiceProcesses.IncludeWorkers(host!, members) : host;
                return (Service: service, Host: host, Totals: totals, Workers: members.Skip(1));
            })
            .Where(row => Matches(row.Service.Unit) || Matches(row.Service.Description) ||
                row.Workers.Any(worker => Matches(worker.Name, worker.ProcessId)));
        var ranked = _tabSorts[1] switch
        {
            1 => services.OrderBy(row => row.Service.Active, StringComparer.Ordinal),
            2 => services.OrderByDescending(row => row.Totals?.ObservedCpuPercent),
            3 => services.OrderByDescending(row => row.Totals?.WorkingSetBytes),
            4 => services.OrderByDescending(row => row.Totals?.IoBytesPerSecond),
            _ => services.OrderBy(row => row.Service.Unit, StringComparer.Ordinal)
        };
        return Limit(ranked.ThenBy(row => row.Service.Unit, StringComparer.Ordinal)).Select(row =>
        {
            var workers = row.Workers.ToArray();
            var details = new List<string>
            {
                row.Service.Unit, row.Service.Description,
                $"Load {row.Service.Load}   Active {row.Service.Active}   State {row.Service.Sub}",
                $"Enablement {row.Service.Enablement ?? "—"}",
                row.Host is { } host ? $"Verified main PID {host.ProcessId}" : "Verified main-process readings unavailable"
            };
            if (_serviceWorkers && row.Host is not null)
            {
                details.Add($"Observed workers: {workers.Length}");
                details.AddRange(workers.Select(worker => $"{worker.ProcessId}  {worker.Name}  " +
                    $"CPU {Percent(worker.ObservedCpuPercent)} · Resident {Bytes(worker.WorkingSetBytes)} · I/O {ByteRate(worker.IoBytesPerSecond)}"));
            }
            details.Add($"CPU {Percent(row.Totals?.ObservedCpuPercent)} · Resident {Bytes(row.Totals?.WorkingSetBytes)} · " +
                $"I/O {ByteRate(row.Totals?.IoBytesPerSecond)}");
            var name = workers.Length > 0 ? $"{row.Service.Unit} (+{workers.Length})" : row.Service.Unit;
            return new Row(TableLine(Columns[1], name, row.Service.Active, Percent(row.Totals?.ObservedCpuPercent),
                Bytes(row.Totals?.WorkingSetBytes), ByteRate(row.Totals?.IoBytesPerSecond)),
                details.ToArray(), Identity: row.Service.Unit);
        }).ToArray();
    }

    private Row[] ConnectionRows(Frame frame, List<string> lines)
    {
        var network = frame.Connections;
        var traffic = TcpTrafficSnapshot.For(network);
        // Live toggles take effect immediately. Held views use only their own recorded counters.
        if (frame.Sample.IsGap || (_selected is null && (!_monitoring.ProcessTraffic || traffic?.Epoch != _monitoring.TrafficEpoch)))
            traffic = null;
        var liveTrafficOff = _selected is null && !_monitoring.ProcessTraffic;
        var period = _trafficSeconds > 0 && traffic is { Available: true } ? TrafficPeriod(frame, traffic) : null;
        var periodStatus = FormatTrafficPeriod(period);
        lines.Add(StyleKeys($"|[R]| {periodStatus}", 0, _terminal.Width - 1));
        if (network is null || (!network.Available && !network.PartiallyAvailable && traffic?.Available != true))
        {
            if (liveTrafficOff) lines.Add(StyleKeys("TCP traffic is off · |B| enables", 0, _terminal.Width - 1));
            return [TextRow("Socket observations unavailable")];
        }

        var socketsAvailable = network.Available || network.PartiallyAvailable;
        var socketState = !socketsAvailable ? "endpoint coverage unavailable" :
            network.Incomplete || network.PartiallyAvailable ? "partial endpoint coverage" : "observed endpoints";
        lines.Add(socketsAvailable ? $"{network.Connections.Count} endpoints · {socketState}" : socketState);
        lines.Add(liveTrafficOff ? StyleKeys("TCP traffic is off · |B| enables", 0, _terminal.Width - 1) : traffic?.Available != true ? "TCP traffic unavailable" :
            $"TCP traffic: {traffic.ObservedSockets} sockets · {traffic.UnattributedSockets} unattributed" +
            (traffic.ScanIncomplete ? " · partial coverage" : ""));
        if (traffic?.Available != true) traffic = null;

        var apps = ConnectionApps(frame.Sample, network, traffic, period);
        return Limit(SortConnections(apps).ThenBy(app => app.Owner.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(app => app.Owner.Pid))
            .Select(app => ConnectionRow(app, socketState, socketsAvailable, periodStatus)).ToArray();
    }

    private string FormatTrafficPeriod(TcpTrafficPeriod? period)
    {
        var periodLabel = _trafficSeconds == 0 ? "Accounting run" : $"{_trafficSeconds / 60} min";
        return _trafficSeconds == 0 ? periodLabel : period is null ? $"{periodLabel} · unavailable" :
            $"{periodLabel} · {period.ObservedSeconds:0.0}/{_trafficSeconds}s observed" + (period.Incomplete ? " · partial" : "");
    }

    private IEnumerable<ConnectionApp> ConnectionApps(MonitorSample sample, NetworkConnectionsFrame network,
        TcpTrafficSnapshot? traffic, TcpTrafficPeriod? period)
    {
        var processes = sample.Processes.ToDictionary(process => process.Identity);
        ConnectionOwner Owner(ProcessLifetimeIdentity? identity, int pid)
        {
            var process = identity is { } lifetime ? processes.GetValueOrDefault(lifetime) : null;
            var path = process?.ImagePath;
            object key = !string.IsNullOrEmpty(path) ? path : identity is { } known ? known : pid;
            return new ConnectionOwner(key, process?.Name ?? $"PID {pid}", path, pid, identity);
        }

        var endpoints = network.Connections.Select(endpoint =>
            (Owner: Owner(endpoint.Identity, endpoint.ProcessId), Endpoint: (NetworkConnection?)endpoint));
        var trafficOwners = (traffic?.ByProcess.Keys ?? []).Select(identity =>
            (Owner: Owner(identity, identity.ProcessId), Endpoint: (NetworkConnection?)null));
        return endpoints.Concat(trafficOwners).GroupBy(entry => entry.Owner.Key).Select(group =>
        {
            var owners = group.Select(entry => entry.Owner).Distinct().OrderBy(owner => owner.Pid).ToArray();
            var sockets = group.Where(entry => entry.Endpoint is not null).Select(entry => entry.Endpoint!).ToArray();
            var owner = owners[0];
            // The collector's app-level counters include bytes from earlier lifetimes in this accounting epoch.
            var reading = !string.IsNullOrEmpty(owner.Path) ? traffic?.ByApp.GetValueOrDefault(owner.Path) :
                owner.Lifetime is { } lifetime ? traffic?.ByProcess.GetValueOrDefault(lifetime) : null;
            var totals = _trafficSeconds == 0
                ? reading is not null ? new TcpTrafficBytes(reading.SentBytes, reading.ReceivedBytes) : (TcpTrafficBytes?)null
                : !string.IsNullOrEmpty(owner.Path) ? period?.ForApp(owner.Path)
                    : owner.Lifetime is { } identity ? period?.ForProcess(identity) : null;
            return new ConnectionApp(owners, sockets, sockets.Count(socket => socket.Protocol == TransportProtocol.Tcp),
                reading, totals);
        }).Where(MatchesConnectionApp);
    }

    private bool MatchesConnectionApp(ConnectionApp app) =>
        MatchesApp(app.Owner.Path) &&
        (app.Owners.Any(owner => Matches(owner.Name, owner.Pid)) ||
         (_options.IncludeEndpoints && app.Endpoints.Any(endpoint =>
             Matches(endpoint.LocalEndpoint.ToString()) || Matches(endpoint.RemoteEndpoint?.ToString() ?? ""))));

    private IOrderedEnumerable<ConnectionApp> SortConnections(IEnumerable<ConnectionApp> apps) =>
        _tabSorts[WatchOptions.ConnectionsTab] switch
        {
            1 => apps.OrderBy(app => app.Owner.Name, StringComparer.OrdinalIgnoreCase),
            2 => apps.OrderByDescending(app => app.Tcp),
            WatchOptions.ReceiveRateSort => apps.OrderByDescending(app => app.Traffic?.ReceivedRate),
            4 => apps.OrderByDescending(app => app.Traffic?.SentRate),
            5 => apps.OrderByDescending(app => app.Totals?.Received),
            6 => apps.OrderByDescending(app => app.Totals?.Sent),
            7 => apps.OrderByDescending(app => app.Udp),
            _ => apps.OrderByDescending(app => app.Endpoints.Length)
        };

    private TcpTrafficPeriod TrafficPeriod(Frame frame, TcpTrafficSnapshot traffic)
    {
        var first = _frames.Peek();
        if (_trafficPeriod is { } cached && ReferenceEquals(cached.Anchor, frame) &&
            cached.Seconds == _trafficSeconds && ReferenceEquals(cached.First, first))
            return cached.Totals;

        var observations = _frames.Select(item => item.Sample.IsGap ? null : TcpTrafficSnapshot.For(item.Connections));
        var period = TcpTrafficPeriod.Query(observations, traffic, _trafficSeconds);
        _trafficPeriod = (frame, first, _trafficSeconds, period);
        return period;
    }

    private Row ConnectionRow(ConnectionApp app, string socketState, bool socketsAvailable, string periodStatus)
    {
        var receive = ByteRate(app.Traffic?.ReceivedRate);
        var send = ByteRate(app.Traffic?.SentRate);
        var received = Bytes(app.Totals?.Received);
        var sent = Bytes(app.Totals?.Sent);
        var count = Count(socketsAvailable ? app.Endpoints.Length : null);
        var tcp = Count(socketsAvailable ? app.Tcp : null);
        var udp = Count(socketsAvailable ? app.Udp : null);
        var details = new List<string>
        {
            app.Owner.Name,
            $"Observed endpoints: {count} · TCP {tcp} · UDP {udp} · {socketState}",
            $"Receive {receive} · Send {send}",
            $"{periodStatus} · Received {received} · Sent {sent}"
        };
        if (!_options.IncludeEndpoints)
            details.Add("Addresses hidden · start with --include-endpoints to display them");
        foreach (var endpoint in app.Endpoints)
        {
            var state = endpoint.State?.ToString() ?? "—";
            var addresses = _options.IncludeEndpoints ? $"  {endpoint.LocalEndpoint} → {endpoint.RemoteEndpoint?.ToString() ?? "—"}" : "";
            details.Add($"PID {endpoint.ProcessId}  {endpoint.Protocol}  {state}{addresses}");
        }
        return new Row(TableLine(Columns[WatchOptions.ConnectionsTab], app.Owner.Name, tcp, udp, receive, send,
            received, sent, count), details.ToArray(), Identity: app.Owner.Key);
    }

    private Row[] UsageRows(MonitorSample sample, List<string> lines)
    {
        var usage = _usage;
        if (_selected is not { } anchor) lines.Add($"Terminal session since {_usage.Since.ToLocalTime():T}");
        else
        {
            var period = UsageSeconds[_usagePeriod];
            var first = _frames.Peek();
            if (_historicalUsage is not { } cached || !ReferenceEquals(cached.Anchor, anchor) ||
                !ReferenceEquals(cached.First, first) || cached.Seconds != period)
            {
                var start = sample.Timestamp.AddSeconds(-period);
                var ledger = new UsageLedger(start, ProcessIdentityPolicy.ExactPaths);
                double observedSeconds = 0;
                foreach (var frame in _frames)
                {
                    var point = frame.Sample;
                    if (point.MonotonicTimestamp <= sample.MonotonicTimestamp && point.Timestamp > start)
                    {
                        ledger.Add(point);
                        observedSeconds += point.IntervalSeconds;
                    }
                }
                cached = (anchor, first, period, ledger, observedSeconds);
                _historicalUsage = cached;
            }
            usage = cached.Ledger;
            lines.Add(StyleKeys($"History · {cached.ObservedSeconds:F0}/{period}s observed · |U| changes period", 0, _terminal.Width - 1));
        }
        var apps = usage.Apps;
        var busyTicks = usage.MachineBusyTicks;
        var observedGpuSeconds = apps.Sum(app => app.GpuSeconds ?? 0);
        var matching = apps.Where(app => MatchesApp(app.ImagePath) && (Matches(app.Name) || Matches(app.ImagePath)));
        var sorted = _tabSorts[3] switch
        {
            1 => matching.OrderByDescending(app => app.IoBytes),
            2 => matching.OrderByDescending(app => app.GpuSeconds),
            3 => matching.OrderBy(app => app.Name, StringComparer.OrdinalIgnoreCase),
            4 => matching.OrderByDescending(app => app.Lifetimes),
            5 => matching.OrderByDescending(app => app.LastActive?.Timestamp),
            _ => matching.OrderByDescending(app => app.CpuTicks)
        };
        return Limit(sorted).Select(app =>
        {
            var cpu = TimeSpan.FromTicks(app.CpuTicks).ToString("g", CultureInfo.InvariantCulture);
            var disk = Bytes(app.IoBytes);
            var gpu = app.GpuSeconds is { } seconds ? $"{seconds:0.##} s" : "—";
            var cpuShare = Percent(busyTicks > 0 ? 100d * app.CpuTicks / busyTicks : null);
            var gpuShare = Percent(observedGpuSeconds > 0 ? 100 * app.GpuSeconds / observedGpuSeconds : null);
            var lifetimes = _selected is null ? $"{app.Lifetimes} ({app.Running})" : Count(app.Lifetimes);
            var lastActive = app.LastActive?.Timestamp.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "—";
            return new Row(TableLine(Columns[3], app.Name, cpu, cpuShare, disk, gpu, lifetimes, lastActive, gpuShare),
                [app.Name, $"CPU time {cpu} · CPU share {cpuShare} · Disk I/O {disk}", $"GPU time {gpu} · GPU share {gpuShare}",
                    $"Process lifetimes {lifetimes} · Last active {lastActive}"], Identity: app.Key);
        }).ToArray();
    }

    private Row[] HardwareRows(MonitorSample sample)
    {
        var r = sample.Resources;
        string[] lines =
        [
            $"CPU       {_processor ?? "Unavailable"}",
            $"Logical   {sample.LogicalProcessorPercents?.Count}",
            $"Memory    {Bytes(r.TotalMemoryBytes)}",
            $"GPU       {r.GpuName}   VRAM {Bytes(r.GpuMemoryTotalBytes)}",
            $"Disk 1    {r.DiskName}   capacity {Bytes(r.DiskTotalBytes)}   available {Bytes(r.DiskFreeBytes)}",
            $"Disk 2    {r.SecondaryDiskName}   capacity {Bytes(r.SecondaryDiskTotalBytes)}   available {Bytes(r.SecondaryDiskFreeBytes)}",
            $"Network   {r.NetworkName}   link {r.LinkBitsPerSecond / 1_000_000d:G4} Mbps"
        ];
        return lines.Where(line => Matches(line)).Select(TextRow).ToArray();
    }

    private bool MatchesApp(string? executable) =>
        !_appsOnly[_tab] || (executable is not null && DesktopApplications.Contains(executable));

    private bool Matches(string name, int? pid = null) =>
        string.IsNullOrEmpty(_filters[_tab]) || name.Contains(_filters[_tab], StringComparison.OrdinalIgnoreCase) ||
        (pid is { } id && id.ToString(CultureInfo.InvariantCulture).Contains(_filters[_tab], StringComparison.Ordinal));

    private IEnumerable<T> Limit<T>(IEnumerable<T> items) => _top == 0 ? items : items.Take(_top);
    private static Row TextRow(string text) => new(text, [text]);

    private static string Count(long? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "—";
    private static string ByteRate(double? value) => value is null ? "—" : Bytes(value) + "/s";

    private static string Percent(double? value) =>
        value is { } percent ? percent.ToString("F1", CultureInfo.InvariantCulture) + "%" : "—";

    private static string Bytes(double? value) =>
        value is { } bytes ? bytes >= 1_048_576 ? $"{bytes / 1_048_576:F1} MiB" :
            bytes >= 1024 ? $"{bytes / 1024:F1} KiB" : $"{bytes:F0} B" : "—";

    private static string Clean(string text, int width) =>
        string.Concat(text.Take(width).Select(character => char.IsControl(character) ? ' ' : character));
}
