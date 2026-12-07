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
    private IncidentRecording? _openedIncident;
    private string? _openedIncidentName;
    private string? _historyNotice;
    private DateTimeOffset _historyNoticeUntil;
    private StartupInventoryResult? _startupInventory;
    private bool _startupLoading;
    private LinuxServiceInventoryResult? _servicesInventory;
    private bool _servicesLoading;
    private string? _primaryDiskId;
    private string? _secondaryDiskId;
    private string? _networkInterfaceId;
    private bool _updatingDevices;
    private readonly ProcessPins _pins = new(ProcessIdentityPolicy.ExactPaths);
    private ProcessSelection _processSelection = new(ProcessIdentityPolicy.ExactPaths);
    private Func<ProcessUsage, bool>? _retainProcesses;
    private bool _updatingProcesses;
    private LinuxUsageArchiveStore? _usageStore;
    private UsageArchive? _usageArchive;
    private Task _usageSaveTask = Task.CompletedTask;
    private DateTimeOffset _lastUsageSave = DateTimeOffset.UtcNow;
    private string? _usageArchiveError;
    private LinuxLiveHistoryStore? _liveHistoryStore;
    private Task _historySaveTask = Task.CompletedTask;
    private long _lastHistorySave = Environment.TickCount64;
    private bool _usageClosing;
    private bool _closingAfterUsageSave;

    public MainWindow()
    {
        InitializeComponent();
        InitializeTrends();
        InitializeAutomaticCapture();
        SortBox.ItemsSource = new[] { "CPU", "Memory", "Disk I/O", "Name" };
        SortBox.SelectedIndex = 0;
        ExportKindBox.ItemsSource = new[] { "Resources", "Processes", "Usage", "Connections" };
        ExportKindBox.SelectedIndex = 0;
        UsagePeriodBox.ItemsSource = new[] { "Session", "Today", "Last 7 days" };
        UsagePeriodBox.SelectedIndex = 0;
        UsagePeriodBox.SelectionChanged += (_, _) => ShowUsage();
        IncidentMetricBox.ItemsSource = new[] { "CPU", "Memory", "Disk 1", "Disk 2", "Network" };
        IncidentMetricBox.SelectedIndex = 0;
        SaveIncidentButton.Click += async (_, _) => await SaveIncidentAsync();
        OpenIncidentButton.Click += async (_, _) => await OpenIncidentAsync();
        ExportButton.Click += async (_, _) => await ExportAsync();
        ReturnLiveButton.Click += (_, _) => ReturnToLive();
        HistoryList.SelectionChanged += (_, _) => SelectHistory();
        SearchBox.TextChanged += (_, _) => ShowProcesses();
        ProcessList.SelectionChanged += (_, _) => SelectProcess();
        GroupProcessesBox.IsCheckedChanged += (_, _) =>
        {
            _processSelection = new ProcessSelection(ProcessIdentityPolicy.ExactPaths);
            UpdateProcessRetention();
            ShowProcesses();
        };
        PinProcessButton.Click += (_, _) => ToggleProcessPin();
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
            if (OperatingSystem.IsLinux()) await LoadUsageArchiveAsync();
            if (_stopping.IsCancellationRequested) return;
            var recovered = OperatingSystem.IsLinux() ? await LoadLiveHistoryAsync() : [];
            if (OperatingSystem.IsLinux() && !_stopping.IsCancellationRequested) await LoadTrendsAsync();
            if (_stopping.IsCancellationRequested) return;
            StartMonitoring(recovered);
            await Task.WhenAll(RefreshStartupAsync(), RefreshServicesAsync());
        };
        Closing += async (_, e) =>
        {
            if (_closingAfterUsageSave || _session is null) return;
            e.Cancel = true;
            if (_usageClosing) return;
            _usageClosing = true;
            _stopping.Cancel();
            _session?.Close();
            await Task.WhenAll(SaveUsageArchiveAsync(), SaveLiveHistoryAsync(), SaveTrendsAsync(), _automaticSave);
            _closingAfterUsageSave = true;
            Close();
        };
        Closed += (_, _) =>
        {
            _stopping.Cancel();
            _session?.Close();
            _stopping.Dispose();
        };
    }

    private void StartMonitoring(IReadOnlyList<MonitorSample> recovered)
    {
        if (!OperatingSystem.IsLinux())
        {
            StatusText.Text = "Linux measurements require a Linux desktop. This Windows build verifies compilation only.";
            return;
        }

        _session = new MonitorSession(() => new LinuxFrameSource(), () => new SamplingOptions(
                PrimaryDrive: Volatile.Read(ref _primaryDiskId),
                SecondaryDrive: Volatile.Read(ref _secondaryDiskId),
                Retain: Volatile.Read(ref _retainProcesses),
                NetworkInterfaceId: Volatile.Read(ref _networkInterfaceId)),
            action => Dispatcher.UIThread.Post(action), identityPolicy: ProcessIdentityPolicy.ExactPaths,
            retainUsageHistory: true, retainConnectionProcessSamples: false);
        foreach (var sample in recovered) _session.Record(sample);
        ShowHistory();
        _session.Recorded += ShowLatest;
        _session.LiveSampleRecorded += RecordUsage;
        _session.LiveSampleRecorded += CheckpointLiveHistory;
        _session.LiveSampleRecorded += RecordTrends;
        _session.LiveSampleRecorded += ObserveAutomaticCapture;
        _ = _session.Run(_stopping.Token);
    }

    private async Task<MonitorSample[]> LoadLiveHistoryAsync()
    {
        _liveHistoryStore = new LinuxLiveHistoryStore();
        try
        {
            return await _liveHistoryStore.LoadAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                                   System.Text.Json.JsonException or OverflowException or ArgumentException)
        {
            ShowHistoryNotice($"Live history could not be recovered: {ex.Message}");
            return [];
        }
    }

    private void CheckpointLiveHistory(MonitorSample sample)
    {
        if (Environment.TickCount64 - _lastHistorySave < 30_000 || !_historySaveTask.IsCompleted) return;
        _lastHistorySave = Environment.TickCount64;
        _ = SaveLiveHistoryAsync();
    }

    private async Task SaveLiveHistoryAsync()
    {
        if (_session is null || _liveHistoryStore is null || !_session.HasLiveSample) return;
        var recording = LinuxIncidentRecording.Capture(_session, null, CaptureMetric.Cpu);
        await _historySaveTask;
        _historySaveTask = WriteLiveHistoryAsync(_liveHistoryStore, recording);
        await _historySaveTask;
    }

    private async Task WriteLiveHistoryAsync(LinuxLiveHistoryStore store, IncidentRecording recording)
    {
        try
        {
            await store.SaveAsync(recording);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ShowHistoryNotice($"Live history could not be saved: {ex.Message}");
        }
    }

    private async Task LoadUsageArchiveAsync()
    {
        _usageStore = new LinuxUsageArchiveStore();
        try
        {
            _usageArchive = await _usageStore.LoadAsync(_stopping.Token);
            _lastUsageSave = DateTimeOffset.UtcNow;
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                                   System.Text.Json.JsonException or TimeZoneNotFoundException or InvalidTimeZoneException or
                                   ArgumentException)
        {
            _usageArchiveError = $"Daily usage archive unavailable: {ex.Message}";
            UsageStatusText.Text = _usageArchiveError;
        }
    }

    private void RecordUsage(MonitorSample sample)
    {
        if (_usageArchive is null) return;
        _usageArchive.Add(sample);
        if (DateTimeOffset.UtcNow - _lastUsageSave < TimeSpan.FromMinutes(1) || !_usageSaveTask.IsCompleted) return;
        _lastUsageSave = DateTimeOffset.UtcNow;
        _ = SaveUsageArchiveAsync();
    }

    private async Task SaveUsageArchiveAsync()
    {
        if (_usageArchive is null || _usageStore is null) return;
        var state = _usageArchive.Export();
        try
        {
            await _usageSaveTask;
            _usageSaveTask = _usageStore.SaveAsync(state);
            await _usageSaveTask;
            _usageArchiveError = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _usageSaveTask = Task.CompletedTask;
            _usageArchiveError = $"Daily usage could not be saved: {ex.Message}";
            UsageStatusText.Text = _usageArchiveError;
        }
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
        if (_session is null || _selectedMoment is not null || _openedIncident is not null) return;
        var samples = _session.History.Samples;
        HistoryChart.Samples = samples.TakeLast(120).ToArray();
        _updatingHistory = true;
        HistoryList.ItemsSource = samples.Reverse().Select(s => new HistoryRow(s)).ToArray();
        _updatingHistory = false;
        HistoryStatusText.Text = _historyNotice is { } notice && DateTimeOffset.UtcNow < _historyNoticeUntil
            ? notice : $"{samples.Count} retained · select a moment";
    }

    private void ShowHistoryNotice(string message)
    {
        _historyNotice = message;
        _historyNoticeUntil = DateTimeOffset.UtcNow.AddSeconds(8);
        HistoryStatusText.Text = message;
    }

    private void SelectHistory()
    {
        if (_updatingHistory || HistoryList.SelectedItem is not HistoryRow row) return;
        _selectedMoment = row.Sample.MonotonicTimestamp;
        _current = row.Sample;
        ProcessMomentText.Text = $"{(_openedIncident is null ? "Retained" : "Incident")} processes at {row.Sample.Timestamp:HH:mm:ss}";
        HistoryStatusText.Text = _openedIncident is null
            ? $"Inspecting {row.Sample.Timestamp:HH:mm:ss}; live recording continues"
            : $"{_openedIncidentName} · {row.Sample.Timestamp:yyyy-MM-dd HH:mm:ss} · saved incident";
        ReturnLiveButton.IsEnabled = true;
        ShowProcesses();
        ShowConnections();
    }

    private void ReturnToLive()
    {
        _openedIncident = null;
        _openedIncidentName = null;
        _selectedMoment = null;
        _current = _session?.LatestFull;
        ProcessMomentText.Text = "Live processes";
        ReturnLiveButton.IsEnabled = false;
        ShowProcesses();
        ShowConnections();
        ShowHistory();
    }

    private CaptureMetric SelectedIncidentMetric() => IncidentMetricBox.SelectedIndex switch
    {
        1 => CaptureMetric.Memory,
        2 => CaptureMetric.PrimaryDisk,
        3 => CaptureMetric.SecondaryDisk,
        4 => CaptureMetric.Network,
        _ => CaptureMetric.Cpu
    };

    private async Task SaveIncidentAsync()
    {
        if (_session is null) return;
        IncidentRecording recording;
        try
        {
            if (_openedIncident is { } opened)
            {
                var selected = HistoryList.SelectedItem is HistoryRow row
                    ? Array.FindIndex(opened.Observations, item => SampleKey.Of(item.Sample) == SampleKey.Of(row.Sample))
                    : opened.SelectedIndex;
                recording = opened with
                {
                    SelectedIndex = selected,
                    Metric = SelectedIncidentMetric(),
                    Trigger = selected == opened.SelectedIndex ? opened.Trigger : null
                };
            }
            else recording = LinuxIncidentRecording.Capture(_session, _selectedMoment is null ? null : _current,
                SelectedIncidentMetric());
        }
        catch (InvalidOperationException ex)
        {
            ShowHistoryNotice(ex.Message);
            return;
        }

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save LnxMon incident",
            SuggestedFileName = $"LnxMon-Incident-{DateTime.Now:yyyyMMdd-HHmmss}.lnxincident",
            DefaultExtension = "lnxincident",
            FileTypeChoices = [new FilePickerFileType("LnxMon incident") { Patterns = ["*.lnxincident"] }]
        });
        if (file is null) return;
        var path = file.TryGetLocalPath();
        if (path is null) { ShowHistoryNotice("Choose a local file for the incident."); return; }
        try
        {
            await Task.Run(() => recording.Save(path));
            ShowHistoryNotice($"Saved {recording.Observations.Length} observations to {Path.GetFileName(path)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                                   System.Text.Json.JsonException)
        {
            ShowHistoryNotice($"Incident save failed: {ex.Message}");
        }
    }

    private async Task OpenIncidentAsync()
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open LnxMon incident",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("LnxMon incident") { Patterns = ["*.lnxincident"] }]
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (path is not null) await OpenIncidentFileAsync(path);
    }

    private async Task OpenIncidentFileAsync(string path)
    {
        try
        {
            var recording = await Task.Run(() => IncidentRecording.Load(path));
            if (recording.Observations.Length == 0)
            {
                ShowHistoryNotice("This incident has no observations.");
                return;
            }
            _openedIncident = recording;
            _openedIncidentName = Path.GetFileName(path);
            IncidentMetricBox.SelectedIndex = recording.Metric switch
            {
                CaptureMetric.Memory => 1,
                CaptureMetric.PrimaryDisk => 2,
                CaptureMetric.SecondaryDisk => 3,
                CaptureMetric.Network => 4,
                _ => 0
            };
            var samples = recording.Observations.Select(o => o.Sample).ToArray();
            var rows = samples.Reverse().Select(s => new HistoryRow(s)).ToArray();
            HistoryChart.Samples = samples;
            _updatingHistory = true;
            HistoryList.ItemsSource = rows;
            HistoryList.SelectedItem = rows[samples.Length - 1 - recording.SelectedIndex];
            _updatingHistory = false;
            SelectHistory();
            if (recording.Trigger is { } trigger)
                AutomaticStatusText.Text = $"Saved trigger: {trigger.Metric} {trigger.Value:0.##} · limit {trigger.Threshold:0.##} · {trigger.HoldSeconds} samples";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                                   System.Text.Json.JsonException or OverflowException)
        {
            ShowHistoryNotice($"Incident open failed: {ex.Message}");
        }
    }

    private void ShowConnections()
    {
        if (_session is null) return;
        if (_openedIncident is not null)
        {
            ConnectionsStatusText.Text = "Connection endpoints are not stored in this incident";
            ConnectionsList.ItemsSource = Array.Empty<string>();
            return;
        }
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
        IReadOnlyList<AppUsage> apps;
        if (UsagePeriodBox.SelectedIndex == 0)
        {
            apps = _session.Usage.Apps;
            UsageStatusText.Text = $"Session since {_session.Usage.Since:t} · observed CPU time and disk I/O";
        }
        else if (_usageArchive is { } archive)
        {
            var today = archive.CalendarDate(DateTimeOffset.Now);
            var first = UsagePeriodBox.SelectedIndex == 1 ? today : today.AddDays(-6);
            var (period, observedSeconds) = archive.Query(first, today);
            apps = period.Apps;
            UsageStatusText.Text = $"{(UsagePeriodBox.SelectedIndex == 1 ? "Today" : "Last 7 days")} · " +
                $"{TimeSpan.FromSeconds(Math.Floor(observedSeconds)):g} observed · missing time is excluded";
        }
        else
        {
            apps = [];
            UsageStatusText.Text = _usageArchiveError ?? "Daily usage archive unavailable";
        }
        if (_usageArchiveError is not null && _usageArchive is not null)
            UsageStatusText.Text += $" · {_usageArchiveError}";
        UsageList.ItemsSource = apps.OrderByDescending(a => a.CpuTicks).Take(50)
            .Select(a => $"{a.Name,-28}  CPU {TimeSpan.FromTicks(a.CpuTicks),14:g}  " +
                         $"I/O {Size((ulong)Math.Max(0, a.IoBytes)),10}" +
                         (UsagePeriodBox.SelectedIndex == 0 ? $"  Running {a.Running}" : "")).ToArray();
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
        if (_openedIncident is not null && kind is CsvExportKind.UsageTotals or CsvExportKind.Connections)
        {
            StatusText.Text = "This incident contains resource and process samples only; choose one of those CSV types.";
            return;
        }
        var samples = _openedIncident is { } incident
            ? incident.Observations.Select(observation => observation.Sample).ToArray()
            : _session.History.Samples.ToArray();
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
        var grouped = GroupProcessesBox.IsChecked == true;
        var sort = SortBox.SelectedIndex switch
        {
            1 => ProcessSort.Memory,
            2 => ProcessSort.Io,
            _ => ProcessSort.Cpu
        };
        IReadOnlyList<MonitorSample> history = _openedIncident is { } incident
            ? incident.Observations.Select(o => o.Sample).ToArray() : _session?.History.Samples ?? [];
        var window = history.Where(s => sample.MonotonicTimestamp > 0
                ? s.MonotonicTimestamp <= sample.MonotonicTimestamp : s.Timestamp <= sample.Timestamp)
            .TakeLast(6).ToList();
        if (window.Count > 0 && window[^1].MonotonicTimestamp == sample.MonotonicTimestamp) window[^1] = sample;
        else window.Add(sample);
        var ranked = ProcessRanking.Rank(window, sort: sort, grouped: grouped, includeInactive: true,
            identityPolicy: ProcessIdentityPolicy.ExactPaths).Processes;
        var current = grouped
            ? sample.Processes.Select(p => ProcessRanking.GroupKey(p, ProcessIdentityPolicy.ExactPaths))
                .ToHashSet(StringComparer.Ordinal)
            : null;
        IEnumerable<ProcessUsage> rows = ranked.Count == 0 ? FallbackProcesses(sample, grouped) : ranked.Where(p =>
            grouped ? current!.Contains(ProcessRanking.GroupKey(p, ProcessIdentityPolicy.ExactPaths)) :
                sample.Processes.Any(live => live.Identity == p.Identity));
        var activeRows = rows.ToArray();
        var pinned = _pins.Resolve(sample, activeRows, grouped, _selectedMoment is not null);
        var display = pinned.Select(p => new ProcessRow(p.Usage, true, p.State))
            .Concat(activeRows.Where(p => !_pins.Contains(p, grouped)).Select(p => new ProcessRow(p, false, null)));
        var query = SearchBox.Text?.Trim();
        if (!string.IsNullOrEmpty(query))
            display = display.Where(row => row.Usage.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                           row.Usage.ProcessId.ToString().Contains(query, StringComparison.Ordinal) ||
                                           row.Usage.ImagePath.Contains(query, StringComparison.OrdinalIgnoreCase));
        if (SortBox.SelectedIndex == 3) display = display.OrderByDescending(row => row.Pinned)
            .ThenBy(row => row.Usage.Name, StringComparer.OrdinalIgnoreCase);
        var visible = display.Take(50).ToArray();
        _updatingProcesses = true;
        ProcessList.ItemsSource = visible;
        ProcessList.SelectedItem = visible.FirstOrDefault(row => _processSelection.Contains(row.Usage, grouped));
        _updatingProcesses = false;
        ShowProcessDetails();
    }

    private static IEnumerable<ProcessUsage> FallbackProcesses(MonitorSample sample, bool grouped)
    {
        if (!grouped) return sample.Processes.OrderByDescending(p => p.ObservedCpuPercent);
        return sample.Processes.GroupBy(p => ProcessRanking.GroupKey(p, ProcessIdentityPolicy.ExactPaths),
                StringComparer.Ordinal)
            .Select(group =>
            {
                var members = group.ToArray();
                return members[0] with
                {
                    CpuPercent = members.Sum(p => p.CpuPercent),
                    CpuAvailable = members.All(p => p.CpuAvailable),
                    WorkingSetBytes = members.All(p => p.WorkingSetBytes is not null)
                        ? members.Aggregate(0UL, (total, p) => total + p.WorkingSetBytes!.Value) : null,
                    IoBytesPerSecond = members.Any(p => p.IoBytesPerSecond is not null)
                        ? members.Sum(p => p.IoBytesPerSecond ?? 0) : null,
                    MemberCount = members.Length,
                    MemberIds = members.Select(p => p.ProcessId).Order().ToArray()
                };
            }).OrderByDescending(p => p.ObservedCpuPercent);
    }

    private void SelectProcess()
    {
        if (_updatingProcesses) return;
        if (ProcessList.SelectedItem is ProcessRow row)
        {
            _processSelection.Select(row.Usage, GroupProcessesBox.IsChecked == true);
            UpdateProcessRetention();
        }
        ShowProcessDetails();
    }

    private void ToggleProcessPin()
    {
        if (ProcessList.SelectedItem is not ProcessRow row) return;
        _pins.Toggle(row.Usage, GroupProcessesBox.IsChecked == true);
        UpdateProcessRetention();
        ShowProcesses();
    }

    private void UpdateProcessRetention()
    {
        var pinned = _pins.RetentionSnapshot();
        var selected = _processSelection.RetentionSnapshot();
        Volatile.Write(ref _retainProcesses, pinned is null ? selected : selected is null ? pinned :
            process => pinned(process) || selected(process));
    }

    private void ShowProcessDetails()
    {
        if (ProcessList.SelectedItem is not ProcessRow row)
        {
            ProcessDetailsText.Text = "Select a process for details";
            PinProcessButton.IsEnabled = false;
            PinProcessButton.Content = "Pin";
            return;
        }
        var p = row.Usage;
        PinProcessButton.IsEnabled = true;
        PinProcessButton.Content = row.Pinned ? "Unpin" : "Pin";
        var identity = p.MemberCount > 1 ? $"{p.MemberCount} processes · PIDs {string.Join(", ", p.MemberIds)}" :
            $"PID {p.ProcessId} · {p.ThreadCount?.ToString() ?? "—"} threads";
        ProcessDetailsText.Text = $"{identity} · {(_selectedMoment is null ? "Live" : "Historical")}" +
            (row.State is { } state && state != PinnedProcessState.Present ? $" · {state}" : "") +
            (p.ImagePath.Length > 0 ? $" · {p.ImagePath}" : " · executable path unavailable");
    }

    private sealed record ProcessRow(ProcessUsage Usage, bool Pinned, PinnedProcessState? State)
    {
        public override string ToString() =>
            $"{(Pinned ? "★" : " ")} {Usage.Name,-27}  " +
            (Usage.MemberCount > 1 ? $"{Usage.MemberCount,3} processes" : $"PID {Usage.ProcessId,-8}") +
            $"  CPU {Percent(Usage.ObservedCpuPercent),6}  RAM {Size(Usage.WorkingSetBytes),9}  " +
            $"I/O {Rate(Usage.IoBytesPerSecond),10}" +
            (State is { } state && state != PinnedProcessState.Present ? $"  {state}" : "");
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
