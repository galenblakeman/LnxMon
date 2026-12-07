using MonCore.Linux;

namespace LnxMon;

public partial class MainWindow
{
    private LinuxServiceInventoryResult? _servicesInventory;
    private LinuxServiceJobsResult? _serviceJobs;
    private bool _servicesLoading;
    private bool _serviceActionRunning;

    private void InitializeServices()
    {
        ServiceManagerBox.ItemsSource = new[] { "System", "Current user" };
        ServiceManagerBox.SelectedIndex = 0;
        ServiceManagerBox.SelectionChanged += async (_, _) =>
        {
            _servicesInventory = null;
            _serviceJobs = null;
            ServicesList.ItemsSource = Array.Empty<ServiceRow>();
            ServiceActionStatus.Text = "";
            await RefreshServicesAsync();
        };
        ShowJobsBox.IsCheckedChanged += (_, _) => ShowServices();
        ServicesSearchBox.TextChanged += (_, _) => ShowServices();
        ServicesList.SelectionChanged += (_, _) => UpdateServiceActions();
        ServicesRefreshButton.Click += async (_, _) => await RefreshServicesAsync();
        ServiceStartButton.Click += async (_, _) => await RunServiceActionAsync(LinuxServiceAction.Start);
        ServiceStopButton.Click += async (_, _) => await RunServiceActionAsync(LinuxServiceAction.Stop);
        ServiceRestartButton.Click += async (_, _) => await RunServiceActionAsync(LinuxServiceAction.Restart);
    }

    private async Task RefreshServicesAsync()
    {
        if (_servicesLoading || _stopping.IsCancellationRequested) return;
        _servicesLoading = true;
        ServicesRefreshButton.IsEnabled = ServiceManagerBox.IsEnabled = false;
        ServicesStatusText.Text = "Reading systemd…";
        UpdateServiceActions();
        try
        {
            var user = ServiceManagerBox.SelectedIndex == 1;
            var inventoryTask = LinuxServiceInventory.ReadAsync(user, _stopping.Token);
            var jobsTask = LinuxServiceInventory.ReadJobsAsync(user, _stopping.Token);
            await Task.WhenAll(inventoryTask, jobsTask);
            if (_stopping.IsCancellationRequested) return;
            _servicesInventory = await inventoryTask;
            _serviceJobs = await jobsTask;
            ShowServices();
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        finally
        {
            _servicesLoading = false;
            ServicesRefreshButton.IsEnabled = ServiceManagerBox.IsEnabled = true;
            UpdateServiceActions();
        }
    }

    private void ShowServices()
    {
        var query = ServicesSearchBox.Text?.Trim() ?? "";
        if (ShowJobsBox.IsChecked == true)
        {
            if (_serviceJobs is not { } jobs) return;
            ServicesList.ItemsSource = jobs.Jobs.Where(job => job.Unit.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Select(job => $"{job.Id,-7} {job.Unit,-42} {job.Type,-12} {job.State}").ToArray();
            ServicesStatusText.Text = jobs.Error ?? $"{jobs.Jobs.Count} queued systemd jobs";
            UpdateServiceActions();
            return;
        }
        if (_servicesInventory is not { } inventory) return;
        var selected = (ServicesList.SelectedItem as ServiceRow)?.Service.Unit;
        var rows = inventory.Services.Where(service =>
                service.Unit.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                service.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(service => new ServiceRow(service)).ToArray();
        ServicesList.ItemsSource = rows;
        ServicesList.SelectedItem = rows.FirstOrDefault(row => row.Service.Unit == selected);
        ServicesStatusText.Text = inventory.Error ?? ($"{inventory.Services.Count} service units · " +
            $"{inventory.Services.Count(service => service.Active == "active")} active · " +
            $"{inventory.Services.Count(service => service.Active == "failed")} failed" +
            (inventory.Warning is null ? "" : $" · partial: {inventory.Warning}"));
        UpdateServiceActions();
    }

    private void UpdateServiceActions()
    {
        var hasSelection = !_servicesLoading && !_serviceActionRunning && ShowJobsBox.IsChecked != true &&
            ServicesList.SelectedItem is ServiceRow row && LinuxServiceInventory.IsControllableUnit(row.Service.Unit);
        ServiceStartButton.IsEnabled = ServiceStopButton.IsEnabled = ServiceRestartButton.IsEnabled = hasSelection;
    }

    private async Task RunServiceActionAsync(LinuxServiceAction action)
    {
        if (_servicesLoading || _serviceActionRunning || ServicesList.SelectedItem is not ServiceRow row) return;
        _serviceActionRunning = true;
        ServiceManagerBox.IsEnabled = ServicesRefreshButton.IsEnabled = false;
        UpdateServiceActions();
        try
        {
            var unit = row.Service.Unit;
            ServiceActionStatus.Text = $"Submitting {action} for {unit}…";
            var error = await LinuxServiceInventory.QueueActionAsync(ServiceManagerBox.SelectedIndex == 1, action,
                unit, _stopping.Token);
            ServiceActionStatus.Text = error ?? $"{action} accepted for {unit}";
            await RefreshServicesAsync();
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        finally
        {
            _serviceActionRunning = false;
            ServiceManagerBox.IsEnabled = ServicesRefreshButton.IsEnabled = true;
            UpdateServiceActions();
        }
    }

    private sealed record ServiceRow(LinuxService Service)
    {
        public override string ToString() =>
            $"{Service.Unit,-38}  {Service.Active,-12}  {Service.Enablement ?? "—",-14}  {Service.Description}";
    }
}
