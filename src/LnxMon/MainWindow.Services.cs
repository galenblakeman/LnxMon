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
    private readonly HashSet<(int Manager, string Unit)> _expandedJobWorkers = [];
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
            ClearActivityRows(ServicesList);
            ServicesStatusText.Text = "No systemd observation for this moment";
            ToolTip.SetTip(ServicesStatusText, null);
            return;
        }
        if (ShowQueuedJobs)
        {
            if ((historical ? snapshot?.Jobs : _serviceJobs) is not { } jobs)
            {
                ClearActivityRows(ServicesList);
                return;
            }
            var queued = jobs.Jobs.Select(job => new ServiceRow(job.Unit, job.State, job.Type,
                $"Job {job.Id}", null, _serviceManager, JobId: job.Id)).ToArray();
            var visible = SortJobs(queued.Where(row => row.Unit.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                row.JobId?.ToString().Contains(query, StringComparison.Ordinal) == true ||
                row.Kind.Contains(query, StringComparison.OrdinalIgnoreCase))).Take(ActivityLimit).ToArray();
            ReplaceActivityRows(ServicesList, visible, ServiceRowIdentity, queued);
            ServicesStatusText.Text = (jobs.Error ?? $"{visible.Length} of {jobs.Jobs.Count} queued systemd jobs") + timestamp;
            return;
        }

        if ((historical ? snapshot?.Inventory : _servicesInventory) is not { } inventory)
        {
            ClearActivityRows(ServicesList);
            return;
        }
        var includeWorkers = JobWorkersBox.IsChecked == true;
        var workers = selectedSample is { IsGap: false } sample
            ? sample.Processes.ToLookup(process => process.ParentProcessId) : null;
        var hostPids = workers is null ? [] : inventory.Services
            .Where(service => service.MainProcess is not null).Select(service => service.MainProcess!.Value.ProcessId).ToHashSet();
        var historicalProcesses = historical && selectedSample is { IsGap: false }
            ? selectedSample.Processes.DistinctBy(process => process.Identity).ToDictionary(process => process.Identity)
            : null;
        var rows = inventory.Services
            .Select(service =>
            {
                var reading = historical ? null : _serviceReadings.GetValueOrDefault(service.Unit);
                var process = historical && service.MainProcess is { } identity
                    ? historicalProcesses?.GetValueOrDefault(identity) : reading?.Current;
                var members = process is not null && workers is not null ? LinuxServiceProcesses.FindWorkers(process, workers, hostPids) : [];
                var descendants = members.Skip(1).ToArray();
                var count = includeWorkers ? descendants.Length : 0;
                if (count > 0) process = LinuxServiceProcesses.IncludeWorkers(process!, members);
                return new ServiceRow(service.Unit, service.Active, service.Enablement ?? "—", service.Description,
                    service, _serviceManager, Process: process, Trail: count == 0 ? reading?.Trail.ToArray() : null,
                    Pinned: _pinnedUnits.Contains(UnitKey(_serviceManager, service.Unit)), Workers: count,
                    Descendants: descendants, Expanded: _expandedJobWorkers.Contains((_serviceManager, service.Unit)));
            }).ToArray();
        var matching = rows.Where(row => MatchesJobState(row.Service!) &&
            (row.Unit.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             row.Description.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             row.Subtitle.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             row.Descendants!.Any(worker => worker.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                 worker.ProcessId.ToString().Contains(query, StringComparison.Ordinal))))
            .Where(row => JobPinsOnlyBox.IsChecked != true || row.Pinned);
        var visibleRows = SortJobs(matching).Take(ActivityLimit).ToArray();
        ReplaceActivityRows(ServicesList, visibleRows.SelectMany(ServiceRowsWithWorkers).ToArray(),
            ServiceRowIdentity, rows.SelectMany(ServiceRowsWithWorkers));
        ServicesStatusText.Text = (inventory.Error ?? ($"{visibleRows.Length} shown · " +
            $"{inventory.Services.Count(service => service.Active == "active")} active · " +
            $"{inventory.Services.Count(service => service.Active == "failed")} failed" +
            (inventory.Warning is null ? "" : " · partial"))) + timestamp;
        ToolTip.SetTip(ServicesStatusText, inventory.Warning ?? (!includeWorkers || workers is null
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

    private static (int, string, uint?, ProcessLifetimeIdentity?) ServiceRowIdentity(ServiceRow row) =>
        (row.Manager, row.Unit, row.JobId, row.Worker?.Identity);

    private static IEnumerable<ServiceRow> ServiceRowsWithWorkers(ServiceRow row)
    {
        yield return row;
        if (!row.Expanded || row.Descendants is null) yield break;
        foreach (var worker in row.Descendants)
            yield return new ServiceRow(row.Unit, "Worker", "", row.Unit, null, row.Manager,
                Process: worker, Worker: worker);
    }

    private void OnToggleServiceWorkers(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ServiceRow row }) ToggleServiceWorkers(row);
    }

    private void ToggleServiceWorkers(ServiceRow row)
    {
        if (!row.HasWorkers) return;
        var key = (row.Manager, row.Unit);
        if (!_expandedJobWorkers.Add(key)) _expandedJobWorkers.Remove(key);
        ServicesList.SelectedItem = row;
        ShowServices();
        if (ServicesList.SelectedItem is ServiceRow selected &&
            ServicesList.ContainerFromItem(selected) is ListBoxItem container)
            container.Focus();
    }

    private bool MatchesJobState(LinuxService service) =>
        LinuxServiceProcesses.MatchesStatus(service, (LinuxServiceStatus)JobStateBox.SelectedIndex);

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
        int Manager = 0, uint? JobId = null, ProcessUsage? Process = null, IReadOnlyList<double?>? Trail = null, bool Pinned = false, int Workers = 0,
        ProcessUsage[]? Descendants = null, bool Expanded = false, ProcessUsage? Worker = null)
    {
        public string Name => Worker?.Name ?? Unit;
        public bool HasWorkers => Descendants is { Length: > 0 };
        public bool IsWorker => Worker is not null;
        public string ExpansionGlyph => Expanded ? "▾" : "▸";
        public string ExpansionLabel => $"{(Expanded ? "Collapse" : "Expand")} workers for {Unit}";
        public string Subtitle => Worker is { } worker ? $"PID {worker.ProcessId} · Parent {worker.ParentProcessId}" :
            JobId is not null ? $"{Description} · {Kind}" :
            Process is { } process ? $"{process.Name} · PID {process.ProcessId}" + (Workers > 0 ? $" · {Workers} workers" : "") : Description;
        public string Cpu => Percent(Process?.ObservedCpuPercent);
        public string Memory => Size(Process?.WorkingSetBytes);
        public string Io => Rate(Process?.IoBytesPerSecond);
        public string PinAction => Pinned ? $"Unpin {Unit}" : $"Pin {Unit}";
        public bool CanPin => Service is not null;
    }
}
