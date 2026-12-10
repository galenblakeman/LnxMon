using System.Globalization;
using MonCore.Linux;
using MonCore.Monitoring;

internal sealed class TerminalDashboard
{
    private sealed record Frame(MonitorSample Sample, NetworkConnectionsFrame? Connections);
    private static readonly string[] Tabs = ["Processes", "Services", "Connections", "Usage", "Hardware"];
    private static readonly string[] Sorts = ["cpu", "memory", "io", "gpu", "threads"];
    private readonly object _gate = new();
    private readonly Queue<Frame> _frames = new();
    private readonly UsageLedger _usage = new(DateTimeOffset.UtcNow, ProcessIdentityPolicy.ExactPaths);
    private readonly string? _processor = LinuxHardwareInventory.ReadProcessorModel();
    private Frame? _selected;
    private int _tab;
    private int _sort;
    private int _offset;
    private bool _userServices;
    private Task<LinuxServiceInventoryResult>? _services;

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var collector = Task.Run(() => LinuxLiveReports.ObserveAsync(Record, stop.Token, connections: true));
        Console.Write("\u001b[?1049h\u001b[?25l");
        try
        {
            while (!stop.IsCancellationRequested && !collector.IsCompleted)
            {
                while (Console.KeyAvailable)
                {
                    if (!HandleKey(Console.ReadKey(intercept: true), stop.Token)) return;
                }
                Draw();
                await Task.Delay(150, stop.Token);
            }
            await collector;
        }
        finally
        {
            stop.Cancel();
            Console.Write("\u001b[?25h\u001b[?1049l");
            await collector;
            if (_services is not null)
            {
                try { await _services; }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }
    }

    private void Record(MonitorSample sample, NetworkConnectionsFrame? connections)
    {
        lock (_gate)
        {
            _frames.Enqueue(new(sample, connections));
            while (_frames.Count > 120)
            {
                if (ReferenceEquals(_selected, _frames.Peek())) _selected = null;
                _frames.Dequeue();
            }
            _usage.Add(sample);
        }
    }

    private bool HandleKey(ConsoleKeyInfo input, CancellationToken token)
    {
        var key = input.KeyChar switch { '[' => ConsoleKey.LeftArrow, ']' => ConsoleKey.RightArrow, _ => input.Key };
        switch (key)
        {
            case ConsoleKey.Q or ConsoleKey.Escape:
                return false;
            case ConsoleKey.Tab:
                SelectTab((_tab + 1) % Tabs.Length, token);
                break;
            case >= ConsoleKey.D1 and <= ConsoleKey.D5:
                SelectTab(key - ConsoleKey.D1, token);
                break;
            case ConsoleKey.S:
                _sort = (_sort + 1) % Sorts.Length;
                _offset = 0;
                break;
            case ConsoleKey.R when _tab == 1 && _services is not { IsCompleted: false }:
                _services = LinuxServiceInventory.ReadAsync(_userServices, token);
                break;
            case ConsoleKey.U when _tab == 1 && _services is not { IsCompleted: false }:
                _userServices = !_userServices;
                _offset = 0;
                _services = LinuxServiceInventory.ReadAsync(_userServices, token);
                break;
            case ConsoleKey.DownArrow:
                _offset = Math.Min(10_000, _offset + 1);
                break;
            case ConsoleKey.UpArrow:
                _offset = Math.Max(0, _offset - 1);
                break;
            case ConsoleKey.LeftArrow:
                Move(-1);
                break;
            case ConsoleKey.RightArrow:
                Move(1);
                break;
            case ConsoleKey.Spacebar:
                lock (_gate) _selected = null;
                break;
        }
        return true;
    }

    private void Move(int direction)
    {
        lock (_gate)
        {
            var frames = _frames.ToArray();
            if (frames.Length == 0) return;
            var index = _selected is null ? frames.Length - 1 : Array.IndexOf(frames, _selected);
            _selected = frames[Math.Clamp(index + direction, 0, frames.Length - 1)];
            _offset = 0;
        }
    }

    private void SelectTab(int tab, CancellationToken token)
    {
        _tab = tab;
        _offset = 0;
        if (tab == 1) _services ??= LinuxServiceInventory.ReadAsync(_userServices, token);
    }

    private void Draw()
    {
        var height = Math.Max(8, Console.WindowHeight);
        var width = Math.Max(12, Console.WindowWidth);
        var lines = new List<string> { "LnxMon   " + string.Join("   ", Tabs.Select((name, index) =>
            index == _tab ? $"[{index + 1} {name}]" : $"{index + 1} {name}")) };
        string footer;
        lock (_gate)
        {
            var frame = _selected ?? _frames.LastOrDefault();
            if (frame is null) lines.Add("Waiting for samples…");
            else
            {
                var sample = frame.Sample;
                var resources = sample.Resources;
                lines.Add($"{(_selected is null ? "Live" : "History")} {sample.Timestamp.ToLocalTime():T}  " +
                    $"CPU {Percent(sample.TotalCpuPercent)}  MEM {Percent(resources.MemoryPercent)}  " +
                    $"D1 {Percent(resources.DiskActivePercent)}  D2 {Percent(resources.SecondaryDiskActivePercent)}  " +
                    $"GPU {Percent(resources.GpuPercent)}  RX {Bytes(resources.ReceiveBytesPerSecond)}/s  " +
                    $"TX {Bytes(resources.SendBytesPerSecond)}/s");
                lines.Add("");
                var rows = _tab switch
                {
                    0 => ProcessRows(sample, lines),
                    1 => ServiceRows(lines),
                    2 => ConnectionRows(frame, lines),
                    3 => UsageRows(lines),
                    _ => HardwareRows(sample)
                };
                var available = Math.Max(1, height - lines.Count - 2);
                _offset = Math.Min(_offset, Math.Max(0, rows.Length - available));
                lines.AddRange(rows.Skip(_offset).Take(available));
            }
            var tabKeys = _tab switch
            {
                0 => "   S sort",
                1 => "   U manager   R refresh",
                _ => ""
            };
            footer = "Tab switch   ↑↓ scroll   ←→ history   Space live   Q quit" + tabKeys;
        }

        while (lines.Count < height - 2) lines.Add("");
        lines.Add(footer);
        Console.Write("\u001b[H" + string.Join("\n", lines.Take(height - 1).Select(line =>
            Clean(line, width - 1) + "\u001b[K")) + "\u001b[J");
    }

    private string[] ProcessRows(MonitorSample sample, List<string> lines)
    {
        lines.Add($"{sample.Processes.Count} observed · {sample.UnavailableProcesses} unavailable · sort {Sorts[_sort]}");
        lines.Add("     PID       CPU      Resident          I/O       GPU  Name");
        return LinuxLiveReports.Processes(sample, Sorts[_sort], sample.Processes.Count).Select(process =>
            $"{process.Pid,8} {Percent(process.CpuPercent),9} {Bytes(process.ResidentBytes),13} " +
            $"{(Bytes(process.IoBytesPerSecond) + "/s"),12} {Percent(process.GpuPercent),9}  {process.Name}").ToArray();
    }

    private string[] ServiceRows(List<string> lines)
    {
        lines.Add(_userServices ? "Current-user systemd manager · current inventory" : "System systemd manager · current inventory");
        if (_services is not { IsCompletedSuccessfully: true }) return ["Reading services…"];
        var inventory = _services.Result;
        if (inventory.Error is { } error) return [error];
        if (inventory.Warning is { } warning) lines.Add(warning);
        return inventory.Services.Select(row => $"{row.Active,-13} {row.Sub,-15} {row.Unit}").ToArray();
    }

    private static string[] ConnectionRows(Frame frame, List<string> lines)
    {
        var network = frame.Connections;
        if (network is null || !network.Available && !network.PartiallyAvailable) return ["Socket observations unavailable"];
        lines.Add($"{network.Connections.Count} endpoints · " +
            (network.Incomplete || network.PartiallyAvailable ? "partial coverage" : "observed sockets"));
        return network.Connections.Select(row => $"{row.ProcessId,8} {row.Protocol,-5} " +
            $"{row.LocalEndpoint,-30} {row.RemoteEndpoint}").ToArray();
    }

    private string[] UsageRows(List<string> lines)
    {
        lines.Add($"Terminal session since {_usage.Since.ToLocalTime():T}");
        lines.Add("    CPU time        Disk I/O  Name");
        return _usage.Apps.OrderByDescending(app => app.CpuTicks).Select(app =>
            $"{TimeSpan.FromTicks(app.CpuTicks),12:g} {Bytes(app.IoBytes),15}  {app.Name}").ToArray();
    }

    private string[] HardwareRows(MonitorSample sample)
    {
        var r = sample.Resources;
        return
        [
            $"CPU       {_processor ?? "Unavailable"}",
            $"Logical   {sample.LogicalProcessorPercents?.Count}",
            $"Memory    {Bytes(r.TotalMemoryBytes)}",
            $"GPU       {r.GpuName}   VRAM {Bytes(r.GpuMemoryTotalBytes)}",
            $"Disk 1    {r.DiskName}   capacity {Bytes(r.DiskTotalBytes)}   available {Bytes(r.DiskFreeBytes)}",
            $"Disk 2    {r.SecondaryDiskName}   capacity {Bytes(r.SecondaryDiskTotalBytes)}   available {Bytes(r.SecondaryDiskFreeBytes)}",
            $"Network   {r.NetworkName}   link {r.LinkBitsPerSecond / 1_000_000d:G4} Mbps"
        ];
    }

    private static string Percent(double? value) =>
        value is { } percent ? percent.ToString("F1", CultureInfo.InvariantCulture) + "%" : "—";

    private static string Bytes(double? value) =>
        value is { } bytes ? bytes >= 1_048_576 ? $"{bytes / 1_048_576:F1} MiB" :
            bytes >= 1024 ? $"{bytes / 1024:F1} KiB" : $"{bytes:F0} B" : "—";

    private static string Clean(string text, int width) =>
        string.Concat(text.Take(width).Select(character => char.IsControl(character) ? ' ' : character));
}
