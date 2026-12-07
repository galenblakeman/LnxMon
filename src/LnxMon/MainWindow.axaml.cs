using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MonCore.Linux;
using MonCore.Monitoring;

namespace LnxMon;

public partial class MainWindow : Window
{
    private readonly CancellationTokenSource _stopping = new();
    private MonitorSession? _session;
    private MonitorSample? _current;
    private long? _selectedMoment;
    private bool _updatingHistory;
    private StartupInventoryResult? _startupInventory;
    private bool _startupLoading;
    private LinuxServiceInventoryResult? _servicesInventory;
    private bool _servicesLoading;
    private string? _primaryDiskId;
    private string? _secondaryDiskId;
    private string? _networkInterfaceId;
    private bool _updatingDevices;

    public MainWindow()
    {
        InitializeComponent();
        SortBox.ItemsSource = new[] { "CPU", "Memory", "Disk I/O", "Name" };
        SortBox.SelectedIndex = 0;
        ExportKindBox.ItemsSource = new[] { "Resources", "Processes", "Usage", "Connections" };
        ExportKindBox.SelectedIndex = 0;
        ExportButton.Click += async (_, _) => await ExportAsync();
        ReturnLiveButton.Click += (_, _) => ReturnToLive();
        HistoryList.SelectionChanged += (_, _) => SelectHistory();
        SearchBox.TextChanged += (_, _) => ShowProcesses();
        ConnectionsSearchBox.TextChanged += (_, _) => ShowConnections();
        StartupSearchBox.TextChanged += (_, _) => ShowStartup();
        StartupRefreshButton.Click += async (_, _) => await RefreshStartupAsync();
        ServicesSearchBox.TextChanged += (_, _) => ShowServices();
        ServicesRefreshButton.Click += async (_, _) => await RefreshServicesAsync();
        PrimaryDiskBox.SelectionChanged += (_, _) => DeviceSelectionChanged();
        SecondaryDiskBox.SelectionChanged += (_, _) => DeviceSelectionChanged();
        NetworkInterfaceBox.SelectionChanged += (_, _) => DeviceSelectionChanged();
        RefreshDevicesButton.Click += (_, _) => RefreshDevices();
        SortBox.SelectionChanged += (_, _) => ShowProcesses();
        Opened += async (_, _) =>
        {
            RefreshDevices();
            StartMonitoring();
            await Task.WhenAll(RefreshStartupAsync(), RefreshServicesAsync());
        };
        Closed += (_, _) =>
        {
            _stopping.Cancel();
            _session?.Close();
            _stopping.Dispose();
        };
    }

    private void StartMonitoring()
    {
        if (!OperatingSystem.IsLinux())
        {
            StatusText.Text = "Linux measurements require a Linux desktop. This Windows build verifies compilation only.";
            return;
        }

        _session = new MonitorSession(() => new LinuxFrameSource(), () => new SamplingOptions(
                PrimaryDrive: Volatile.Read(ref _primaryDiskId),
                SecondaryDrive: Volatile.Read(ref _secondaryDiskId),
                NetworkInterfaceId: Volatile.Read(ref _networkInterfaceId)),
            action => Dispatcher.UIThread.Post(action), identityPolicy: ProcessIdentityPolicy.ExactPaths,
            retainUsageHistory: true, retainConnectionProcessSamples: false);
        _session.Recorded += ShowLatest;
        _ = _session.Run(_stopping.Token);
    }

    private void ShowLatest()
    {
        if (_session?.LatestFull is not { } sample)
        {
            StatusText.Text = _session?.Error is { } initialError ? $"Sampling unavailable: {initialError}" : "Waiting for Linux measurements";
            return;
        }
        if (_selectedMoment is null) _current = sample;
        var resources = sample.Resources;
        StatusText.Text = $"{sample.Timestamp:HH:mm:ss} · {sample.Processes.Count} processes" +
                          (_session.Error is { } error ? $" · partial: {error}" :
                              sample.IsGap ? " · waiting for a complete interval" : "");
        CpuText.Text = Percent(sample.TotalCpuPercent);
        CpuBar.Value = sample.TotalCpuPercent ?? 0;
        var memoryPercent = resources.MemoryPercent;
        MemoryText.Text = memoryPercent is null ? "—" : $"{memoryPercent:0}% · {Size(resources.UsedMemoryBytes)}";
        MemoryBar.Value = memoryPercent ?? 0;
        DiskText.Text = Percent(resources.DiskActivePercent);
        DiskBar.Value = resources.DiskActivePercent ?? 0;
        NetworkText.Text = resources.NetworkName.Length == 0 ? "—" :
            $"{resources.NetworkName}  ↓ {Rate(resources.ReceiveBytesPerSecond)}  ↑ {Rate(resources.SendBytesPerSecond)}";
        DiskRateText.Text = resources.DiskName.Length == 0 ? "—" :
            $"{resources.DiskName}  read {Rate(resources.DiskReadBytesPerSecond)}  write {Rate(resources.DiskWriteBytesPerSecond)}";
        SecondaryDiskRateText.Text = resources.SecondaryDiskName.Length == 0 ? "Disk 2 —" :
            $"{resources.SecondaryDiskName}  read {Rate(resources.SecondaryDiskReadBytesPerSecond)}  " +
            $"write {Rate(resources.SecondaryDiskWriteBytesPerSecond)}  active {Percent(resources.SecondaryDiskActivePercent)}";
        ShowProcesses();
        ShowConnections();
        ShowHistory();
        ShowUsage();
    }

    private void RefreshDevices()
    {
        if (!OperatingSystem.IsLinux()) return;
        _updatingDevices = true;
        try
        {
            SetDeviceChoices(PrimaryDiskBox, "/sys/block", IsDiskDevice);
            SetDeviceChoices(SecondaryDiskBox, "/sys/block", IsDiskDevice);
            SetDeviceChoices(NetworkInterfaceBox, "/sys/class/net", name => name != "lo");
        }
        finally { _updatingDevices = false; }
        DeviceSelectionChanged();
    }

    private static void SetDeviceChoices(ComboBox box, string directory, Func<string, bool> include)
    {
        var selected = box.SelectedItem as string ?? "Automatic";
        string[] names;
        try { names = Directory.EnumerateDirectories(directory).Select(Path.GetFileName).OfType<string>()
            .Where(include).Order(StringComparer.Ordinal).ToArray(); }
        catch (IOException) { names = []; }
        catch (UnauthorizedAccessException) { names = []; }
        var choices = new[] { "Automatic" }.Concat(names).ToList();
        if (!choices.Contains(selected, StringComparer.Ordinal)) choices.Add(selected);
        box.ItemsSource = choices;
        box.SelectedItem = selected;
    }

    private static bool IsDiskDevice(string name) =>
        !name.StartsWith("loop", StringComparison.Ordinal) &&
        !name.StartsWith("ram", StringComparison.Ordinal) &&
        !name.StartsWith("zram", StringComparison.Ordinal);

    private void DeviceSelectionChanged()
    {
        if (_updatingDevices) return;
        static string? Selection(ComboBox box) => box.SelectedItem is string { Length: > 0 } name &&
            name != "Automatic" ? name : null;
        Volatile.Write(ref _primaryDiskId, Selection(PrimaryDiskBox));
        Volatile.Write(ref _secondaryDiskId, Selection(SecondaryDiskBox));
        Volatile.Write(ref _networkInterfaceId, Selection(NetworkInterfaceBox));
    }

    private void ShowHistory()
    {
        if (_session is null || _selectedMoment is not null) return;
        var samples = _session.History.Samples;
        HistoryChart.Samples = samples.TakeLast(120).ToArray();
        _updatingHistory = true;
        HistoryList.ItemsSource = samples.Reverse().Select(s => new HistoryRow(s)).ToArray();
        _updatingHistory = false;
        HistoryStatusText.Text = $"{samples.Count} retained observations · select a moment to inspect its processes";
    }

    private void SelectHistory()
    {
        if (_updatingHistory || HistoryList.SelectedItem is not HistoryRow row) return;
        _selectedMoment = row.Sample.MonotonicTimestamp;
        _current = row.Sample;
        ProcessMomentText.Text = $"Retained processes at {row.Sample.Timestamp:HH:mm:ss}";
        HistoryStatusText.Text = $"Inspecting {row.Sample.Timestamp:HH:mm:ss}; live recording continues";
        ReturnLiveButton.IsEnabled = true;
        ShowProcesses();
        ShowConnections();
    }

    private void ReturnToLive()
    {
        _selectedMoment = null;
        _current = _session?.LatestFull;
        ProcessMomentText.Text = "Live processes";
        ReturnLiveButton.IsEnabled = false;
        ShowProcesses();
        ShowConnections();
        ShowHistory();
    }

    private void ShowConnections()
    {
        if (_session is null) return;
        var capture = _selectedMoment is null ? _session.Connections.Latest :
            _current is { } moment ? _session.Connections.Find(moment) : null;
        if (capture?.Connections is not { } frame)
        {
            ConnectionsStatusText.Text = "No endpoint observation for this moment";
            ConnectionsList.ItemsSource = Array.Empty<string>();
            return;
        }
        if (!frame.Available)
        {
            ConnectionsStatusText.Text = "Connection tables unavailable";
            ConnectionsList.ItemsSource = Array.Empty<string>();
            return;
        }
        var owners = capture.Owners.GroupBy(p => p.Identity).ToDictionary(group => group.Key, group => group.First());
        var query = ConnectionsSearchBox.Text?.Trim();
        var rows = frame.Connections.Select(connection =>
        {
            var name = connection.Identity is { } identity && owners.TryGetValue(identity, out var process)
                ? process.Name : $"PID {connection.ProcessId}";
            var destination = connection.RemoteEndpoint?.ToString() ?? "—";
            var state = connection.State?.ToString() ?? "";
            return $"{name,-24}  {connection.Protocol,-3}  {connection.LocalEndpoint,-23} → {destination,-23} {state}";
        });
        if (!string.IsNullOrEmpty(query)) rows = rows.Where(row => row.Contains(query, StringComparison.OrdinalIgnoreCase));
        ConnectionsList.ItemsSource = rows.Take(200).ToArray();
        ConnectionsStatusText.Text = $"{frame.Connections.Count} owned endpoints" +
            (frame.PartiallyAvailable ? $" · partial ({frame.UnavailableSockets} unmatched sockets, {frame.UnavailableProcesses} unreadable processes" +
                                        (frame.LimitReached ? ", scan limit reached" : "") + ")" : "");
    }

    private void ShowUsage()
    {
        if (_session is null) return;
        UsageStatusText.Text = $"Since {_session.Usage.Since:t} · CPU time and disk I/O from observed intervals";
        UsageList.ItemsSource = _session.Usage.Apps.OrderByDescending(a => a.CpuTicks).Take(50)
            .Select(a => $"{a.Name,-28}  CPU {TimeSpan.FromTicks(a.CpuTicks),14:g}  " +
                         $"I/O {Size((ulong)Math.Max(0, a.IoBytes)),10}  Running {a.Running}").ToArray();
    }

    private async Task RefreshStartupAsync()
    {
        if (_startupLoading) return;
        if (!OperatingSystem.IsLinux())
        {
            StartupStatusText.Text = "Linux desktop startup inventory requires Linux";
            return;
        }
        _startupLoading = true;
        StartupRefreshButton.IsEnabled = false;
        StartupStatusText.Text = "Reading XDG autostart entries…";
        try
        {
            var result = await Task.Run(() => LinuxStartupInventory.Scan(StartupEnvironment.Current()));
            if (_stopping.IsCancellationRequested) return;
            _startupInventory = result;
            ShowStartup();
        }
        finally
        {
            _startupLoading = false;
            StartupRefreshButton.IsEnabled = true;
        }
    }

    private void ShowStartup()
    {
        if (_startupInventory is not { } inventory) return;
        var query = StartupSearchBox.Text?.Trim();
        IEnumerable<StartupEntry> entries = inventory.Entries;
        if (!string.IsNullOrEmpty(query)) entries = entries.Where(entry =>
            entry.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            entry.Command.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            entry.FileName.Contains(query, StringComparison.OrdinalIgnoreCase));
        StartupList.ItemsSource = entries.Take(200).Select(entry =>
            $"{entry.Name,-28}  {entry.State,-8}  {entry.Scope,-6}  {entry.Reason}  {entry.Command}").ToArray();
        StartupStatusText.Text = $"{inventory.Entries.Count} effective XDG entries · " +
            $"{inventory.Entries.Count(entry => entry.State == StartupState.Enabled)} enabled" +
            (inventory.Complete ? "" : $" · partial ({inventory.UnreadableFiles} unreadable files or directory limits)");
    }

    private async Task RefreshServicesAsync()
    {
        if (_servicesLoading) return;
        _servicesLoading = true;
        ServicesRefreshButton.IsEnabled = false;
        ServicesStatusText.Text = "Reading systemd services…";
        try
        {
            var result = await LinuxServiceInventory.ReadAsync(_stopping.Token);
            if (_stopping.IsCancellationRequested) return;
            _servicesInventory = result;
            ShowServices();
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        finally
        {
            _servicesLoading = false;
            ServicesRefreshButton.IsEnabled = true;
        }
    }

    private void ShowServices()
    {
        if (_servicesInventory is not { } inventory) return;
        if (!inventory.Available)
        {
            ServicesStatusText.Text = inventory.Error;
            ServicesList.ItemsSource = Array.Empty<string>();
            return;
        }
        var query = ServicesSearchBox.Text?.Trim();
        IEnumerable<LinuxService> services = inventory.Services;
        if (!string.IsNullOrEmpty(query)) services = services.Where(service =>
            service.Unit.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            service.Description.Contains(query, StringComparison.OrdinalIgnoreCase));
        ServicesList.ItemsSource = services.Take(200).Select(service =>
            $"{service.Unit,-38}  {service.Active,-12}  {service.Enablement ?? "—",-14}  {service.Description}").ToArray();
        ServicesStatusText.Text = $"{inventory.Services.Count} service units · " +
            $"{inventory.Services.Count(service => service.Active == "active")} active · " +
            $"{inventory.Services.Count(service => service.Active == "failed")} failed" +
            (inventory.Warning is null ? "" : $" · partial: {inventory.Warning}");
    }

    private async Task ExportAsync()
    {
        if (_session is null) return;
        var kind = ExportKindBox.SelectedIndex switch
        {
            1 => CsvExportKind.ProcessSamples,
            2 => CsvExportKind.UsageTotals,
            3 => CsvExportKind.Connections,
            _ => CsvExportKind.ResourceHistory
        };
        var samples = _session.History.Samples.ToArray();
        var connections = _session.Connections.Captures.ToArray();
        var apps = _session.Usage.Apps.ToArray();
        var since = _session.Usage.Since;
        var busy = _session.Usage.MachineBusyTicks;
        var unattributed = _session.Usage.NotAttributedCpuTicks;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export LnxMon CSV",
            SuggestedFileName = $"LnxMon-{kind}-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            DefaultExtension = "csv",
            FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }]
        });
        if (file is null) return;
        var path = file.TryGetLocalPath();
        if (path is null) { StatusText.Text = "Choose a local file for export."; return; }
        try
        {
            await Task.Run(() => CsvExport.Write(path, kind, samples, apps, since, busy, unattributed,
                connections: connections));
            StatusText.Text = $"Exported {kind} to {path}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = $"Export failed: {ex.Message}";
        }
    }

    private void ShowProcesses()
    {
        if (_current is not { } sample) return;
        IEnumerable<ProcessUsage> rows = sample.Processes;
        var query = SearchBox.Text?.Trim();
        if (!string.IsNullOrEmpty(query))
            rows = rows.Where(p => p.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                   p.ProcessId.ToString().Contains(query, StringComparison.Ordinal));
        rows = SortBox.SelectedIndex switch
        {
            1 => rows.OrderByDescending(p => p.WorkingSetBytes),
            2 => rows.OrderByDescending(p => p.IoBytesPerSecond),
            3 => rows.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
            _ => rows.OrderByDescending(p => p.ObservedCpuPercent)
        };
        ProcessList.ItemsSource = rows.Take(50).Select(p =>
            $"{p.Name,-28}  PID {p.ProcessId,-7}  CPU {Percent(p.ObservedCpuPercent),6}  " +
            $"RAM {Size(p.WorkingSetBytes),9}  I/O {Rate(p.IoBytesPerSecond),10}").ToArray();
    }

    private static string Percent(double? value) => value is null ? "—" : $"{value:0.#}%";
    private static string Rate(double? value) => value is null ? "—" : $"{Size((ulong)Math.Max(0, value.Value))}/s";
    private static string Size(ulong? bytes)
    {
        if (bytes is null) return "—";
        double value = bytes.Value;
        var unit = 0;
        while (value >= 1024 && unit < 4) { value /= 1024; unit++; }
        return $"{value:0.#} {new[] { "B", "KiB", "MiB", "GiB", "TiB" }[unit]}";
    }

    private sealed record HistoryRow(MonitorSample Sample)
    {
        public override string ToString() =>
            $"{Sample.Timestamp:HH:mm:ss}  CPU {Percent(Sample.TotalCpuPercent),6}  " +
            $"RAM {Size(Sample.Resources.UsedMemoryBytes),10}  " +
            $"Disk {Percent(Sample.Resources.DiskActivePercent),6}  " +
            $"Network ↓ {Rate(Sample.Resources.ReceiveBytesPerSecond),10}";
    }
}
