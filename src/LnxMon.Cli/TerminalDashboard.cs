using System.Diagnostics;
using System.Globalization;
using MonCore.Linux;
using MonCore.Monitoring;

internal sealed class TerminalDashboard
{
    private sealed record Frame(MonitorSample Sample, NetworkConnectionsFrame? Connections)
    {
        public int Entries => Sample.Processes.Count + (Connections?.Connections.Count ?? 0) +
            (TcpTrafficSnapshot.For(Connections)?.ByProcess.Count ?? 0);
    }

    private sealed record Row(string Line, string[] Details, ProcessUsage? Process = null);

    private const int MaxFrames = 1800;
    private const int MaxEntries = 500_000;
    private static readonly string[] Tabs = WatchOptions.Views;
    private static readonly string[] Sorts = WatchOptions.Sorts;
    // Shortcut order follows WinMon where the view exposes the same measurements.
    // Keep the saved sort indexes stable.
    private static readonly int[][] SortKeys =
    [
        [0, 1, 3, 2, 4, 5], [2, 3, 4, 0, 1], [0, 1, 2],
        [0, 1, 2, 3], [], [0, 1, 2, 3]
    ];
    private static readonly int[] Limits = [0, 5, 10, 15, 20, 50];
    private static readonly int[] UsageSeconds = [60, 300, 1800];
    private readonly WatchOptions _options;
    private readonly ResourcePanels _panels;
    private readonly object _gate = new();
    private readonly Queue<Frame> _frames = new();
    private readonly UsageLedger _usage = new(DateTimeOffset.UtcNow, ProcessIdentityPolicy.ExactPaths);
    private readonly ProcessPins _pins = new(ProcessIdentityPolicy.ExactPaths);
    private readonly string _bootId = LinuxUsageArchiveStore.ReadBootId();
    private readonly string? _processor = LinuxHardwareInventory.ReadProcessorModel();
    private readonly string[] _filters;
    private readonly int[] _tabSorts = new int[Tabs.Length];
    private static readonly string[][] OtherSorts =
    [
        [], ["name", "state", "cpu", "memory", "io"], ["pid", "name", "protocol"],
        ["cpu time", "disk I/O", "GPU time", "name"], [], ["receive", "send", "received", "sent"]
    ];
    private readonly List<(DateTimeOffset At, bool User, LinuxServiceInventoryResult Data)> _serviceHistory = [];
    private Frame? _selected;
    private bool _expired;
    private int _entries;
    private long _frameVersion;
    private int _tab;
    private int _sort;
    private int _top;
    private int _offset;
    private int _cursor;
    private int _horizontal;
    private int _usagePeriod = 1;
    private bool _group;
    private bool _pinnedOnly;
    private bool _editing;
    private bool _help;
    private string _query = "";
    private Row? _visibleRow;
    private Row? _detail;
    private LinuxMonitoringOptions _monitoring;
    private bool _userServices;
    private Task<LinuxServiceInventoryResult>? _services;
    private bool _serviceRequestUser;

    public TerminalDashboard(WatchOptions options)
    {
        _options = options;
        _panels = new(options.Color, options.Ascii);
        var saved = options.Preferences;
        _tab = saved.Tab;
        _sort = saved.Sort;
        _top = saved.Top;
        _group = saved.Group;
        _pinnedOnly = saved.PinnedOnly;
        _filters = saved.Filters ?? new string[Tabs.Length];
        for (var i = 1; i < Tabs.Length; i++)
            if (saved.TabSorts is { } sorts && i < sorts.Length && OtherSorts[i].Length > 0)
                _tabSorts[i] = Math.Clamp(sorts[i], 0, OtherSorts[i].Length - 1);
        _monitoring = new(HardwareSensors: options.Sensors, ProcessTraffic: options.Traffic);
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
        Console.Write("\u001b[?1049h\u001b[?25l");
        try
        {
            var state = (-1L, -1, -1, -1);
            while (!stop.IsCancellationRequested && !collector.IsCompleted)
            {
                var handledKey = false;
                while (Console.KeyAvailable)
                {
                    if (!HandleKey(Console.ReadKey(intercept: true), stop.Token)) return;
                    handledKey = true;
                }
                await UpdateServicesAsync(stop.Token);
                if (writer is not null) await writer.CheckpointAsync();
                var current = (Volatile.Read(ref _frameVersion), Console.WindowWidth, Console.WindowHeight, _serviceHistory.Count);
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
            Console.Write("\u001b[?25h\u001b[?1049l");
            try
            {
                await collector;
                if (_services is not null) await _services;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            if (writer is not null) await writer.CheckpointAsync(force: true);
            _options.Save(new(_tab, _sort, _top, _group, _pinnedOnly, _bootId, _pins.Snapshot(), _filters, _tabSorts));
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
            if (input.Key == ConsoleKey.Enter) { _filters[_tab] = _query; ResetSelection(); _editing = false; }
            else if (input.Key == ConsoleKey.Escape) _editing = false;
            else if (input.Key == ConsoleKey.Backspace && _query.Length > 0) _query = _query[..^1];
            else if (!char.IsControl(input.KeyChar) && _query.Length < 128) _query += input.KeyChar;
            return true;
        }

        if (input.Key == ConsoleKey.Q) return false;
        if (_detail is not null || _help)
        {
            if (input.Key is ConsoleKey.Escape or ConsoleKey.Enter || input.KeyChar == '?')
            { _detail = null; _help = false; }
            return true;
        }

        if (input.KeyChar == '/') { _query = _filters[_tab] ?? ""; _editing = true; return true; }
        if (input.KeyChar == '?') { _help = true; return true; }
        if (input.KeyChar is '[' or ']')
        {
            Move(input.KeyChar == '[' ? -1 : 1);
            return true;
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
            case >= ConsoleKey.F1 and <= ConsoleKey.F6:
                SwitchTab(key - ConsoleKey.F1);
                break;
            case ConsoleKey.S:
                if (_tab == 0) _sort = (_sort + 1) % Sorts.Length;
                else if (OtherSorts[_tab].Length > 0) _tabSorts[_tab] = (_tabSorts[_tab] + 1) % OtherSorts[_tab].Length;
                ResetSelection();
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
            case ConsoleKey.B:
                Volatile.Write(ref _monitoring, _monitoring with
                { ProcessTraffic = !_monitoring.ProcessTraffic, TrafficEpoch = _monitoring.TrafficEpoch + 1 });
                break;
            case ConsoleKey.R when _tab == 1:
                StartServiceQuery(token);
                break;
            case ConsoleKey.U when _tab == 1:
                _userServices = !_userServices;
                StartServiceQuery(token);
                ResetSelection();
                break;
            case ConsoleKey.U when _tab == 3:
                _usagePeriod = (_usagePeriod + 1) % UsageSeconds.Length;
                break;
            case ConsoleKey.DownArrow: _cursor = Math.Min(500_000, _cursor + 1); break;
            case ConsoleKey.UpArrow: _cursor = Math.Max(0, _cursor - 1); break;
            case ConsoleKey.PageDown: _cursor = Math.Min(500_000, _cursor + Math.Max(1, Console.WindowHeight - 10)); break;
            case ConsoleKey.PageUp: _cursor = Math.Max(0, _cursor - Math.Max(1, Console.WindowHeight - 10)); break;
            case ConsoleKey.Home: _cursor = 0; break;
            case ConsoleKey.End: _cursor = 500_000; break;
            case ConsoleKey.LeftArrow when input.Modifiers.HasFlag(ConsoleModifiers.Alt): Move(-60); break;
            case ConsoleKey.RightArrow when input.Modifiers.HasFlag(ConsoleModifiers.Alt): Move(60); break;
            case ConsoleKey.LeftArrow or ConsoleKey.H: _horizontal = Math.Max(0, _horizontal - 12); break;
            case ConsoleKey.RightArrow or ConsoleKey.L: _horizontal = Math.Min(512, _horizontal + 12); break;
            case ConsoleKey.Enter when _visibleRow is not null: _detail = _visibleRow; break;
            case ConsoleKey.Spacebar:
                lock (_gate)
                {
                    _selected = _selected is null && !_expired ? _frames.LastOrDefault() : null;
                    _expired = false;
                }
                break;
        }
        return true;
    }

    private void SelectSort(int index)
    {
        var keys = SortKeys[_tab];
        if (index >= keys.Length) return;
        if (_tab == 0) _sort = keys[index];
        else _tabSorts[_tab] = keys[index];
        ResetSelection();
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
        ResetSelection();
    }

    private void SwitchTab(int tab)
    {
        _tab = tab;
        _horizontal = 0;
        ResetSelection();
    }

    private void ResetSelection()
    {
        _cursor = _offset = 0;
        _visibleRow = null;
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
        _services = LinuxServiceInventory.ReadAsync(_userServices, token);
    }

    private void Draw()
    {
        var height = Console.WindowHeight;
        var width = Console.WindowWidth;
        if (width < 48 || height < 13)
        {
            Console.Write("\u001b[H" + Clean("Resize terminal to 48 x 13 cells", Math.Max(1, width - 1)) + "\u001b[J");
            return;
        }
        var title = "LnxMon   " + string.Join("   ", Tabs.Select((name, index) =>
            index == _tab ? $"[F{index + 1} {name}]" : $"F{index + 1} {name}"));
        if (title.Length >= width)
            title = $"LnxMon   [{_tab + 1} {Tabs[_tab]}]   Tab / F1–F6 views";
        var lines = new List<string> { _panels.Style(title, "1;36") };
        if (_detail is not null || _help)
        {
            string[] content = _detail?.Details ??
            [
                "F1–F6 / Tab: views   1–6: select sort   S: cycle sort",
                "Up/Down / PgUp/PgDn: select  Enter: details",
                "Left/Right: pan   [ ]: history   Alt+Left/Right: jump 60",
                "Space: pause/live   Q: quit   Esc: close or clear filter",
                "/: search · T: Top · G: group · P: pin · N: pinned only",
                "Services: U manager · R refresh   Usage: U period   B: toggle TCP traffic"
            ];
            lines.AddRange(content.Select(line => Clean(line, width - 1)));
            Render(lines, height, width, "Enter or Esc to close · Q quit");
            return;
        }

        lock (_gate)
        {
            var frame = _expired ? null : _selected ?? _frames.LastOrDefault();
            if (frame is null)
            {
                _visibleRow = null;
                lines.Add(_expired ? "Selected observation was evicted. Press Space for Live." : "Waiting for samples…");
            }
            else
            {
                var sample = frame.Sample;
                var status = (_selected is not null ? "History" : sample.IsGap ? "Live · warming up" : "Live") +
                    $" {sample.Timestamp.ToLocalTime():T}";
                lines.Add(_panels.Style(status, _selected is not null || sample.IsGap ? "33" : "32"));
                lines.AddRange(_panels.Draw(sample, _frames.Select(point => point.Sample).ToArray(), width - 1, height));
                lines.Add(_editing ? $"/{_query}_" : string.IsNullOrEmpty(_filters[_tab]) ? "" : $"Filter: {_filters[_tab]}");
                var sortKeys = SortKeys[_tab];
                var names = _tab == 0 ? Sorts : OtherSorts[_tab];
                var currentSort = _tab == 0 ? _sort : _tabSorts[_tab];
                if (sortKeys.Length > 0)
                    lines.Add(string.Join("  ", sortKeys.Select((sort, index) =>
                        sort == currentSort ? $"[{index + 1} {names[sort]}]" : $"{index + 1} {names[sort]}")));
                var rows = _tab switch
                {
                    0 => ProcessRows(sample, lines),
                    1 => ServiceRows(sample, lines),
                    2 => ConnectionRows(frame, lines),
                    3 => UsageRows(sample, lines),
                    4 => HardwareRows(sample),
                    _ => TrafficRows(frame, lines)
                };
                AddRows(lines, rows, height, width);
            }
        }

        Render(lines, height, width, _editing ? "Enter apply · Esc cancel" : "Tab views   / filter   ? keys   Space pause/live   Q quit");
    }

    private void AddRows(List<string> lines, Row[] rows, int height, int width)
    {
        if (rows.Length == 0) { lines.Add("No matching observations"); _visibleRow = null; return; }
        var available = Math.Max(1, height - lines.Count - 2);
        _cursor = Math.Min(_cursor, rows.Length - 1);
        _offset = Math.Clamp(_offset, Math.Max(0, _cursor - available + 1), _cursor);
        _visibleRow = rows[_cursor];
        for (var i = _offset; i < Math.Min(rows.Length, _offset + available); i++)
        {
            var row = rows[i].Line;
            var body = row.Length > _horizontal ? row[_horizontal..] : "";
            var text = Clean((i == _cursor ? "> " : "  ") + body, width - 1);
            lines.Add(i == _cursor ? _panels.Style(text, "1;44") : text);
        }
    }

    private void Render(List<string> lines, int height, int width, string footer)
    {
        if (lines.Count > height - 2) lines.RemoveRange(height - 2, lines.Count - height + 2);
        while (lines.Count < height - 2) lines.Add("");
        lines.Add(_panels.Style(Clean(footer, width - 1), "36"));
        Console.Write("\u001b[H" + string.Join("\n", lines.Select(line =>
            (line.StartsWith("\u001b[", StringComparison.Ordinal) ? line : Clean(line, width - 1)) + "\u001b[K")) + "\u001b[J");
    }

    private Row[] ProcessRows(MonitorSample sample, List<string> lines)
    {
        lines.Add($"{sample.Processes.Count} observed · {sample.UnavailableProcesses} unavailable · sort {Sorts[_sort]} · " +
            $"{(_group ? "grouped" : "individual")} · Top {(_top == 0 ? "All" : _top)}{(_pinnedOnly ? " · pinned only" : "")}");
        lines.Add("      PID       CPU      Resident          I/O       GPU  Name");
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
        var pinned = _pins.Resolve(sample, sorted, _group, _selected is not null)
            .Select(item => item.Usage).Where(process => Matches(process.Name, process.ProcessId));
        var unpinned = _pinnedOnly ? [] : sorted.Where(process => !_pins.Contains(process, _group) &&
            Matches(process.Name, process.ProcessId)).Take(_top == 0 ? int.MaxValue : _top);
        return pinned.Concat(unpinned).Select(process =>
        {
            var reading = LinuxLiveReports.Process(process);
            var pin = _pins.Contains(process, _group) ? "*" : " ";
            return new Row($"{pin}{reading.Pid,8} {Percent(reading.CpuPercent),9} {Bytes(reading.ResidentBytes),13} " +
                $"{(Bytes(reading.IoBytesPerSecond) + "/s"),12} {Percent(reading.GpuPercent),9}  {reading.Name}" +
                (process.MemberCount > 1 ? $" ({process.MemberCount})" : ""),
                [
                    reading.Name, $"PID {reading.Pid}   Start token {reading.StartToken}   {reading.Domain}",
                    $"CPU {Percent(reading.CpuPercent)}   Resident {Bytes(reading.ResidentBytes)}   I/O {Bytes(reading.IoBytesPerSecond)}/s",
                    $"GPU {Percent(reading.GpuPercent)}   Threads {reading.ThreadCount?.ToString() ?? "—"}",
                    process.MemberIds is { Count: > 0 } ? "Member PIDs: " + string.Join(", ", process.MemberIds.Take(40)) : ""
                ], process);
        }).ToArray();
    }

    private Row[] ServiceRows(MonitorSample sample, List<string> lines)
    {
        lines.Add(_userServices ? "Current-user systemd manager" : "System systemd manager");
        var at = _selected is null ? DateTimeOffset.UtcNow : sample.Timestamp;
        var item = _serviceHistory.LastOrDefault(row => row.User == _userServices && row.At <= at);
        if (item.Data is not { } inventory || (_selected is not null && at - item.At > TimeSpan.FromSeconds(15)))
            return [TextRow(_selected is null ? "Reading services…" : "Service inventory unavailable for this observation")];
        if (inventory.Error is { } error) return [TextRow(error)];
        if (inventory.Warning is { } warning) lines.Add(Clean(warning, int.MaxValue));
        var processes = sample.Processes.ToDictionary(process => process.Identity);
        var services = inventory.Services.Where(row => Matches(row.Unit) || Matches(row.Description))
            .Select(row => (Service: row, Process: row.MainProcess is { } identity ? processes.GetValueOrDefault(identity) : null));
        var ranked = _tabSorts[1] switch
        {
            1 => services.OrderBy(row => row.Service.Active, StringComparer.Ordinal),
            2 => services.OrderByDescending(row => row.Process?.ObservedCpuPercent),
            3 => services.OrderByDescending(row => row.Process?.WorkingSetBytes),
            4 => services.OrderByDescending(row => row.Process?.IoBytesPerSecond),
            _ => services.OrderBy(row => row.Service.Unit, StringComparer.Ordinal)
        };
        lines.Add($"Main-process readings · sort {OtherSorts[1][_tabSorts[1]]}");
        return Limit(ranked.ThenBy(row => row.Service.Unit, StringComparer.Ordinal))
            .Select(row => new Row($"{row.Service.Active,-11} {Percent(row.Process?.ObservedCpuPercent),7} " +
                $"{Bytes(row.Process?.WorkingSetBytes),12}  {row.Service.Unit}",
                [row.Service.Unit, row.Service.Description,
                    $"Load {row.Service.Load}   Active {row.Service.Active}   State {row.Service.Sub}",
                    $"Enablement {row.Service.Enablement ?? "—"}",
                    row.Process is { } process ? $"Verified PID {process.ProcessId} · I/O {Bytes(process.IoBytesPerSecond)}/s" :
                        "Verified main-process readings unavailable"])).ToArray();
    }

    private Row[] ConnectionRows(Frame frame, List<string> lines)
    {
        var network = frame.Connections;
        if (network is null || !network.Available && !network.PartiallyAvailable) return [TextRow("Socket observations unavailable")];
        lines.Add($"{network.Connections.Count} endpoints · " +
            (network.Incomplete || network.PartiallyAvailable ? "partial coverage" : "observed sockets"));
        if (!_options.IncludeEndpoints) lines.Add("Addresses hidden · start with --include-endpoints to display them");
        var names = frame.Sample.Processes.ToDictionary(process => process.ProcessId, process => process.Name);
        var rows = network.Connections.Where(row => Matches(names.GetValueOrDefault(row.ProcessId) ?? "", row.ProcessId) ||
            (_options.IncludeEndpoints && (Matches(row.LocalEndpoint?.ToString() ?? "") || Matches(row.RemoteEndpoint?.ToString() ?? ""))));
        var sorted = _tabSorts[2] switch
        {
            1 => rows.OrderBy(row => names.GetValueOrDefault(row.ProcessId), StringComparer.OrdinalIgnoreCase),
            2 => rows.OrderBy(row => row.Protocol),
            _ => rows.OrderBy(row => row.ProcessId)
        };
        return Limit(sorted).Select(row => TextRow($"{row.ProcessId,8} {row.Protocol,-5} {names.GetValueOrDefault(row.ProcessId) ?? "—"}  " +
                (_options.IncludeEndpoints ? $"{row.LocalEndpoint,-28} {row.RemoteEndpoint}" : row.State?.ToString()))).ToArray();
    }

    private Row[] TrafficRows(Frame frame, List<string> lines)
    {
        if (!_monitoring.ProcessTraffic && _selected is null) return [TextRow("TCP traffic is off. Press B to start observing.")];
        var traffic = TcpTrafficSnapshot.For(frame.Connections);
        if (traffic is null || !traffic.Available) return [TextRow("TCP traffic readings are unavailable for this observation")];
        lines.Add($"{traffic.ObservedSockets} TCP sockets · {traffic.UnattributedSockets} unattributed · " +
            (traffic.ScanIncomplete ? "partial coverage" : "observed traffic"));
        lines.Add("     PID       RX/s       TX/s    Received        Sent  Name");
        var names = frame.Sample.Processes.ToDictionary(process => process.Identity, process => process.Name);
        var rows = traffic.ByProcess.Where(row => Matches(names.GetValueOrDefault(row.Key) ?? "", row.Key.ProcessId))
            .OrderByDescending(row => _tabSorts[5] switch
            {
                1 => row.Value.SentRate,
                2 => row.Value.ReceivedBytes,
                3 => row.Value.SentBytes,
                _ => row.Value.ReceivedRate
            });
        return Limit(rows).Select(row => TextRow($"{row.Key.ProcessId,8} {Bytes(row.Value.ReceivedRate),10} {Bytes(row.Value.SentRate),10} " +
                $"{Bytes(row.Value.ReceivedBytes),11} {Bytes(row.Value.SentBytes),11}  {names.GetValueOrDefault(row.Key)}")).ToArray();
    }

    private Row[] UsageRows(MonitorSample sample, List<string> lines)
    {
        var usage = _usage;
        if (_selected is null) lines.Add($"Terminal session since {_usage.Since.ToLocalTime():T}");
        else
        {
            var period = UsageSeconds[_usagePeriod];
            var start = sample.Timestamp.AddSeconds(-period);
            usage = new UsageLedger(start, ProcessIdentityPolicy.ExactPaths);
            var points = _frames.Select(frame => frame.Sample).Where(point => point.MonotonicTimestamp <= sample.MonotonicTimestamp &&
                point.Timestamp > start).ToArray();
            foreach (var point in points) usage.Add(point);
            lines.Add($"History · {points.Sum(point => point.IntervalSeconds):F0}/{period}s observed · U changes period");
        }
        lines.Add("    CPU time        Disk I/O  Name");
        var matching = usage.Apps.Where(app => Matches(app.Name));
        var sorted = _tabSorts[3] switch
        {
            1 => matching.OrderByDescending(app => app.IoBytes),
            2 => matching.OrderByDescending(app => app.GpuSeconds),
            3 => matching.OrderBy(app => app.Name, StringComparer.OrdinalIgnoreCase),
            _ => matching.OrderByDescending(app => app.CpuTicks)
        };
        return Limit(sorted).Select(app => TextRow($"{TimeSpan.FromTicks(app.CpuTicks),12:g} {Bytes(app.IoBytes),15}  {app.Name}")).ToArray();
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

    private bool Matches(string name, int? pid = null) =>
        string.IsNullOrEmpty(_filters[_tab]) || name.Contains(_filters[_tab], StringComparison.OrdinalIgnoreCase) ||
        (pid is { } id && id.ToString(CultureInfo.InvariantCulture).Contains(_filters[_tab], StringComparison.Ordinal));

    private IEnumerable<T> Limit<T>(IEnumerable<T> items) => _top == 0 ? items : items.Take(_top);
    private static Row TextRow(string text) => new(text, [text]);

    private static string Percent(double? value) =>
        value is { } percent ? percent.ToString("F1", CultureInfo.InvariantCulture) + "%" : "—";

    private static string Bytes(double? value) =>
        value is { } bytes ? bytes >= 1_048_576 ? $"{bytes / 1_048_576:F1} MiB" :
            bytes >= 1024 ? $"{bytes / 1024:F1} KiB" : $"{bytes:F0} B" : "—";

    private static string Clean(string text, int width) =>
        string.Concat(text.Take(width).Select(character => char.IsControl(character) ? ' ' : character));
}
