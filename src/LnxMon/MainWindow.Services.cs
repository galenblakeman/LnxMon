using Avalonia.Controls;
using Avalonia.Interactivity;
using MonCore.Linux;
using MonCore.Monitoring;

namespace LnxMon;

public partial class MainWindow
{
    private LinuxServiceInventoryResult? _servicesInventory;
    private LinuxServiceJobsResult? _serviceJobs;
    private readonly IncidentServiceSnapshot?[] _latestServiceSnapshots = new IncidentServiceSnapshot?[2];
    private readonly Dictionary<SampleKey, IncidentServiceSnapshot?[]> _serviceActivity = new();
    private readonly Queue<SampleKey> _serviceActivityOrder = new();
    private readonly HashSet<string> _pinnedUnits = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ServiceReading> _serviceReadings = new(StringComparer.Ordinal);
    private bool _servicesLoading;
    private bool _serviceActionRunning;
    private long _lastServiceRefresh;

    private void InitializeServices()
    {
        ServicesRefreshButton.Click += async (_, _) => await RefreshServicesAsync();
    }

    private bool ShowQueuedJobs => JobSourceBox.SelectedIndex >= 2;

    private void UpdateJobSourceControls()
    {
        JobNameHeader.Label = ShowQueuedJobs ? "Queued unit / job" : "Job / process";
        JobStateBox.IsEnabled = JobWorkersBox.IsEnabled = JobPinsOnlyBox.IsEnabled = !ShowQueuedJobs;
    }

    private async Task RefreshServicesAsync()
    {
        if (_servicesLoading || _stopping.IsCancellationRequested) return;
        _servicesLoading = true;
        _lastServiceRefresh = Environment.TickCount64;
        ServicesRefreshButton.IsEnabled = false;
        if (_selectedMoment is null) ServicesStatusText.Text = "Reading systemd…";
        UpdateServiceActions();
        try
        {
            var system = ReadServiceSnapshotAsync(false);
            var user = ReadServiceSnapshotAsync(true);
            await Task.WhenAll(system, user);
            if (_stopping.IsCancellationRequested) return;
            _latestServiceSnapshots[0] = await system;
            _latestServiceSnapshots[1] = await user;
            UseLiveServiceManager();
            UpdateCaptureJobHosts();
            UpdateProcessRetention();
            if (CurrentActivity == ActivityTab.Jobs && _selectedMoment is null) ShowServices();
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        finally
        {
            _servicesLoading = false;
            ServicesRefreshButton.IsEnabled = _selectedMoment is null && !_serviceActionRunning;
            JobSourceBox.IsEnabled = !_serviceActionRunning;
            UpdateServiceActions();
        }
    }

    private void UseLiveServiceManager()
    {
        var selected = _latestServiceSnapshots[_serviceManager];
        _servicesInventory = selected?.Inventory;
        _serviceJobs = selected?.Jobs;
        ReconcileServiceReadings(_servicesInventory?.Services ?? []);
    }

    private async Task<IncidentServiceSnapshot> ReadServiceSnapshotAsync(bool user)
    {
        var inventory = LinuxServiceInventory.ReadAsync(user, _stopping.Token);
        var jobs = LinuxServiceInventory.ReadJobsAsync(user, _stopping.Token);
        await Task.WhenAll(inventory, jobs);
        return new IncidentServiceSnapshot(DateTimeOffset.UtcNow, await inventory, await jobs);
    }

    private void RecordServiceActivity(MonitorSample sample)
    {
        var key = SampleKey.Of(sample);
        var snapshots = sample.IsGap ? new IncidentServiceSnapshot?[2] :
            _latestServiceSnapshots.Select(snapshot => snapshot is { } observed &&
                sample.Timestamp - observed.ObservedAt is { TotalSeconds: >= 0 and <= 30 } ? observed : null).ToArray();
        if (_serviceActivity.TryAdd(key, snapshots)) _serviceActivityOrder.Enqueue(key);
        if (_serviceActivityOrder.Count > 3600) _serviceActivity.Remove(_serviceActivityOrder.Dequeue());
    }

    private IncidentServiceSnapshot? SelectedServiceSnapshot()
    {
        if (_current is not { } sample) return null;
        if (_openedIncident is not null)
            return _openedActivity.ServicesAt(SelectedHistoryIndex, _serviceManager);
        return _serviceActivity.GetValueOrDefault(SampleKey.Of(sample))?[_serviceManager];
    }

    private void ReconcileServiceReadings(IReadOnlyList<LinuxService> services)
    {
        var verified = services.Where(service => service.MainProcess is not null)
            .ToDictionary(service => service.Unit, service => service.MainProcess!.Value, StringComparer.Ordinal);
        foreach (var key in _serviceReadings.Keys.ToArray())
            if (!verified.TryGetValue(key, out var identity) || identity != _serviceReadings[key].Identity)
                _serviceReadings.Remove(key);
        foreach (var (unit, identity) in verified)
            _serviceReadings.TryAdd(unit, new ServiceReading(identity));
    }

    private void RecordServiceReadings(MonitorSample sample)
    {
        if (_serviceReadings.Count > 0)
        {
            var keys = _serviceReadings.Values.Select(reading => reading.Identity).ToHashSet();
            var processes = sample.Processes.Where(process => keys.Contains(process.Identity))
                .GroupBy(process => process.Identity).ToDictionary(group => group.Key, group => group.First());
            foreach (var reading in _serviceReadings.Values)
                reading.Record(sample.IsGap ? null : processes.GetValueOrDefault(reading.Identity), sample.Timestamp);
        }

        if (_selectedMoment is null && CurrentActivity == ActivityTab.Jobs && ActivityPanel.IsVisible &&
            !_servicesLoading && !_serviceActionRunning) ShowServices();
        if (_servicesLoading || _serviceActionRunning) return;
        if (Environment.TickCount64 - _lastServiceRefresh >= 15_000) _ = RefreshServicesAsync();
    }

    private void ShowServices()
    {
        var query = ActivityQuery;
        var historical = _selectedMoment is not null;
        var snapshot = historical ? SelectedServiceSnapshot() : null;
        var timestamp = historical && snapshot is not null ? $" · inventory at {snapshot.ObservedAt.ToLocalTime():T}" : "";
        var selectedSample = historical ? _current : _session?.LatestFull;
        if (historical && snapshot is null)
        {
            ServicesList.ItemsSource = null;
            ServicesStatusText.Text = "No systemd observation for this moment";
            ToolTip.SetTip(ServicesStatusText, null);
            return;
        }
        if (ShowQueuedJobs)
        {
            if ((historical ? snapshot?.Jobs : _serviceJobs) is not { } jobs) return;
            var queued = jobs.Jobs.Where(job => job.Unit.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                    job.Id.ToString().Contains(query, StringComparison.Ordinal) || job.Type.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Select(job => new ServiceRow(job.Unit, job.State, job.Type, $"Job {job.Id}", null, _serviceManager, JobId: job.Id));
            var visible = SortJobs(queued).Take(ActivityLimit).ToArray();
            ReplaceActivityRows(ServicesList, visible, row => (row.Manager, row.Unit, row.JobId));
            ServicesStatusText.Text = (jobs.Error ?? $"{visible.Length} of {jobs.Jobs.Count} queued systemd jobs") + timestamp;
            return;
        }

        if ((historical ? snapshot?.Inventory : _servicesInventory) is not { } inventory) return;
        var workers = JobWorkersBox.IsChecked == true && selectedSample is { IsGap: false } sample
            ? sample.Processes.ToLookup(process => process.ParentProcessId) : null;
        var hostPids = workers is null ? [] : inventory.Services
            .Where(service => service.MainProcess is not null).Select(service => service.MainProcess!.Value.ProcessId).ToHashSet();
        var historicalProcesses = historical && selectedSample is { IsGap: false }
            ? selectedSample.Processes.DistinctBy(process => process.Identity).ToDictionary(process => process.Identity)
            : null;
        var rows = inventory.Services
            .Where(MatchesJobState)
            .Select(service =>
            {
                var reading = historical ? null : _serviceReadings.GetValueOrDefault(service.Unit);
                var process = historical && service.MainProcess is { } identity
                    ? historicalProcesses?.GetValueOrDefault(identity) : reading?.Current;
                var count = 0;
                if (process is not null && workers is not null)
                    (process, count) = IncludeWorkers(process, workers, hostPids);
                return new ServiceRow(service.Unit, service.Active, service.Enablement ?? "—", service.Description,
                    service, _serviceManager, Process: process, Trail: count == 0 ? reading?.Trail.ToArray() : null,
                    Pinned: _pinnedUnits.Contains(UnitKey(_serviceManager, service.Unit)), Workers: count);
            })
            .Where(row => row.Unit.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                row.Description.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                row.Subtitle.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Where(row => JobPinsOnlyBox.IsChecked != true || row.Pinned);
        var visibleRows = SortJobs(rows).Take(ActivityLimit).ToArray();
        ReplaceActivityRows(ServicesList, visibleRows, row => (row.Manager, row.Unit, row.JobId));
        ServicesStatusText.Text = (inventory.Error ?? ($"{visibleRows.Length} shown · " +
            $"{inventory.Services.Count(service => service.Active == "active")} active · " +
            $"{inventory.Services.Count(service => service.Active == "failed")} failed" +
            (inventory.Warning is null ? "" : " · partial"))) + timestamp;
        ToolTip.SetTip(ServicesStatusText, inventory.Warning ?? (workers is null
            ? "CPU, memory and I/O apply to the verified main process."
            : "CPU, memory and I/O include observed descendants. Other service hosts are excluded."));
    }

    private IEnumerable<ServiceRow> SortJobs(IEnumerable<ServiceRow> rows)
    {
        var pinned = rows.OrderByDescending(row => row.Pinned);
        return JobSortBox.SelectedIndex switch
        {
            1 => pinned.ThenByDescending(row => row.Process?.WorkingSetBytes).ThenBy(row => row.Unit, StringComparer.OrdinalIgnoreCase),
            2 => pinned.ThenByDescending(row => row.Process?.IoBytesPerSecond).ThenBy(row => row.Unit, StringComparer.OrdinalIgnoreCase),
            3 => SortAscending(JobSortBox) ? pinned.ThenBy(row => row.Unit, StringComparer.OrdinalIgnoreCase)
                : pinned.ThenByDescending(row => row.Unit, StringComparer.OrdinalIgnoreCase),
            4 => (SortAscending(JobSortBox) ? pinned.ThenBy(row => row.State, StringComparer.OrdinalIgnoreCase)
                : pinned.ThenByDescending(row => row.State, StringComparer.OrdinalIgnoreCase)).ThenBy(row => row.Unit, StringComparer.OrdinalIgnoreCase),
            _ => pinned.ThenByDescending(row => row.Process?.ObservedCpuPercent).ThenBy(row => row.Unit, StringComparer.OrdinalIgnoreCase)
        };
    }

    private static (ProcessUsage Process, int Count) IncludeWorkers(ProcessUsage host, ILookup<int, ProcessUsage> workers,
        HashSet<int> hostPids)
    {
        var observed = FindWorkers(host, workers, hostPids);
        if (observed.Count == 1) return (host, 0);

        var cpu = observed.Select(process => process.ObservedCpuPercent).Where(value => value.HasValue).ToArray();
        var memory = observed.Where(process => process.WorkingSetBytes.HasValue).ToArray();
        var io = observed.Select(process => process.IoBytesPerSecond).Where(value => value.HasValue).ToArray();
        return (host with
        {
            CpuAvailable = cpu.Length > 0,
            CpuPercent = cpu.Sum() ?? 0,
            WorkingSetBytes = memory.Length == 0 ? null : memory.Aggregate(0UL,
                (total, process) => total + process.WorkingSetBytes.GetValueOrDefault()),
            IoBytesPerSecond = io.Length == 0 ? null : io.Sum()
        }, observed.Count - 1);
    }

    private static List<ProcessUsage> FindWorkers(ProcessUsage host, ILookup<int, ProcessUsage> workers, HashSet<int> hostPids)
    {
        var observed = new List<ProcessUsage> { host };
        var visited = new HashSet<int> { host.ProcessId };
        for (var index = 0; index < observed.Count; index++)
        {
            var parent = observed[index];
            observed.AddRange(workers[parent.ProcessId].Where(child => child.CreationTicks >= parent.CreationTicks &&
                !hostPids.Contains(child.ProcessId) && visited.Add(child.ProcessId)));
        }
        return observed;
    }

    private async Task ShowServiceWorkersAsync(ServiceRow row)
    {
        var selectedSample = _selectedMoment is not null ? _current : _session?.LatestFull;
        if (row.Service?.MainProcess is not { } identity || selectedSample is not { IsGap: false } sample ||
            sample.Processes.FirstOrDefault(process => process.Identity == identity) is not { } host) return;
        var inventory = _selectedMoment is not null ? SelectedServiceSnapshot()?.Inventory : _servicesInventory;
        var hostPids = (inventory?.Services ?? []).Where(service => service.MainProcess is not null)
            .Select(service => service.MainProcess!.Value.ProcessId).ToHashSet();
        var workers = FindWorkers(host, sample.Processes.ToLookup(process => process.ParentProcessId), hostPids).Skip(1)
            .Select(process => $"{process.Name} · PID {process.ProcessId} · Parent {process.ParentProcessId} · CPU {Percent(process.ObservedCpuPercent)} · Memory {Size(process.WorkingSetBytes)}")
            .ToArray();
        var text = workers.Length == 0 ? "No worker processes observed." : string.Join(Environment.NewLine, workers);
        await ShowActivityTextAsync($"Workers · {row.Unit}", text);
    }

    private bool MatchesJobState(LinuxService service) => JobStateBox.SelectedIndex switch
    {
        1 => service.Sub == "running",
        2 => service.Active != "unknown" && service.Sub != "running",
        3 => service.Active == "failed",
        _ => true
    };

    private static string UnitKey(int manager, string unit) => $"{manager}:{unit}";

    private void OnServicePinClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ServiceRow row }) ToggleServicePin(row);
    }

    private void ToggleServicePin(ServiceRow row)
    {
        if (!row.CanPin) return;
        var key = UnitKey(row.Manager, row.Unit);
        if (!_pinnedUnits.Remove(key)) _pinnedUnits.Add(key);
        SavePreferences();
        ShowServices();
    }

    private void UpdateServiceActions() => RefreshActivityActions();

    private bool CanControlService(ServiceRow row) => _selectedMoment is null && !_servicesLoading && !_serviceActionRunning &&
        !ShowQueuedJobs && row.Service is { } service && row.Manager == _serviceManager &&
        LinuxServiceInventory.IsControllableUnit(service.Unit);

    private async Task RunServiceActionAsync(LinuxServiceAction action, ServiceRow row)
    {
        if (!CanControlService(row) || row.Service is not { } service) return;
        _serviceActionRunning = true;
        ServicesRefreshButton.IsEnabled = false;
        JobSourceBox.IsEnabled = false;
        UpdateServiceActions();
        try
        {
            ServiceActionStatus.Text = $"Submitting {action} for {service.Unit}…";
            var error = await LinuxServiceInventory.QueueActionAsync(row.Manager == 1, action, service.Unit, _stopping.Token);
            ServiceActionStatus.Text = error ?? $"{action} accepted for {service.Unit}";
            await RefreshServicesAsync();
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        finally
        {
            _serviceActionRunning = false;
            ServicesRefreshButton.IsEnabled = _selectedMoment is null;
            JobSourceBox.IsEnabled = true;
            UpdateServiceActions();
        }
    }

    private sealed class ServiceReading(ProcessLifetimeIdentity identity)
    {
        internal ProcessLifetimeIdentity Identity { get; } = identity;
        internal ProcessUsage? Current { get; private set; }
        internal Queue<double?> Trail { get; } = new();
        private DateTimeOffset? _last;

        internal void Record(ProcessUsage? process, DateTimeOffset timestamp)
        {
            Current = process;
            if (_last is { } last && timestamp <= last) return;
            if (_last is { } previous && timestamp - previous > TimeSpan.FromSeconds(3)) Add(null);
            Add(process?.ObservedCpuPercent);
            _last = timestamp;
        }

        private void Add(double? value)
        {
            if (Trail.Count == 30) Trail.Dequeue();
            Trail.Enqueue(value);
        }
    }

    private sealed record ServiceRow(string Unit, string State, string Kind, string Description, LinuxService? Service,
        int Manager = 0, uint? JobId = null, ProcessUsage? Process = null, IReadOnlyList<double?>? Trail = null, bool Pinned = false, int Workers = 0)
    {
        public string Subtitle => JobId is not null ? $"{Description} · {Kind}" :
            Process is { } process ? $"{process.Name} · PID {process.ProcessId}" + (Workers > 0 ? $" · {Workers} workers" : "") : Description;
        public string Cpu => Percent(Process?.ObservedCpuPercent);
        public string Memory => Size(Process?.WorkingSetBytes);
        public string Io => Rate(Process?.IoBytesPerSecond);
        public string PinAction => Pinned ? $"Unpin {Unit}" : $"Pin {Unit}";
        public bool CanPin => Service is not null;
    }
}
