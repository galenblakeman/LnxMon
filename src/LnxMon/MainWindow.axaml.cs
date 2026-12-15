using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MonCore.Linux;
using MonCore.Monitoring;

namespace LnxMon;

public partial class MainWindow : Window
{
    private readonly CancellationTokenSource _stopping = new();
    private MonitorSession? _session;
    private LinuxFrameSource? _linuxSource;
    private MonitorSample? _current;
    private long? _selectedMoment;
    private bool _updatingHistory;
    private IncidentRecording? _openedIncident;
    private string? _openedIncidentName;
    private string? _historyNotice;
    private DateTimeOffset _historyNoticeUntil;
    private StartupInventoryResult? _startupInventory;
    private bool _startupLoading;
    private LinuxStartupUnitsResult? _startupUnits;
    private MonitoredDevices _devices = new();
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
    private PerformanceTests.PerformanceTestsWindow? _performanceTests;
    private bool _usageClosing;
    private bool _closingAfterUsageSave;

    public MainWindow()
    {
        InitializeComponent();
        InitializeTrends();
        InitializeSavedIncidents();
        HistorySlider.ValueChanged += (_, _) =>
        {
            if (_updatingHistory || !HistorySlider.IsEnabled) return;
            HistoryList.SelectedIndex = HistoryList.ItemCount - 1 - (int)Math.Round(HistorySlider.Value);
            if (HistoryList.SelectedItem is { } row) HistoryList.ScrollIntoView(row);
        };
        InitializeDashboard();
        IncidentMetricBox.ItemsSource = new[] { "CPU", "Memory", "Disk 1", "Disk 2", "Network" };
        IncidentMetricBox.SelectedIndex = 0;
        SaveIncidentButton.Click += async (_, _) => await SaveIncidentAsync();
        ChartHistoryButton.Click += (_, _) => ShowHistoryWindow();
        ChartCaptureButton.Click += async (_, _) => await OpenPreferencesAsync(capture: true);
        OpenIncidentButton.Click += async (_, _) => await OpenIncidentAsync();
        OpenIncidentMenu.Click += async (_, _) =>
        {
            ShowHistoryWindow();
            await OpenIncidentAsync();
        };
        SaveIncidentMenu.Click += async (_, _) =>
        {
            ShowHistoryWindow();
            await SaveIncidentAsync();
        };
        ExportCsvMenu.Click += async (_, _) => await ShowExportChooserAsync();
        ExitMenu.Click += (_, _) => Close();
        HistoryMenu.Click += (_, _) => ShowHistoryWindow();
        PreferencesMenu.Click += async (_, _) => await OpenPreferencesAsync();
        PerformanceTestsMenu.Click += (_, _) => ShowPerformanceTests();
        HardwareInfoMenu.Click += async (_, _) =>
            await new HardwareInfoWindow(() => _session?.LatestFull, _appearance.Temperature).ShowDialog(this);
        var version = typeof(MainWindow).Assembly.GetName().Version;
        TitleVersion.Text = version?.ToString(3);
        GuideMenu.Click += async (_, _) => await ShowGuideAsync();
        ShortcutsMenu.Click += async (_, _) => await new HelpWindow(shortcuts: true, GlobalShortcutStatus()).ShowDialog(this);
        AboutMenu.Click += async (_, _) => await ShowAboutAsync();
        AddHandler(KeyDownEvent, OnDashboardKeyDown, RoutingStrategies.Tunnel);
        LiveChart.SampleRequested += SelectLiveChartSample;
        LiveChart.SnapshotRequested += OpenLiveChartSnapshot;
        LiveChart.LiveRequested += ResumeLiveChart;
        LiveChart.MarkerRequested += previous => StepChartMarker(LiveChart, previous, SelectLiveChartSample);
        HistoryChart.SampleRequested += SelectHistoryChartSample;
        HistoryChart.SnapshotRequested += SelectHistoryChartSample;
        HistoryChart.LiveRequested += ReturnToLive;
        HistoryChart.MarkerRequested += previous => StepChartMarker(HistoryChart, previous, SelectHistoryChartSample);
        PropertyChanged += (_, change) =>
        {
            if (change.Property != WindowStateProperty) return;
            var maximized = WindowState == WindowState.Maximized;
            var label = maximized ? "Restore" : "Maximize";
            MaximizeButton.Content = maximized ? "❐" : "□";
            AutomationProperties.SetName(MaximizeButton, label);
            ToolTip.SetTip(MaximizeButton, label);
        };
        CapturePreferencesButton.Click += async (_, _) => await OpenPreferencesAsync(capture: true);
        ReturnLiveButton.Click += (_, _) => ReturnToLive();
        HistoryConnectionsButton.Click += (_, _) => ShowMomentActivity(ActivityTab.Connections);
        HistoryJobsButton.Click += (_, _) => ShowMomentActivity(ActivityTab.Jobs);
        HistoryList.SelectionChanged += (_, _) => SelectHistory();
        ProcessList.SelectionChanged += (_, _) => SelectProcess();
        GroupProcessesBox.IsCheckedChanged += (_, _) =>
        {
            _processSelection = new ProcessSelection(ProcessIdentityPolicy.ExactPaths);
            UpdateProcessRetention();
            ShowProcesses();
        };
        StartupRefreshButton.Click += async (_, _) => await RefreshStartupAsync();
        InitializeServices();
        InitializeActivity();
        InitializePreferences();
        var initialized = false;
        Opened += async (_, _) =>
        {
            if (initialized) return;
            initialized = true;
            await InitializeDesktopAsync();
        };
        Closing += async (_, e) =>
        {
            if (_closingAfterUsageSave || _session is null) return;
            e.Cancel = true;
            if (_usageClosing) return;
            _usageClosing = true;
            _stopping.Cancel();
            _session?.Close();
            await Task.WhenAll(SaveUsageArchiveAsync(), SaveLiveHistoryAsync(), SaveTrendsAsync(), _automaticSave, _preferencesWrite);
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

    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (e.ClickCount == 2) ToggleMaximized();
        else BeginMoveDrag(e);
        e.Handled = true;
    }

    private void OnMinimizeClick(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object? sender, RoutedEventArgs e) => ToggleMaximized();

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void ToggleMaximized() => WindowState = WindowState == WindowState.Maximized
        ? WindowState.Normal : WindowState.Maximized;

    private void ShowPerformanceTests()
    {
        if (_performanceTests is { } existing)
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var window = new PerformanceTests.PerformanceTestsWindow();
        window.Closed += (_, _) => _performanceTests = null;
        _performanceTests = window;
        window.Show(this);
    }

    private async Task ShowGuideAsync()
    {
        var destination = await new HelpWindow().ShowDialog<GuideDestination?>(this);
        await NavigateFromGuideAsync(destination);
    }

    private async Task NavigateFromGuideAsync(GuideDestination? destination)
    {
        switch (destination)
        {
            case GuideDestination.Chart:
                CompactMenu.IsChecked = false;
                SetPanelCollapsed(chart: true, false);
                LiveModeBox.Focus();
                break;
            case GuideDestination.Process:
                CompactMenu.IsChecked = false;
                SetPanelCollapsed(chart: false, false);
                MainTabs.SelectedIndex = 0;
                ActivitySearchBox.Focus();
                break;
            case GuideDestination.History:
                ShowHistoryWindow();
                break;
            case GuideDestination.Hardware:
                await new HardwareInfoWindow(() => _session?.LatestFull, _appearance.Temperature).ShowDialog(this);
                break;
            default:
                await OpenGuidePreferencesAsync(destination);
                break;
        }
    }

    private async Task OpenGuidePreferencesAsync(GuideDestination? destination)
    {
        switch (destination)
        {
            case GuideDestination.Appearance:
                await OpenPreferencesAsync(section: PreferenceSection.Appearance);
                break;
            case GuideDestination.Devices:
                await OpenPreferencesAsync(section: PreferenceSection.Devices);
                break;
            case GuideDestination.Captures:
                await OpenPreferencesAsync(capture: true);
                break;
        }
    }

    private async Task ShowAboutAsync()
    {
        var close = MonitorButton.Create(MonitorIcon.Close, "Close");
        close.IsDefault = close.IsCancel = true;
        var dialog = new Window
        {
            Classes = { "monitorDialog" },
            Title = "About LnxMon",
            Width = 320,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(20),
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = $"LnxMon {TitleVersion.Text}", FontSize = 20 },
                    new TextBlock { Text = "Linux resource monitor" },
                    close
                }
            }
        };
        close.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
    }

    private void StartMonitoring(IReadOnlyList<MonitorSample> recovered)
    {
        if (!OperatingSystem.IsLinux())
        {
            StatusText.Text = "Linux measurements require a Linux desktop. This Windows build verifies compilation only.";
            return;
        }

        _session = LinuxMonitorSession.Create(() => Volatile.Read(ref _monitoring), () =>
        {
            var devices = Volatile.Read(ref _devices);
            return new SamplingOptions(PrimaryDrive: devices.PrimaryDisk, SecondaryDrive: devices.SecondaryDisk,
                Retain: Volatile.Read(ref _retainProcesses), NetworkInterfaceId: devices.NetworkInterface)
            { GpuDeviceId = devices.GpuId };
        }, action => Dispatcher.UIThread.Post(action), source => Volatile.Write(ref _linuxSource, source),
            retainUsageHistory: true);
        ApplyHistoryRetention();
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-_historyPreferences.RetentionMinutes);
        foreach (var sample in recovered.Where(sample => sample.Timestamp >= cutoff).TakeLast(_session.History.Capacity))
        {
            _session.Record(sample);
            RecordChartSample(sample);
        }
        _backgroundRestoredThrough = recovered.Count > 0 ? recovered[^1].Timestamp : DateTimeOffset.MinValue;
        ShowHistory();
        _session.Recorded += ShowLatest;
        _session.LiveSampleRecorded += sample =>
        {
            if (!sample.IsGap) _backgroundLiveFrom ??= sample.Timestamp;
        };
        _session.LiveSampleRecorded += RecordChartSample;
        _session.LiveSampleRecorded += RecordUsage;
        _session.LiveSampleRecorded += RecordServiceActivity;
        _session.LiveSampleRecorded += CheckpointLiveHistory;
        _session.LiveSampleRecorded += RecordTrends;
        _session.LiveSampleRecorded += ObserveAutomaticCapture;
        _ = _session.Run(_stopping.Token);
    }

    private async Task InitializeDesktopAsync()
    {
        var recovered = OperatingSystem.IsLinux() ? await LoadLinuxDesktopStateAsync() : [];
        if (_stopping.IsCancellationRequested) return;
        StartMonitoring(recovered);
        if (OperatingSystem.IsLinux()) _ = LoadBackgroundChartAsync();
        _ = CheckUpdatesIfDueAsync();
        await Task.WhenAll(RefreshStartupAsync(), RefreshServicesAsync());
    }

    private async Task<MonitorSample[]> LoadLinuxDesktopStateAsync()
    {
        await LoadPreferencesAsync();
        if (_stopping.IsCancellationRequested) return [];
        await LoadUsageArchiveAsync();
        if (_stopping.IsCancellationRequested) return [];
        var recovered = await LoadLiveHistoryAsync();
        if (!_stopping.IsCancellationRequested) await LoadTrendsAsync();
        return recovered;
    }

    private async Task<MonitorSample[]> LoadLiveHistoryAsync()
    {
        _liveHistoryStore = new LinuxLiveHistoryStore();
        try { await Task.Run(() => _liveHistoryStore.PrunePreviousBoots("live-")); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowHistoryNotice($"Old live history could not be removed: {ex.Message}");
        }

        try
        {
            if (!_historyPreferences.KeepAcrossRestarts)
            {
                await QueueLiveHistoryDeleteAsync();
                return [];
            }
            var recovered = await _liveHistoryStore.LoadAsync(TimeSpan.FromMinutes(_historyPreferences.RetentionMinutes));
            return _historyPreferences.KeepAcrossRestarts ? recovered : [];
        }
        catch (Exception ex) when (IsLocalArchiveLoadError(ex))
        {
            ShowHistoryNotice($"Live history could not be recovered: {ex.Message}");
            return [];
        }
    }

    private void CheckpointLiveHistory(MonitorSample sample)
    {
        if (!_historyPreferences.KeepAcrossRestarts || Environment.TickCount64 - _lastHistorySave < 30_000 || !_historySaveTask.IsCompleted) return;
        _lastHistorySave = Environment.TickCount64;
        _ = SaveLiveHistoryAsync();
    }

    private async Task SaveLiveHistoryAsync()
    {
        if (!_historyPreferences.KeepAcrossRestarts || _session is null || _liveHistoryStore is null || !_session.HasLiveSample)
        {
            await _historySaveTask;
            return;
        }
        var recording = LinuxIncidentRecording.Capture(_session, null, CaptureMetric.Cpu);
        var store = _liveHistoryStore;
        _historySaveTask = WriteLiveHistoryAsync(_historySaveTask, store, recording);
        await _historySaveTask;
    }

    private async Task WriteLiveHistoryAsync(Task previous, LinuxLiveHistoryStore store, IncidentRecording recording)
    {
        try
        {
            await previous;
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
            UpdateUsageCalendar();
            _lastUsageSave = DateTimeOffset.UtcNow;
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        catch (Exception ex) when (IsUsageArchiveLoadError(ex))
        {
            _usageArchiveError = $"Daily usage archive unavailable: {ex.Message}";
            UsageStatusText.Text = _usageArchiveError;
        }
    }

    private static bool IsUsageArchiveLoadError(Exception error) =>
        IsLocalDataFileError(error) || IsUsageCalendarError(error);

    private static bool IsUsageCalendarError(Exception error) =>
        error is TimeZoneNotFoundException or InvalidTimeZoneException or ArgumentException;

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
        catch (Exception ex) when (IsArchiveFileError(ex))
        {
            _usageSaveTask = Task.CompletedTask;
            _usageArchiveError = $"Daily usage could not be saved: {ex.Message}";
            UsageStatusText.Text = _usageArchiveError;
        }
    }

    private void ShowLatest()
    {
        var sample = _session?.LatestFull;
        if (sample is null)
        {
            UpdateSamplingStatus(null);
            return;
        }
        if (_selectedMoment is null) _current = sample;
        UpdateSamplingStatus(sample);
        ShowDashboardSample(sample);
        if (_pausedChartSamples is null) UpdateLiveChart();
        ShowProcesses();
        ShowConnections();
        ShowHistory();
        ShowUsage();
        RecordServiceReadings(sample);
    }

    private void UpdateSamplingStatus(MonitorSample? sample) =>
        StatusText.Text = SamplingStatus(sample, _session?.Error?.ToString());

    private static string SamplingStatus(MonitorSample? sample, string? error)
    {
        if (sample is null)
            return error is null ? "Waiting for Linux measurements" : $"Sampling unavailable: {error}";
        return $"{sample.Timestamp.ToLocalTime():HH:mm:ss} · {sample.Processes.Count} processes" +
            (error is not null ? $" · partial: {error}" :
                sample.IsGap ? " · waiting for a complete interval" : "");
    }

    private Window? _historyWindow;

    private void ShowHistoryWindow()
    {
        if (_historyWindow is { } existing)
        {
            if (!existing.IsVisible) existing.Show(this);
            existing.Activate();
            return;
        }

        HistoryHost.Children.Remove(HistorySurface);
        HistoryTabs.SelectedItem = RecentTab;
        var window = new Window
        {
            Classes = { "monitorDialog" },
            Title = "LnxMon History",
            Width = 960,
            Height = 700,
            MinWidth = 660,
            MinHeight = 460,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = HistorySurface
        };
        _historyWindow = window;
        window.AddHandler(KeyDownEvent, OnHistoryMarkerKeyDown, RoutingStrategies.Tunnel);
        window.KeyDown += async (_, args) => await OnHistoryWindowKeyDownAsync(window, args);
        window.Closed += (_, _) =>
        {
            window.Content = null;
            _historyWindow = null;
            ReturnToLive();
        };
        window.Show(this);
        _appearance.ApplyPalette(window);
        ShowHistory();
    }

    private async Task OnHistoryWindowKeyDownAsync(Window window, KeyEventArgs args)
    {
        if (args.Key == Key.Escape)
        {
            args.Handled = true;
            window.Close();
            return;
        }
        if (!IsIncidentFileShortcut(args)) return;
        args.Handled = true;
        if (args.Key == Key.O) await OpenIncidentAsync();
        else await SaveIncidentAsync();
    }

    private static bool IsIncidentFileShortcut(KeyEventArgs args) =>
        args.KeyModifiers == KeyModifiers.Control && args.Key is Key.O or Key.S;

    private void OnHistoryMarkerKeyDown(object? sender, KeyEventArgs args)
    {
        if (args.KeyModifiers == KeyModifiers.Control && args.Key is Key.Left or Key.Right)
            args.Handled |= TryStepFocusedHistoryMarker(args.Key == Key.Left);
    }

    private bool TryStepFocusedHistoryMarker(bool previous)
    {
        if (HistoryList.IsKeyboardFocusWithin || HistorySlider.IsKeyboardFocusWithin)
            StepChartMarker(HistoryChart, previous, SelectHistoryChartSample);
        else if (TrendList.IsKeyboardFocusWithin)
            StepTrendEvent(previous);
        else
            return false;
        return true;
    }

    private void ShowHistory()
    {
        if (_session is not { } session || !CanShowLiveHistory()) return;
        var samples = session.History.Samples;
        HistoryChart.Samples = samples.ToArray();
        UpdateHistoryLegend();
        HistoryChart.Markers = _captureMarkers.ToArray();
        _updatingHistory = true;
        HistoryList.ItemsSource = samples.Reverse().Select(s => new HistoryRow(s)).ToArray();
        SetHistorySlider(samples.Count, samples.Count - 1);
        _updatingHistory = false;
        HistoryStatusText.Text = LiveHistoryStatus(samples.Count);
    }

    private bool CanShowLiveHistory() =>
        _historyWindow is not null && !TrendsVisible && _selectedMoment is null && _openedIncident is null;

    private string LiveHistoryStatus(int count) =>
        _historyNotice is { } notice && DateTimeOffset.UtcNow < _historyNoticeUntil
            ? notice : $"{count} retained · select a moment";

    private void ShowHistoryNotice(string message)
    {
        _historyNotice = message;
        _historyNoticeUntil = DateTimeOffset.UtcNow.AddSeconds(8);
        HistoryStatusText.Text = message;
        if (SavedIncidentsVisible) SavedIncidentsStatus.Text = message;
    }

    private void SelectHistory()
    {
        if (_updatingHistory || HistoryList.SelectedItem is not HistoryRow row) return;
        _updatingHistory = true;
        SetHistorySlider(HistoryList.ItemCount, HistoryList.ItemCount - 1 - HistoryList.SelectedIndex);
        _updatingHistory = false;
        InspectSample(row.Sample);
    }

    private void InspectSample(MonitorSample sample)
    {
        _selectedMoment = sample.MonotonicTimestamp;
        HistoryChart.Selected = LiveChart.Selected = sample;
        HistorySnapshot.Content = HistoryChart.CreateInlineReading(sample);
        HistorySnapshot.IsVisible = true;
        _current = sample;
        ProcessMomentText.Text = $"{(_openedIncident is null ? "Retained" : "Incident")} processes at {sample.Timestamp.ToLocalTime():HH:mm:ss}";
        HistoryStatusText.Text = _openedIncident is null
            ? $"Inspecting {sample.Timestamp.ToLocalTime():HH:mm:ss}; live recording continues"
            : $"{_openedIncidentName} · {sample.Timestamp.ToLocalTime():yyyy-MM-dd HH:mm:ss} · saved incident";
        ReturnLiveButton.IsEnabled = HistoryConnectionsButton.IsEnabled = HistoryJobsButton.IsEnabled = true;
        ServicesRefreshButton.IsEnabled = false;
        ShowServices();
        ShowProcesses();
        ShowConnections();
    }

    private void SetHistorySlider(int count, int selected)
    {
        HistorySlider.IsEnabled = count > 1;
        HistorySlider.Maximum = Math.Max(1, count - 1);
        HistorySlider.Value = Math.Max(0, selected);
    }

    private void ReturnToLive()
    {
        ResumeFromLiveChartSnapshot();
        _openedIncident = null;
        _openedActivity = IncidentActivity.Empty;
        _openedConnections = [];
        _openedTraffic.Clear();
        _openedIncidentName = null;
        _selectedMoment = null;
        HistoryChart.Selected = LiveChart.Selected = null;
        HistorySnapshot.IsVisible = false;
        HistorySnapshot.Content = null;
        _current = _session?.LatestFull;
        if (_current is { } live) ShowDashboardSample(live);
        ProcessMomentText.Text = "Live processes";
        ReturnLiveButton.IsEnabled = HistoryConnectionsButton.IsEnabled = HistoryJobsButton.IsEnabled = false;
        ServicesRefreshButton.IsEnabled = !_servicesLoading && !_serviceActionRunning;
        UseLiveServiceManager();
        ShowServices();
        ShowProcesses();
        ShowConnections();
        ShowHistory();
    }

    private void ResumeFromLiveChartSnapshot()
    {
        if (!_liveChartSnapshot) return;
        _liveChartSnapshot = false;
        if (_pausedChartSamples is not null) SetChartPaused(false);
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
        if (PrepareIncidentSave() is not { } incident) return;
        var path = await PickIncidentSavePathAsync();
        if (path is not null) await WriteSavedIncidentAsync(path, incident.Recording, incident.Activity);
    }

    private (IncidentRecording Recording, IncidentActivity Activity)? PrepareIncidentSave()
    {
        if (_session is not { } session) return null;
        try
        {
            if (_openedIncident is { } opened)
                return (ReselectIncident(opened), _openedActivity);

            var sample = _selectedMoment is null ? null : _current;
            var recording = LinuxIncidentRecording.Capture(session, sample, SelectedIncidentMetric());
            return (recording, CaptureActivity(session, recording));
        }
        catch (InvalidOperationException ex)
        {
            ShowHistoryNotice(ex.Message);
            return null;
        }
    }

    private IncidentRecording ReselectIncident(IncidentRecording opened)
    {
        var selected = HistoryList.SelectedItem is HistoryRow row
            ? Array.FindIndex(opened.Observations, item => SampleKey.Of(item.Sample) == SampleKey.Of(row.Sample))
            : opened.SelectedIndex;
        return opened with
        {
            SelectedIndex = selected,
            Metric = SelectedIncidentMetric(),
            Trigger = selected == opened.SelectedIndex ? opened.Trigger : null
        };
    }

    private async Task<string?> PickIncidentSavePathAsync()
    {
        var file = await (_historyWindow ?? this).StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save LnxMon incident",
            SuggestedFileName = $"LnxMon-Incident-{DateTime.Now:yyyyMMdd-HHmmss}.lnxincident",
            DefaultExtension = "lnxincident",
            FileTypeChoices = [new FilePickerFileType("LnxMon incident") { Patterns = ["*.lnxincident"] }]
        });
        if (file is null) return null;
        var path = file.TryGetLocalPath();
        if (path is null) ShowHistoryNotice("Choose a local file for the incident.");
        return path;
    }

    private async Task WriteSavedIncidentAsync(string path, IncidentRecording recording, IncidentActivity activity)
    {
        try
        {
            await Task.Run(() => DesktopIncidentFile.Save(path, recording, activity));
            ShowHistoryNotice($"Saved {recording.Observations.Length} observations to {Path.GetFileName(path)}");
            await RememberIncidentAsync(path);
            await RefreshSavedIncidentsAsync();
        }
        catch (Exception ex) when (IsLocalDataFileError(ex))
        {
            ShowHistoryNotice($"Incident save failed: {ex.Message}");
        }
    }

    private static bool IsLocalDataFileError(Exception error) =>
        IsIncidentIndexIoError(error) || error is InvalidDataException or System.Text.Json.JsonException;

    private async Task OpenIncidentAsync()
    {
        var files = await (_historyWindow ?? this).StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open LnxMon incident",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("LnxMon incident") { Patterns = ["*.lnxincident"] }]
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (path is not null) await OpenIncidentFileAsync(path, remember: true);
    }

    private async Task OpenIncidentFileAsync(string path, bool remember = false)
    {
        var historyWindow = _historyWindow;
        try
        {
            var (recording, activity) = await Task.Run(() => DesktopIncidentFile.Load(path));
            if (ApplyLoadedIncident(path, recording, activity, historyWindow) && remember)
                await RememberIncidentAsync(path);
        }
        catch (Exception ex) when (IsLocalArchiveLoadError(ex))
        {
            ShowHistoryNotice($"Incident open failed: {ex.Message}");
        }
    }

    private bool ApplyLoadedIncident(string path, IncidentRecording recording, IncidentActivity activity, Window? historyWindow)
    {
        if (recording.Observations.Length == 0)
        {
            ShowHistoryNotice("This incident has no observations.");
            return false;
        }
        if (_historyWindow != historyWindow || _stopping.IsCancellationRequested) return false;

        LoadIncidentActivity(recording, activity);
        _openedIncident = recording;
        _openedIncidentName = Path.GetFileName(path);
        HistoryTabs.SelectedItem = RecentTab;
        IncidentMetricBox.SelectedIndex = IncidentMetricIndex(recording.Metric);
        ShowIncidentSamples(recording);
        if (recording.Trigger is { } trigger)
            ShowHistoryNotice($"Saved trigger: {trigger.Metric} {trigger.Value:0.##} · limit {trigger.Threshold:0.##} · {trigger.HoldSeconds} samples");
        return true;
    }

    private static int IncidentMetricIndex(CaptureMetric metric) => metric switch
    {
        CaptureMetric.Memory => 1,
        CaptureMetric.PrimaryDisk => 2,
        CaptureMetric.SecondaryDisk => 3,
        CaptureMetric.Network => 4,
        _ => 0
    };

    private void ShowIncidentSamples(IncidentRecording recording)
    {
        var samples = recording.Observations.Select(observation => observation.Sample).ToArray();
        var rows = samples.Reverse().Select(sample => new HistoryRow(sample)).ToArray();
        HistoryChart.Samples = samples;
        UpdateHistoryLegend();
        HistoryChart.Markers = recording.Trigger is null ? [] : [samples[recording.SelectedIndex]];
        _updatingHistory = true;
        HistoryList.ItemsSource = rows;
        HistoryList.SelectedItem = rows[samples.Length - 1 - recording.SelectedIndex];
        _updatingHistory = false;
        SelectHistory();
    }

    private static bool IsLocalArchiveLoadError(Exception error) =>
        IsLocalDataFileError(error) || error is OverflowException or ArgumentException;

    private void UpdateUsageCalendar()
    {
        if (_usageArchive is not { } archive) return;
        var today = archive.CalendarDate(DateTimeOffset.Now).ToDateTime(TimeOnly.MinValue);
        UsageDatePicker.DisplayDateEnd = today;
        UsageDatePicker.DisplayDateStart = today.AddDays(-34);
        if (UsageDatePicker.SelectedDate is not { } selected || selected < UsageDatePicker.DisplayDateStart || selected > today)
            UsageDatePicker.SelectedDate = today;
    }

    private (UsagePeriod Period, double ObservedSeconds)? SelectedArchiveUsage()
    {
        if (_usageArchive is not { } archive || _usagePeriod <= 0) return null;
        var end = SelectedUsageEnd(archive.CalendarDate(DateTimeOffset.Now));
        return archive.Query(_usagePeriod == 1 ? end : end.AddDays(-6), end);
    }

    private DateOnly SelectedUsageEnd(DateOnly today)
    {
        var end = UsageDatePicker.SelectedDate is { } date ? DateOnly.FromDateTime(date) : today;
        return end > today || end < today.AddDays(-34) ? today : end;
    }

    private void ShowUsage()
    {
        if (_session is not { } session) return;

        var usage = _usagePeriod == 0 ? SessionUsage(session.Usage) : ArchiveUsage();
        UsageStatusText.Text = UsageStatus(usage.Status);
        ShowUsageRows(usage);
    }

    private sealed record UsageDisplay(IReadOnlyList<AppUsage> Apps, long Busy, long Unattributed, bool Live, string Status);

    private static UsageDisplay SessionUsage(UsageLedger ledger)
    {
        var apps = ledger.Apps;
        return new(apps, ledger.MachineBusyTicks, ledger.NotAttributedCpuTicks, true,
            $"{apps.Count} apps · session since {ledger.Since:t}");
    }

    private UsageDisplay ArchiveUsage()
    {
        UpdateUsageCalendar();
        if (SelectedArchiveUsage() is not { } usage)
            return new([], 0, 0, false, _usageArchiveError ?? "Daily usage archive unavailable");

        var (period, observedSeconds) = usage;
        return new(period.Apps, period.MachineBusyTicks, period.NotAttributedTicks, false,
            $"{period.Apps.Count} apps · {TimeSpan.FromSeconds(Math.Floor(observedSeconds)):g} observed");
    }

    private string UsageStatus(string status) =>
        _usageArchiveError is not null && _usageArchive is not null ? $"{status} · {_usageArchiveError}" : status;

    private void ShowUsageRows(UsageDisplay usage)
    {
        var query = ActivityQuery;
        var filtered = usage.Apps.Where(app => UsageAppMatches(app, query));
        var sorted = SortUsageRows(filtered);
        var observedGpuSeconds = usage.Apps.Sum(app => app.GpuSeconds ?? 0);
        UsageRow BuildRow(AppUsage app) => CreateUsageRow(app, usage, observedGpuSeconds);

        var rows = sorted.Take(ActivityLimit).Select(BuildRow).ToArray();
        UsageUnattributedCpu.Text = usage.Busy > 0 ? $"{TimeSpan.FromTicks(usage.Unattributed):g}" : "—";
        UsageUnattributedShare.Text = Share(usage.Unattributed, usage.Busy);
        ReplaceActivityRows(UsageList, rows, row => row.Key, usage.Apps.Select(BuildRow));
    }

    private bool UsageAppMatches(AppUsage app, string query) =>
        (UsageAppsOnlyBox.IsChecked != true || IsDesktopApplication(app.ImagePath)) &&
        (app.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || app.ImagePath.Contains(query, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<AppUsage> SortUsageByCpu(IEnumerable<AppUsage> apps) => apps.OrderByDescending(app => app.CpuTicks);
    private static IEnumerable<AppUsage> SortUsageByGpu(IEnumerable<AppUsage> apps) => apps.OrderByDescending(app => app.GpuSeconds);

    private static readonly Func<IEnumerable<AppUsage>, IEnumerable<AppUsage>>[] UsageSorts =
    [
        SortUsageByCpu,
        apps => apps.OrderByDescending(app => app.IoBytes),
        apps => apps.OrderByDescending(app => app.LastActive?.Timestamp),
        apps => apps.OrderByDescending(app => app.Name, StringComparer.OrdinalIgnoreCase),
        SortUsageByCpu,
        apps => apps.OrderByDescending(app => app.Lifetimes),
        SortUsageByGpu,
        SortUsageByGpu
    ];

    private IEnumerable<AppUsage> SortUsageRows(IEnumerable<AppUsage> rows)
    {
        const int sortByName = 3;
        var index = UsageSortBox.SelectedIndex;
        if (index == sortByName && SortAscending(UsageSortBox))
            return rows.OrderBy(app => app.Name, StringComparer.OrdinalIgnoreCase);
        return (UsageSorts.ElementAtOrDefault(index) ?? SortUsageByCpu)(rows);
    }

    private static UsageRow CreateUsageRow(AppUsage app, UsageDisplay usage, double observedGpuSeconds) =>
        new(app.Key, app.Name, app.ImagePath, $"{TimeSpan.FromTicks(app.CpuTicks):g}", Share(app.CpuTicks, usage.Busy),
            Size((ulong)Math.Max(0, app.IoBytes)), UsageProcessCount(app, usage.Live), UsageLastActive(app, usage.Live),
            app.GpuSeconds is { } seconds ? $"{seconds:0.##} s" : "—",
            Percent(observedGpuSeconds > 0 ? 100 * app.GpuSeconds / observedGpuSeconds : null));

    private static string UsageProcessCount(AppUsage app, bool live) =>
        live ? $"{app.Lifetimes} ({app.Running})" : $"{app.Lifetimes}";

    private static string UsageLastActive(AppUsage app, bool live) =>
        app.LastActive?.Timestamp.ToLocalTime().ToString(live ? "T" : "g") ?? "—";

    private static bool IsDesktopApplication(string executable) => DesktopApplications.Contains(executable);

    private static string Share(long ticks, long busy) => Percent(busy > 0 ? 100d * ticks / busy : null);

    private sealed record UsageRow(string Key, string Name, string Path, string Cpu, string Share, string Io,
        string Processes, string LastActive, string GpuTime, string GpuShare);

    private async Task RefreshStartupAsync()
    {
        if (!CanRefreshStartup()) return;
        _startupLoading = true;
        StartupRefreshButton.IsEnabled = false;
        StartupSourceBox.IsEnabled = false;
        try
        {
            await ReadStartupSourceAsync(_startupSource);
            if (!_stopping.IsCancellationRequested) ShowStartup();
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        finally
        {
            _startupLoading = false;
            StartupRefreshButton.IsEnabled = true;
            StartupSourceBox.IsEnabled = true;
        }
    }

    private bool CanRefreshStartup()
    {
        if (_startupLoading) return false;
        if (OperatingSystem.IsLinux()) return !_stopping.IsCancellationRequested;
        ToolTip.SetTip(StartupStatusLabel, "Linux desktop startup inventory requires Linux");
        return false;
    }

    private async Task ReadStartupSourceAsync(int source)
    {
        ToolTip.SetTip(StartupStatusLabel, source == 0 ? "Reading XDG autostart entries…" : "Reading systemd enablement…");
        if (source == 0)
            _startupInventory = await Task.Run(() => LinuxStartupInventory.Scan(StartupEnvironment.Current()));
        else
            _startupUnits = await LinuxServiceInventory.ReadStartupUnitsAsync(source == 2, _stopping.Token);
    }

    private void ShowStartup()
    {
        var rows = _startupSource > 0 ? ReadStartupUnitRows() : ReadStartupEntryRows();
        if (rows is null) return;
        var query = ActivityQuery;
        var filtered = rows.Where(row => IncludesStartupState(row) && MatchesStartupQuery(row, query));
        var key = StartupSortKey(StartupSortBox.SelectedIndex);
        var sorted = SortAscending(StartupSortBox) ? filtered.OrderBy(key, StringComparer.OrdinalIgnoreCase)
            : filtered.OrderByDescending(key, StringComparer.OrdinalIgnoreCase);
        ReplaceActivityRows(StartupList, sorted.Take(ActivityLimit).ToArray(), row => (row.Key, row.Scope), rows);
    }

    private static Func<StartupRow, string> StartupSortKey(int selectedIndex) => selectedIndex switch
    {
        1 => row => row.State,
        2 => row => row.Scope,
        3 => row => row.CommandOrDetails,
        _ => row => row.Name
    };

    private StartupRow[]? ReadStartupUnitRows()
    {
        if (_startupUnits is not { } units) return null;
        var scope = _startupSource == 1 ? "System" : "User";
        ToolTip.SetTip(StartupStatusLabel, units.Error ?? $"{units.Units.Count} installed units · " +
            $"{units.Units.Count(unit => IsStartupUnitEnabled(unit.Enablement))} enabled");
        return units.Units.Select(unit => new StartupRow(unit.Unit, unit.Unit, unit.Enablement,
            scope, "", "", IsStartupUnitEnabled(unit.Enablement))).ToArray();
    }

    private StartupRow[]? ReadStartupEntryRows()
    {
        if (_startupInventory is not { } inventory) return null;
        ToolTip.SetTip(StartupStatusLabel, $"{inventory.Entries.Count} effective XDG entries · " +
            $"{inventory.Entries.Count(entry => entry.State == StartupState.Enabled)} enabled" +
            (inventory.Complete ? "" : $" · partial ({inventory.UnreadableFiles} unreadable files or directory limits)"));
        return inventory.Entries.Select(entry => new StartupRow(entry.FileName, entry.Name, entry.State.ToString(),
            entry.Scope, entry.Reason, entry.Path, entry.State == StartupState.Enabled, entry.Command)).ToArray();
    }

    private static bool IsStartupUnitEnabled(string state) => state is "enabled" or "enabled-runtime";

    private bool IncludesStartupState(StartupRow row) =>
        StartupStateBox.SelectedIndex == 0 || row.Enabled == (StartupStateBox.SelectedIndex == 1);

    private static bool MatchesStartupQuery(StartupRow row, string query) =>
        row.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        row.Key.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        row.CommandOrDetails.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        row.Details.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        row.State.Contains(query, StringComparison.OrdinalIgnoreCase);

    private sealed record StartupRow(string Key, string Name, string State, string Scope, string Details, string Path,
        bool Enabled, string Command = "")
    {
        public bool HasDistinctKey => !string.Equals(Key, Name, StringComparison.Ordinal);
        public string CommandOrDetails => Command.Length > 0 ? Command : Details;
    }

    private async Task ExportAsync(CsvExportKind kind)
    {
        var write = PrepareCsvExport(kind);
        if (write is null) return;

        var path = await PickCsvExportPathAsync(ExportKindLabel(kind));
        if (path is not null) await WriteCsvExportAsync(path, kind, write);
    }

    private Action<string>? PrepareCsvExport(CsvExportKind kind)
    {
        if (_session is not { } session || !IncidentSupportsExport(kind)) return null;

        var usage = ArchiveUsageForExport(kind);
        if (!UsageSupportsExport(kind, usage)) return null;
        return CaptureCsvWriter(session, kind, usage);
    }

    private UsagePeriod? ArchiveUsageForExport(CsvExportKind kind) =>
        kind == CsvExportKind.UsageTotals ? SelectedArchiveUsage()?.Period : null;

    private bool IncidentSupportsExport(CsvExportKind kind)
    {
        if (_openedIncident is null || kind != CsvExportKind.Connections || _openedConnections.Length != 0)
            return true;
        StatusText.Text = "This incident does not contain connection observations.";
        return false;
    }

    private bool UsageSupportsExport(CsvExportKind kind, UsagePeriod? usage)
    {
        if (kind != CsvExportKind.UsageTotals || _usagePeriod <= 0 || usage is not null)
            return true;
        StatusText.Text = _usageArchiveError ?? "The selected Usage period is unavailable.";
        return false;
    }

    private Action<string> CaptureCsvWriter(MonitorSession session, CsvExportKind kind, UsagePeriod? usage)
    {
        var samples = _openedIncident is { } incident
            ? incident.Observations.Select(observation => observation.Sample).ToArray()
            : session.History.Samples.ToArray();
        var connections = _openedIncident is null ? session.Connections.Captures.ToArray() : _openedConnections;
        var apps = session.Usage.Apps.ToArray();
        var since = session.Usage.Since;
        var busy = session.Usage.MachineBusyTicks;
        var unattributed = session.Usage.NotAttributedCpuTicks;
        return path => CsvExport.Write(path, kind, samples, apps, since, busy, unattributed,
            connections: connections, usagePeriod: usage);
    }

    private string ExportKindLabel(CsvExportKind kind) => kind == CsvExportKind.UsageTotals ? _usagePeriod switch
    {
        1 => "Usage-Day",
        2 => "Usage-7Days",
        _ => "Usage-Session"
    } : kind.ToString();

    private async Task<string?> PickCsvExportPathAsync(string kindLabel)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export LnxMon CSV",
            SuggestedFileName = $"LnxMon-{kindLabel}-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            DefaultExtension = "csv",
            FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }]
        });
        if (file is null) return null;
        var path = file.TryGetLocalPath();
        if (path is null) StatusText.Text = "Choose a local file for export.";
        return path;
    }

    private async Task WriteCsvExportAsync(string path, CsvExportKind kind, Action<string> write)
    {
        try
        {
            await Task.Run(() => write(path));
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
        var history = ProcessHistory();
        var rows = RankedProcesses(sample, history, grouped);
        var available = AvailableProcessRows(sample, rows, grouped);
        var visible = VisibleProcessRows(available);
        var trails = BuildProcessTrails(visible, grouped, ProcessTrailSamples(history, sample));
        for (var index = 0; index < visible.Length; index++) visible[index] = visible[index] with { Trail = trails[index] };

        ShowProcessMoment(sample, visible.Length);
        ReplaceProcessRows(visible, available, grouped);
        ShowProcessDetails();
    }

    private ProcessSort SelectedProcessSort() => _processSort switch
    {
        1 => ProcessSort.Memory,
        2 => ProcessSort.Io,
        4 => ProcessSort.Threads,
        5 => ProcessSort.Gpu,
        _ => ProcessSort.Cpu
    };

    private IReadOnlyList<MonitorSample> ProcessHistory()
    {
        if (_openedIncident is { } incident) return incident.Observations.Select(row => row.Sample).ToArray();
        return _session?.History.Samples ?? [];
    }

    private static List<MonitorSample> ProcessRankingWindow(IReadOnlyList<MonitorSample> history, MonitorSample sample)
    {
        var window = history.Where(observation => IsAtOrBeforeProcessSample(observation, sample)).TakeLast(6).ToList();
        if (window.Count > 0 && window[^1].MonotonicTimestamp == sample.MonotonicTimestamp) window[^1] = sample;
        else window.Add(sample);
        return window;
    }

    private static bool IsAtOrBeforeProcessSample(MonitorSample observation, MonitorSample sample) =>
        sample.MonotonicTimestamp > 0 ? observation.MonotonicTimestamp <= sample.MonotonicTimestamp : observation.Timestamp <= sample.Timestamp;

    private ProcessUsage[] RankedProcesses(MonitorSample sample, IReadOnlyList<MonitorSample> history, bool grouped)
    {
        var window = ProcessRankingWindow(history, sample);
        var ranked = ProcessRanking.Rank(window, sort: SelectedProcessSort(), grouped: grouped, includeInactive: true,
            identityPolicy: ProcessIdentityPolicy.ExactPaths).Processes;
        if (ranked.Count == 0) return FallbackProcesses(sample, grouped).ToArray();
        return CurrentRankedProcesses(sample, ranked, grouped).ToArray();
    }

    private static IEnumerable<ProcessUsage> CurrentRankedProcesses(MonitorSample sample, IEnumerable<ProcessUsage> ranked, bool grouped)
    {
        if (!grouped) return ranked.Where(process => sample.Processes.Any(live => live.Identity == process.Identity));
        var groups = sample.Processes.Select(process => ProcessRanking.GroupKey(process, ProcessIdentityPolicy.ExactPaths))
            .ToHashSet(StringComparer.Ordinal);
        return ranked.Where(process => groups.Contains(ProcessRanking.GroupKey(process, ProcessIdentityPolicy.ExactPaths)));
    }

    private IEnumerable<ProcessRow> AvailableProcessRows(MonitorSample sample, ProcessUsage[] activeRows, bool grouped)
    {
        var pinned = _pins.Resolve(sample, activeRows, grouped, _selectedMoment is not null);
        return pinned.Select(pin => new ProcessRow(pin.Usage, true, pin.State))
            .Concat(activeRows.Where(process => !_pins.Contains(process, grouped)).Select(process => new ProcessRow(process, false, null)));
    }

    private ProcessRow[] VisibleProcessRows(IEnumerable<ProcessRow> available)
    {
        var display = available;
        var query = ActivityQuery;
        if (!string.IsNullOrEmpty(query)) display = display.Where(row => ProcessMatches(row, query));
        if (_processSort == 3) display = SortProcessNames(display);
        if (ProcessAppsOnlyBox.IsChecked == true) display = display.Where(row => IsDesktopApplication(row.Usage.ImagePath));
        if (PinnedProcessesBox.IsChecked == true) display = display.Where(row => row.Pinned);
        var limit = ActivityLimit;
        var unpinned = 0;
        return display.Where(row => row.Pinned || unpinned++ < limit).ToArray();
    }

    private static bool ProcessMatches(ProcessRow row, string query) =>
        row.Usage.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
        row.Usage.ProcessId.ToString().Contains(query, StringComparison.Ordinal) ||
        row.Usage.ImagePath.Contains(query, StringComparison.OrdinalIgnoreCase);

    private IEnumerable<ProcessRow> SortProcessNames(IEnumerable<ProcessRow> rows)
    {
        var pinned = rows.OrderByDescending(row => row.Pinned);
        return SortAscending(ProcessSortBox) ? pinned.ThenBy(row => row.Usage.Name, StringComparer.OrdinalIgnoreCase)
            : pinned.ThenByDescending(row => row.Usage.Name, StringComparer.OrdinalIgnoreCase);
    }

    private static List<MonitorSample> ProcessTrailSamples(IReadOnlyList<MonitorSample> history, MonitorSample sample)
    {
        var samples = history.Where(observation => observation.Timestamp <= sample.Timestamp).TakeLast(29).ToList();
        if (samples.Count == 0 || SampleKey.Of(samples[^1]) != SampleKey.Of(sample)) samples.Add(sample);
        else samples[^1] = sample;
        return samples;
    }

    private void ShowProcessMoment(MonitorSample sample, int shown)
    {
        var threadCount = sample.Processes.Sum(process => process.ThreadCount ?? 0);
        ProcessMomentText.Text = $"{shown}/{sample.Processes.Count} processes" +
            (threadCount > 0 ? $" · {threadCount} threads" : "") +
            (_selectedMoment is not null ? $" · {sample.Timestamp.ToLocalTime():T}" : "");
    }

    private void ReplaceProcessRows(ProcessRow[] visible, IEnumerable<ProcessRow> available, bool grouped)
    {
        _updatingProcesses = true;
        _replacingActivityRows = true;
        try
        {
            ProcessList.ItemsSource = visible;
            ProcessList.SelectedItem = visible.FirstOrDefault(row => _processSelection.Contains(row.Usage, grouped));
            _selectedProcessRow = ProcessList.SelectedItem as ProcessRow ??
                available.FirstOrDefault(row => _processSelection.Contains(row.Usage, grouped));
        }
        finally
        {
            _updatingProcesses = false;
            _replacingActivityRows = false;
        }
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
            _selectedProcessRow = row;
            _processSelection.Select(row.Usage, GroupProcessesBox.IsChecked == true);
            UpdateProcessRetention();
        }
        ShowProcessDetails();
    }

    private void OnProcessRowPinClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (sender is Button { DataContext: ProcessRow row }) ToggleProcessPin(row);
    }

    private void ToggleProcessPin(ProcessRow row)
    {
        _pins.Toggle(row.Usage, GroupProcessesBox.IsChecked == true);
        SavePreferences();
        UpdateProcessRetention();
        ShowProcesses();
    }

    private void UpdateProcessRetention()
    {
        var pinned = _pins.RetentionSnapshot();
        var selected = _processSelection.RetentionSnapshot();
        var serviceHosts = _latestServiceSnapshots
            .SelectMany(snapshot => snapshot?.Inventory.Services ?? [])
            .Select(service => service.MainProcess).OfType<ProcessLifetimeIdentity>().ToHashSet();
        Func<ProcessUsage, bool>? retain = pinned is null && selected is null && serviceHosts.Count == 0
            ? null : process => pinned?.Invoke(process) == true || selected?.Invoke(process) == true ||
                serviceHosts.Contains(process.Identity);
        Volatile.Write(ref _retainProcesses, retain);
    }

    private void ShowProcessDetails() => RefreshActivityActions();

    private static double?[][] BuildProcessTrails(ProcessRow[] rows, bool grouped, IReadOnlyList<MonitorSample> samples)
    {
        var trails = rows.Select(_ => new double?[samples.Count]).ToArray();
        if (rows.Length == 0) return trails;

        if (grouped)
            FillGroupedTrails(trails, rows, samples);
        else
            FillIndividualTrails(trails, rows, samples);
        return trails;
    }

    private static void FillGroupedTrails(double?[][] trails, ProcessRow[] rows, IReadOnlyList<MonitorSample> samples)
    {
        var indices = rows.Select((row, index) => (Key: ProcessRanking.GroupKey(row.Usage, ProcessIdentityPolicy.ExactPaths), index))
            .ToDictionary(pair => pair.Key, pair => pair.index, StringComparer.Ordinal);
        for (var time = 0; time < samples.Count; time++)
        {
            var sample = samples[time];
            if (!sample.IsGap) AddGroupedTrailSample(trails, indices, sample, time);
        }
    }

    private static void AddGroupedTrailSample(double?[][] trails, Dictionary<string, int> indices, MonitorSample sample,
        int time)
    {
        var incomplete = new HashSet<int>();
        foreach (var process in sample.Processes)
        {
            var key = ProcessRanking.GroupKey(process, ProcessIdentityPolicy.ExactPaths);
            if (!indices.TryGetValue(key, out var index)) continue;
            AddGroupedTrailReading(trails, incomplete, process, index, time);
        }
        foreach (var index in incomplete) trails[index][time] = null;
    }

    private static void AddGroupedTrailReading(double?[][] trails, HashSet<int> incomplete, ProcessUsage process,
        int index, int time)
    {
        if (process.ObservedCpuPercent is { } cpu) trails[index][time] = (trails[index][time] ?? 0) + cpu;
        else incomplete.Add(index);
    }

    private static void FillIndividualTrails(double?[][] trails, ProcessRow[] rows, IReadOnlyList<MonitorSample> samples)
    {
        var indices = rows.Select((row, index) => (row.Usage.Identity, index))
            .ToDictionary(pair => pair.Identity, pair => pair.index);
        for (var time = 0; time < samples.Count; time++)
        {
            var sample = samples[time];
            if (sample.IsGap) continue;
            foreach (var process in sample.Processes)
                if (indices.TryGetValue(process.Identity, out var index)) trails[index][time] = process.ObservedCpuPercent;
        }
    }

    private sealed record ProcessRow(ProcessUsage Usage, bool Pinned, PinnedProcessState? State)
    {
        public IReadOnlyList<double?> Trail { get; init; } = [];
        public string PinAction => Pinned ? $"Unpin {Usage.Name}" : $"Pin {Usage.Name}";
        public string Cpu => Percent(Usage.ObservedCpuPercent);
        public string Gpu => Percent(Usage.GpuPercent);
        public string Memory => Size(Usage.WorkingSetBytes);
        public string Io => Rate(Usage.IoBytesPerSecond);
        public string Threads => Usage.ThreadCount?.ToString() ?? "—";
        public string Subtitle => (Usage.MemberCount > 1 ? $"{Usage.MemberCount} processes" : $"PID {Usage.ProcessId}") +
            (State is { } state && state != PinnedProcessState.Present ? $" · {state}" : "");
    }

    internal static string Percent(double? value) => value is null ? "—" : $"{value:0.#}%";
    internal static string Rate(double? value) => value is null ? "—" : $"{Size((ulong)Math.Max(0, value.Value))}/s";
    internal static string Size(ulong? bytes)
    {
        if (bytes is null) return "—";
        double value = bytes.Value;
        var unit = 0;
        while (value >= 1024 && unit < 4) { value /= 1024; unit++; }
        return $"{value:0.#} {new[] { "B", "KiB", "MiB", "GiB", "TiB" }[unit]}";
    }

    private sealed record HistoryRow(MonitorSample Sample)
    {
        public string Time => Sample.Timestamp.ToLocalTime().ToString("HH:mm:ss");
        public string Cpu => Percent(Sample.TotalCpuPercent);
        public string Memory => Size(Sample.Resources.UsedMemoryBytes);
        public string Disk => Percent(Sample.Resources.DiskActivePercent);
        public string Receive => Rate(Sample.Resources.ReceiveBytesPerSecond);
    }
}
