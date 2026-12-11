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
            if (OperatingSystem.IsLinux()) await LoadPreferencesAsync();
            if (_stopping.IsCancellationRequested) return;
            if (OperatingSystem.IsLinux()) await LoadUsageArchiveAsync();
            if (_stopping.IsCancellationRequested) return;
            var recovered = OperatingSystem.IsLinux() ? await LoadLiveHistoryAsync() : [];
            if (OperatingSystem.IsLinux() && !_stopping.IsCancellationRequested) await LoadTrendsAsync();
            if (_stopping.IsCancellationRequested) return;
            StartMonitoring(recovered);
            _ = CheckUpdatesIfDueAsync();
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

    private async Task ShowGuideAsync()
    {
        var destination = await new HelpWindow().ShowDialog<GuideDestination?>(this);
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
            case GuideDestination.Appearance:
                await OpenPreferencesAsync(section: PreferenceSection.Appearance);
                break;
            case GuideDestination.Devices:
                await OpenPreferencesAsync(section: PreferenceSection.Devices);
                break;
            case GuideDestination.Captures:
                await OpenPreferencesAsync(capture: true);
                break;
            case GuideDestination.Hardware:
                await new HardwareInfoWindow(() => _session?.LatestFull, _appearance.Temperature).ShowDialog(this);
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
        ShowHistory();
        _session.Recorded += ShowLatest;
        _session.LiveSampleRecorded += RecordChartSample;
        _session.LiveSampleRecorded += RecordUsage;
        _session.LiveSampleRecorded += RecordServiceActivity;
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
            if (!_historyPreferences.KeepAcrossRestarts)
            {
                await QueueLiveHistoryDeleteAsync();
                return [];
            }
            var recovered = await _liveHistoryStore.LoadAsync(TimeSpan.FromMinutes(_historyPreferences.RetentionMinutes));
            return _historyPreferences.KeepAcrossRestarts ? recovered : [];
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
        StatusText.Text = $"{sample.Timestamp.ToLocalTime():HH:mm:ss} · {sample.Processes.Count} processes" +
                          (_session.Error is { } error ? $" · partial: {error}" :
                              sample.IsGap ? " · waiting for a complete interval" : "");
        ShowDashboardSample(sample);
        if (_pausedChartSamples is null) UpdateLiveChart();
        ShowProcesses();
        ShowConnections();
        ShowHistory();
        ShowUsage();
        RecordServiceReadings(sample);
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
        window.AddHandler(KeyDownEvent, (_, args) =>
        {
            if (args.KeyModifiers != KeyModifiers.Control || args.Key is not (Key.Left or Key.Right)) return;
            var previous = args.Key == Key.Left;
            if (HistoryList.IsKeyboardFocusWithin || HistorySlider.IsKeyboardFocusWithin)
                StepChartMarker(HistoryChart, previous, SelectHistoryChartSample);
            else if (TrendList.IsKeyboardFocusWithin)
                StepTrendEvent(previous);
            else return;
            args.Handled = true;
        }, RoutingStrategies.Tunnel);
        window.KeyDown += async (_, args) =>
        {
            if (args.Key == Key.Escape)
            {
                args.Handled = true;
                window.Close();
            }
            else if (args.KeyModifiers == KeyModifiers.Control && args.Key is Key.O or Key.S)
            {
                args.Handled = true;
                if (args.Key == Key.O) await OpenIncidentAsync();
                else await SaveIncidentAsync();
            }
        };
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

    private void ShowHistory()
    {
        if (_historyWindow is null || TrendsVisible || _session is null || _selectedMoment is not null || _openedIncident is not null) return;
        var samples = _session.History.Samples;
        HistoryChart.Samples = samples.ToArray();
        HistoryChart.Markers = _captureMarkers.ToArray();
        _updatingHistory = true;
        HistoryList.ItemsSource = samples.Reverse().Select(s => new HistoryRow(s)).ToArray();
        SetHistorySlider(samples.Count, samples.Count - 1);
        _updatingHistory = false;
        HistoryStatusText.Text = _historyNotice is { } notice && DateTimeOffset.UtcNow < _historyNoticeUntil
            ? notice : $"{samples.Count} retained · select a moment";
    }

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
        if (_liveChartSnapshot)
        {
            _liveChartSnapshot = false;
            if (_pausedChartSamples is not null) SetChartPaused(false);
        }
        _openedIncident = null;
        _openedActivity = IncidentActivity.Empty;
        _openedConnections = [];
        _openedTraffic.Clear();
        _openedIncidentName = null;
        _selectedMoment = null;
        HistoryChart.Selected = LiveChart.Selected = null;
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
        IncidentActivity activity;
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
                activity = _openedActivity;
            }
            else
            {
                recording = LinuxIncidentRecording.Capture(_session, _selectedMoment is null ? null : _current, SelectedIncidentMetric());
                activity = CaptureActivity(_session, recording);
            }
        }
        catch (InvalidOperationException ex)
        {
            ShowHistoryNotice(ex.Message);
            return;
        }

        var file = await (_historyWindow ?? this).StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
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
            await Task.Run(() => DesktopIncidentFile.Save(path, recording, activity));
            ShowHistoryNotice($"Saved {recording.Observations.Length} observations to {Path.GetFileName(path)}");
            await RememberIncidentAsync(path);
            await RefreshSavedIncidentsAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                                   System.Text.Json.JsonException)
        {
            ShowHistoryNotice($"Incident save failed: {ex.Message}");
        }
    }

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
            if (recording.Observations.Length == 0)
            {
                ShowHistoryNotice("This incident has no observations.");
                return;
            }
            if (_historyWindow != historyWindow || _stopping.IsCancellationRequested) return;
            LoadIncidentActivity(recording, activity);
            _openedIncident = recording;
            _openedIncidentName = Path.GetFileName(path);
            HistoryTabs.SelectedItem = RecentTab;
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
            HistoryChart.Markers = recording.Trigger is null ? [] : [samples[recording.SelectedIndex]];
            _updatingHistory = true;
            HistoryList.ItemsSource = rows;
            HistoryList.SelectedItem = rows[samples.Length - 1 - recording.SelectedIndex];
            _updatingHistory = false;
            SelectHistory();
            if (recording.Trigger is { } trigger)
                ShowHistoryNotice($"Saved trigger: {trigger.Metric} {trigger.Value:0.##} · limit {trigger.Threshold:0.##} · {trigger.HoldSeconds} samples");
            if (remember) await RememberIncidentAsync(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                                   System.Text.Json.JsonException or OverflowException or ArgumentException)
        {
            ShowHistoryNotice($"Incident open failed: {ex.Message}");
        }
    }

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
        var today = archive.CalendarDate(DateTimeOffset.Now);
        var end = UsageDatePicker.SelectedDate is { } date ? DateOnly.FromDateTime(date) : today;
        if (end > today || end < today.AddDays(-34)) end = today;
        return archive.Query(_usagePeriod == 1 ? end : end.AddDays(-6), end);
    }

    private void ShowUsage()
    {
        if (_session is null) return;
        IReadOnlyList<AppUsage> apps;
        long busy;
        long unattributed;
        var live = _usagePeriod == 0;
        if (!live) UpdateUsageCalendar();
        if (live)
        {
            apps = _session.Usage.Apps;
            busy = _session.Usage.MachineBusyTicks;
            unattributed = _session.Usage.NotAttributedCpuTicks;
            UsageStatusText.Text = $"{apps.Count} apps · session since {_session.Usage.Since:t}";
        }
        else if (SelectedArchiveUsage() is { } usage)
        {
            var (period, observedSeconds) = usage;
            apps = period.Apps;
            busy = period.MachineBusyTicks;
            unattributed = period.NotAttributedTicks;
            UsageStatusText.Text = $"{apps.Count} apps · {TimeSpan.FromSeconds(Math.Floor(observedSeconds)):g} observed";
        }
        else
        {
            apps = [];
            busy = unattributed = 0;
            UsageStatusText.Text = _usageArchiveError ?? "Daily usage archive unavailable";
        }
        if (_usageArchiveError is not null && _usageArchive is not null)
            UsageStatusText.Text += $" · {_usageArchiveError}";
        var query = ActivityQuery;
        var filtered = apps.Where(app => (UsageAppsOnlyBox.IsChecked != true || IsDesktopApplication(app.ImagePath)) &&
            (app.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             app.ImagePath.Contains(query, StringComparison.OrdinalIgnoreCase)));
        var observedGpuSeconds = apps.Sum(app => app.GpuSeconds ?? 0);
        var sorted = UsageSortBox.SelectedIndex switch
        {
            1 => filtered.OrderByDescending(app => app.IoBytes),
            2 => filtered.OrderByDescending(app => app.LastActive?.Timestamp),
            3 => SortAscending(UsageSortBox) ? filtered.OrderBy(app => app.Name, StringComparer.OrdinalIgnoreCase)
                : filtered.OrderByDescending(app => app.Name, StringComparer.OrdinalIgnoreCase),
            5 => filtered.OrderByDescending(app => app.Lifetimes),
            6 or 7 => filtered.OrderByDescending(app => app.GpuSeconds),
            _ => filtered.OrderByDescending(app => app.CpuTicks)
        };
        UsageRow BuildRow(AppUsage app) => new UsageRow(app.Key, app.Name, app.ImagePath,
            $"{TimeSpan.FromTicks(app.CpuTicks):g}", Share(app.CpuTicks, busy),
            Size((ulong)Math.Max(0, app.IoBytes)), live ? $"{app.Lifetimes} ({app.Running})" : $"{app.Lifetimes}",
            app.LastActive?.Timestamp.ToLocalTime().ToString(live ? "T" : "g") ?? "—",
            app.GpuSeconds is { } seconds ? $"{seconds:0.##} s" : "—",
            Percent(observedGpuSeconds > 0 ? 100 * app.GpuSeconds / observedGpuSeconds : null));
        var rows = sorted.Take(ActivityLimit).Select(BuildRow).ToArray();
        UsageUnattributedCpu.Text = busy > 0 ? $"{TimeSpan.FromTicks(unattributed):g}" : "—";
        UsageUnattributedShare.Text = Share(unattributed, busy);
        ReplaceActivityRows(UsageList, rows, row => row.Key, apps.Select(BuildRow));
    }

    private static bool IsDesktopApplication(string executable) => DesktopApplications.Contains(executable);

    private static string Share(long ticks, long busy) => Percent(busy > 0 ? 100d * ticks / busy : null);

    private sealed record UsageRow(string Key, string Name, string Path, string Cpu, string Share, string Io,
        string Processes, string LastActive, string GpuTime, string GpuShare);

    private async Task RefreshStartupAsync()
    {
        if (_startupLoading) return;
        if (!OperatingSystem.IsLinux())
        {
            ToolTip.SetTip(StartupStatusLabel, "Linux desktop startup inventory requires Linux");
            return;
        }
        if (_stopping.IsCancellationRequested) return;
        _startupLoading = true;
        StartupRefreshButton.IsEnabled = false;
        StartupSourceBox.IsEnabled = false;
        var source = _startupSource;
        ToolTip.SetTip(StartupStatusLabel, source == 0 ? "Reading XDG autostart entries…" : "Reading systemd enablement…");
        try
        {
            if (source == 0)
                _startupInventory = await Task.Run(() => LinuxStartupInventory.Scan(StartupEnvironment.Current()));
            else
                _startupUnits = await LinuxServiceInventory.ReadStartupUnitsAsync(source == 2, _stopping.Token);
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

    private void ShowStartup()
    {
        var query = ActivityQuery;
        StartupRow[] rows;
        if (_startupSource > 0)
        {
            if (_startupUnits is not { } units) return;
            ToolTip.SetTip(StartupStatusLabel, units.Error ?? $"{units.Units.Count} installed units · " +
                $"{units.Units.Count(unit => unit.Enablement is "enabled" or "enabled-runtime")} enabled");
            rows = units.Units.Select(unit => new StartupRow(unit.Unit, unit.Unit, unit.Enablement,
                _startupSource == 1 ? "System" : "User", "", "", unit.Enablement is "enabled" or "enabled-runtime")).ToArray();
        }
        else
        {
            if (_startupInventory is not { } inventory) return;
            rows = inventory.Entries.Select(entry => new StartupRow(entry.FileName, entry.Name, entry.State.ToString(),
                entry.Scope, entry.Reason, entry.Path, entry.State == StartupState.Enabled, entry.Command)).ToArray();
            ToolTip.SetTip(StartupStatusLabel, $"{inventory.Entries.Count} effective XDG entries · " +
                $"{inventory.Entries.Count(entry => entry.State == StartupState.Enabled)} enabled" +
                (inventory.Complete ? "" : $" · partial ({inventory.UnreadableFiles} unreadable files or directory limits)"));
        }
        var filtered = rows.Where(row => (StartupStateBox.SelectedIndex == 0 ||
                row.Enabled == (StartupStateBox.SelectedIndex == 1)) &&
            (row.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || row.Key.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             row.CommandOrDetails.Contains(query, StringComparison.OrdinalIgnoreCase) || row.Details.Contains(query, StringComparison.OrdinalIgnoreCase) || row.State.Contains(query, StringComparison.OrdinalIgnoreCase)));
        Func<StartupRow, string> key = StartupSortBox.SelectedIndex switch
        {
            1 => row => row.State,
            2 => row => row.Scope,
            3 => row => row.CommandOrDetails,
            _ => row => row.Name
        };
        var sorted = SortAscending(StartupSortBox) ? filtered.OrderBy(key, StringComparer.OrdinalIgnoreCase)
            : filtered.OrderByDescending(key, StringComparer.OrdinalIgnoreCase);
        ReplaceActivityRows(StartupList, sorted.Take(ActivityLimit).ToArray(), row => (row.Key, row.Scope), rows);
    }

    private sealed record StartupRow(string Key, string Name, string State, string Scope, string Details, string Path,
        bool Enabled, string Command = "")
    {
        public bool HasDistinctKey => !string.Equals(Key, Name, StringComparison.Ordinal);
        public string CommandOrDetails => Command.Length > 0 ? Command : Details;
    }

    private async Task ExportAsync(CsvExportKind kind)
    {
        if (_session is null) return;
        if (_openedIncident is not null && kind == CsvExportKind.Connections && _openedConnections.Length == 0)
        {
            StatusText.Text = "This incident does not contain connection observations.";
            return;
        }
        var usage = kind == CsvExportKind.UsageTotals ? SelectedArchiveUsage()?.Period : null;
        if (kind == CsvExportKind.UsageTotals && _usagePeriod > 0 && usage is null)
        {
            StatusText.Text = _usageArchiveError ?? "The selected Usage period is unavailable.";
            return;
        }
        var kindLabel = kind == CsvExportKind.UsageTotals ? _usagePeriod switch
        {
            1 => "Usage-Day",
            2 => "Usage-7Days",
            _ => "Usage-Session"
        } : kind.ToString();
        var samples = _openedIncident is { } incident
            ? incident.Observations.Select(observation => observation.Sample).ToArray()
            : _session.History.Samples.ToArray();
        var connections = _openedIncident is null ? _session.Connections.Captures.ToArray() : _openedConnections;
        var apps = _session.Usage.Apps.ToArray();
        var since = _session.Usage.Since;
        var busy = _session.Usage.MachineBusyTicks;
        var unattributed = _session.Usage.NotAttributedCpuTicks;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export LnxMon CSV",
            SuggestedFileName = $"LnxMon-{kindLabel}-{DateTime.Now:yyyyMMdd-HHmmss}.csv",
            DefaultExtension = "csv",
            FileTypeChoices = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }]
        });
        if (file is null) return;
        var path = file.TryGetLocalPath();
        if (path is null) { StatusText.Text = "Choose a local file for export."; return; }
        try
        {
            await Task.Run(() => CsvExport.Write(path, kind, samples, apps, since, busy, unattributed,
                connections: connections, usagePeriod: usage));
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
        var sort = _processSort switch
        {
            1 => ProcessSort.Memory,
            2 => ProcessSort.Io,
            4 => ProcessSort.Threads,
            5 => ProcessSort.Gpu,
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
        var available = pinned.Select(p => new ProcessRow(p.Usage, true, p.State))
            .Concat(activeRows.Where(p => !_pins.Contains(p, grouped)).Select(p => new ProcessRow(p, false, null)));
        var display = available;
        var query = ActivityQuery;
        if (!string.IsNullOrEmpty(query))
            display = display.Where(row => row.Usage.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                           row.Usage.ProcessId.ToString().Contains(query, StringComparison.Ordinal) ||
                                           row.Usage.ImagePath.Contains(query, StringComparison.OrdinalIgnoreCase));
        if (_processSort == 3)
        {
            var pinnedFirst = display.OrderByDescending(row => row.Pinned);
            display = SortAscending(ProcessSortBox) ? pinnedFirst.ThenBy(row => row.Usage.Name, StringComparer.OrdinalIgnoreCase)
                : pinnedFirst.ThenByDescending(row => row.Usage.Name, StringComparer.OrdinalIgnoreCase);
        }
        if (ProcessAppsOnlyBox.IsChecked == true) display = display.Where(row => IsDesktopApplication(row.Usage.ImagePath));
        if (PinnedProcessesBox.IsChecked == true) display = display.Where(row => row.Pinned);
        var trailSamples = history.Where(s => s.Timestamp <= sample.Timestamp).TakeLast(29).ToList();
        if (trailSamples.Count == 0 || SampleKey.Of(trailSamples[^1]) != SampleKey.Of(sample)) trailSamples.Add(sample);
        else trailSamples[^1] = sample;
        var limit = ActivityLimit;
        var unpinned = 0;
        var visible = display.Where(row => row.Pinned || unpinned++ < limit).ToArray();
        var trails = BuildProcessTrails(visible, grouped, trailSamples);
        for (var index = 0; index < visible.Length; index++) visible[index] = visible[index] with { Trail = trails[index] };
        var threadCount = sample.Processes.Sum(process => process.ThreadCount ?? 0);
        ProcessMomentText.Text = $"{visible.Length}/{sample.Processes.Count} processes" +
            (threadCount > 0 ? $" · {threadCount} threads" : "") +
            (_selectedMoment is not null ? $" · {sample.Timestamp.ToLocalTime():T}" : "");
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
        {
            var indices = rows.Select((row, index) => (Key: ProcessRanking.GroupKey(row.Usage, ProcessIdentityPolicy.ExactPaths), index))
                .ToDictionary(pair => pair.Key, pair => pair.index, StringComparer.Ordinal);
            for (var time = 0; time < samples.Count; time++)
            {
                if (samples[time].IsGap) continue;
                var incomplete = new HashSet<int>();
                foreach (var process in samples[time].Processes)
                {
                    var key = ProcessRanking.GroupKey(process, ProcessIdentityPolicy.ExactPaths);
                    if (!indices.TryGetValue(key, out var index)) continue;
                    if (process.ObservedCpuPercent is { } cpu) trails[index][time] = (trails[index][time] ?? 0) + cpu;
                    else incomplete.Add(index);
                }
                foreach (var index in incomplete) trails[index][time] = null;
            }
        }
        else
        {
            var indices = rows.Select((row, index) => (row.Usage.Identity, index))
                .ToDictionary(pair => pair.Identity, pair => pair.index);
            for (var time = 0; time < samples.Count; time++)
            {
                if (samples[time].IsGap) continue;
                foreach (var process in samples[time].Processes)
                    if (indices.TryGetValue(process.Identity, out var index)) trails[index][time] = process.ObservedCpuPercent;
            }
        }
        return trails;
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
