using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using MonCore.Linux;
using MonCore.Monitoring;

namespace LnxMon;

public partial class MainWindow
{
    private LinuxMonitoringOptions _monitoring = new();
    private MonitorAppearance _appearance = new();
    private PreferencesWindow? _preferencesWindow;
    private readonly string _preferencesPath = LinuxUsageArchiveStore.StatePath(Path.Combine("preferences", "settings.json"));
    private Task _preferencesWrite = Task.CompletedTask;
    private string? _bootId;
    private bool _preferencesLoaded;
    private bool _applyingPreferences;
    private StartupView _startupView;

    private void InitializePreferences()
    {
        ActualThemeVariantChanged += (_, _) => ApplyPalette();
        ApplyAppearance(_appearance);
        GroupProcessesBox.IsCheckedChanged += (_, _) => SavePreferences();
        HistoryModeBox.SelectionChanged += (_, _) => SavePreferences();
        LiveModeBox.SelectionChanged += (_, _) => SavePreferences();
    }

    private async Task OpenPreferencesAsync(bool capture = false, PreferenceSection section = PreferenceSection.General)
    {
        if (!_preferencesLoaded) return;
        var requested = capture ? PreferenceSection.AutomaticCaptures : section;
        if (_preferencesWindow is { } existing)
        {
            existing.ShowSection(requested);
            existing.Activate();
            return;
        }

        var window = CreatePreferencesWindow(requested);
        var selection = await ShowPreferencesDialogAsync(window);
        await HandlePreferenceSelectionAsync(window, selection);
    }

    private PreferencesWindow CreatePreferencesWindow(PreferenceSection section)
    {
        var desktop = new DesktopPreferences(_devices, _startupView, Topmost,
            _liveRangeIndex, LiveChart.Mode, HistoryModeBox.SelectedIndex, _monitoring, _historyPreferences);
        var window = new PreferencesWindow(_appearance, _captureOptions, desktop, OperatingSystem.IsLinux(), _captureStatus, _captureReport);
        _preferencesWindow = window;
        InitializeUpdatePreferences(window);
        window.ClearTrendsRequested = () => ConfirmClearTrendsAsync(window);
        window.BackgroundHistoryCleared += ClearBackgroundChart;
        window.ShowSection(section);
        window.DeviceDiscoveryRequested += () => Volatile.Read(ref _linuxSource)?.RequestDeviceDiscovery();
        window.FanDiscoveryRequested += () => Volatile.Read(ref _linuxSource)?.RequestFanDiscovery();
        if (_session?.LatestFull is { } latest) UpdatePreferenceReadings(latest);
        return window;
    }

    private async Task<PreferenceSelection?> ShowPreferencesDialogAsync(PreferencesWindow window)
    {
        try
        {
            var owner = _historyWindow is { IsVisible: true } history ? history : this;
            if (!owner.IsVisible) return null;
            window.FitToWorkArea(owner);
            return await window.ShowDialog<PreferenceSelection?>(owner);
        }
        finally
        {
            _preferencesWindow = null;
        }
    }

    private async Task HandlePreferenceSelectionAsync(PreferencesWindow window, PreferenceSelection? selection)
    {
        if (selection is null || _stopping.IsCancellationRequested) return;
        if (selection.OpenBackground)
        {
            ShowHistoryWindow();
            TrendSourceBox.SelectedIndex = 1;
            HistoryTabs.SelectedItem = TrendsTab;
            return;
        }
        if (selection.OpenLatest)
        {
            ShowHistoryWindow();
            await OpenLatestCaptureAsync();
            return;
        }

        var previousHistory = _historyPreferences;
        ApplyPreferenceSelection(window, selection);
        SavePreferences();
        _ = CheckUpdatesIfDueAsync();
        await Task.WhenAll(_preferencesWrite, ApplyHistoryStorageChangesAsync(previousHistory));
    }

    private void ApplyPreferenceSelection(PreferencesWindow window, PreferenceSelection selection)
    {
        _applyingPreferences = true;
        try
        {
            ApplyAppearance(selection.Appearance);
            ApplyCaptureOptions(selection.Rules, selection.CaptureReport);
            ApplyDesktopPreferences(selection.Desktop);
            if (PackageManager is null && UpdateRepository is not null)
                _automaticUpdateChecks = window.AutomaticUpdatesEnabled;
        }
        finally
        {
            _applyingPreferences = false;
        }
    }

    private void UpdatePreferenceReadings(MonitorSample sample)
    {
        if (_preferencesWindow is not { } window) return;
        window.UpdateReadings(sample, LiveMeterReadings(sample), CurrentTraffic(_session?.Connections.Latest?.Connections));
    }

    private void ApplyDesktopPreferences(DesktopPreferences desktop)
    {
        Volatile.Write(ref _devices, desktop.Devices);
        if (desktop.History is { } history)
        {
            _historyPreferences = history.Normalize();
            ApplyHistoryRetention();
        }
        if (desktop.Monitoring is { } monitoring)
        {
            var epoch = _monitoring.TrafficEpoch + (monitoring.ProcessTraffic == _monitoring.ProcessTraffic ? 0 : 1);
            Volatile.Write(ref _monitoring, monitoring with { TrafficEpoch = epoch });
            ShowConnections();
        }
        _startupView = Enum.IsDefined(desktop.Startup) ? desktop.Startup : StartupView.RememberLast;
        Topmost = desktop.AlwaysOnTop;
        SetChartRange(Math.Clamp(desktop.LiveRange, 0, ChartRangeMinutes.Length - 1));
        SetLiveChartChoices(LiveModeBox, desktop.Devices, desktop.LiveMetric);
        HistoryModeBox.SelectedIndex = Math.Clamp(desktop.HistoryMetric, 0, HistoryModeBox.ItemCount - 1);
    }

    private void ApplyAppearance(MonitorAppearance appearance)
    {
        var previousTemperature = _appearance.Temperature;
        _appearance = appearance.Normalize();
        LiveChart.TemperatureUnit = HistoryChart.TemperatureUnit = _appearance.Temperature;
        if (previousTemperature != _appearance.Temperature)
        {
            UpdateTrendMetricLabels();
            if (HistoryChart.Selected is { } selected)
                HistorySnapshot.Content = HistoryChart.CreateInlineReading(selected);
        }
        if (Application.Current is { } application)
            application.RequestedThemeVariant = _appearance.Variant;
        ApplyPalette();
        ApplyMeterAppearance();
        if (_session?.LatestFull is { } sample) ShowDashboardSample(sample);
    }

    private void ApplyPalette()
    {
        if (Application.Current is { } application)
            _appearance.ApplySurfaces(application.Resources, ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark);
        _appearance.ApplyPalette(this);
        if (_historyWindow is { } history) _appearance.ApplyPalette(history);
        LiveChart.InvalidateVisual();
        HistoryChart.InvalidateVisual();
    }

    private async Task LoadPreferencesAsync()
    {
        _bootId = LinuxUsageArchiveStore.ReadBootId();
        var token = _stopping.Token;
        try
        {
            var preferences = await Task.Run(() => ReadPreferencesAsync(token));
            ApplyLoadedPreferences(preferences, token);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        catch (Exception ex) when (IsPreferencesReadError(ex))
        {
            StatusText.Text = $"Could not load settings: {ex.Message}";
        }
        finally
        {
            _preferencesLoaded = true;
        }
    }

    private void ApplyLoadedPreferences(Preferences? preferences, CancellationToken token)
    {
        if (!token.IsCancellationRequested && preferences is not null)
            ApplySavedPreferences(preferences);
    }

    private static bool IsPreferencesReadError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException;

    private async Task<Preferences?> ReadPreferencesAsync(CancellationToken token)
    {
        if (!File.Exists(_preferencesPath)) return null;
        await using var file = File.OpenRead(_preferencesPath);
        if (file.Length > 1_048_576) throw new InvalidDataException("Settings exceed 1 MiB.");
        return await JsonSerializer.DeserializeAsync<Preferences>(file, cancellationToken: token)
            ?? throw new InvalidDataException("Settings are empty.");
    }

    private void ApplySavedPreferences(Preferences preferences)
    {
        if (preferences.Version != 1) throw new InvalidDataException("Unsupported settings version.");
        _automaticUpdateChecks = preferences.AutomaticUpdateChecks;
        _lastUpdateCheckUtc = preferences.LastUpdateCheckUtc;
        RestoreChartResources(preferences);
        ApplyDesktopPreferences(new DesktopPreferences(
            new MonitoredDevices(preferences.PrimaryDisk, preferences.SecondaryDisk, preferences.NetworkInterface,
                preferences.GpuId, preferences.GpuName),
            preferences.Startup, preferences.AlwaysOnTop, SavedRangeIndex(preferences),
            SavedMode(preferences.LiveChart), preferences.Chart,
            new LinuxMonitoringOptions(preferences.HardwareSensors, preferences.CpuFan, preferences.GpuFan, preferences.ProcessTraffic),
            new HistoryPreferences(preferences.HistoryRetentionMinutes, preferences.KeepHistory, preferences.KeepTrends)));
        UpdateChartOptions();
        RestoreActivityPreferences(preferences);
        RestoreDashboardPreferences(preferences);
        ApplyAppearance(SavedAppearance(preferences));
        ApplyCaptureOptions(preferences.AutomaticCaptures, preferences.CaptureReport);
        RestoreSavedPins(preferences);
    }

    private void RestoreChartResources(Preferences preferences)
    {
        _overviewResources = preferences.PlotResources & ChartResource.All;
        foreach (var (mode, resources) in preferences.FocusPlotResources ?? [])
        {
            var focused = ResourceHistoryChart.FocusResource(mode);
            if (focused != ChartResource.None) _focusResources[mode] = (resources & ChartResource.All) | focused;
        }
    }

    private void RestoreActivityPreferences(Preferences preferences)
    {
        _processSort = Math.Clamp(preferences.ProcessSort, 0, ProcessSorts.Length - 1);
        _sortAscending[ProcessSortBox] = _processSort == 3 && (preferences.ProcessAscending ?? true);
        var activityLimitIndex = Array.IndexOf(ActivityLimits, preferences.ActivityTop ?? 50);
        if (activityLimitIndex >= 0) ActivityLimitBox.SelectedIndex = activityLimitIndex;
        ShowActivityToolbar();
        GroupProcessesBox.IsChecked = preferences.GroupProcesses;
    }

    private void RestoreDashboardPreferences(Preferences preferences)
    {
        SetMeterDetailsHeight(preferences.MetersExpanded ? MeterDetailsStrip.ExpandedHeight : 0, false);
        CompactMenu.IsChecked = StartupCompactMode(preferences.Compact);
        _chartCollapsed = preferences.ChartCollapsed;
        _activityCollapsed = preferences.ActivityCollapsed;
        _activityActionsCollapsed = preferences.ActivityActionsCollapsed;
        UpdateActivityActionLayout();
        ApplyDashboardPanels();
    }

    private bool StartupCompactMode(bool previousCompact) => _startupView switch
    {
        StartupView.Full => false,
        StartupView.Compact => true,
        _ => previousCompact
    };

    private static MonitorAppearance SavedAppearance(Preferences preferences)
    {
        var library = preferences.CustomPalettes;
        var customId = preferences.CustomPaletteId;
        if (library is null && preferences.CustomPalette is { Length: 5 } legacy && LegacyPaletteColors(legacy) is { } colors)
        {
            var id = Guid.Parse("a49c21a0-8042-4c21-a90a-18553a210b87");
            customId = id;
            library = [new NamedChartPalette(id, "Custom", colors)];
        }
        return new MonitorAppearance(preferences.Theme, preferences.Palette, preferences.Gauge,
            preferences.Peak, library, customId, preferences.Temperature);
    }

    private static PaletteColors? LegacyPaletteColors(string[] legacy)
    {
        var defaults = AppearanceCatalog.Presets[0]!.Dark;
        return PaletteColors.From([.. legacy, defaults.SecondDisk, defaults.Temperature]);
    }

    private void RestoreSavedPins(Preferences preferences)
    {
        _pins.Restore((preferences.Pins ?? []).Where(pin => pin is not null && (pin.Grouped || preferences.BootId == _bootId)));
        UpdateProcessRetention();
        _pinnedUnits.UnionWith((preferences.PinnedUnits ?? []).Where(key => !string.IsNullOrEmpty(key)));
    }

    private static int SavedRangeIndex(Preferences preferences)
    {
        if (preferences.LiveRangeMinutes == 0) return preferences.LiveRange == 0 ? 0 : 1;
        return Math.Max(0, Array.IndexOf(ChartRangeMinutes, preferences.LiveRangeMinutes));
    }

    private static readonly Dictionary<HistoryChartMode, HistoryChartMode> LegacyLiveChartModes = new()
    {
        [HistoryChartMode.Cpu] = HistoryChartMode.FocusCpu,
        [HistoryChartMode.Memory] = HistoryChartMode.FocusMemory,
        [HistoryChartMode.DiskActivity] = HistoryChartMode.FocusDisk,
        [HistoryChartMode.DiskThroughput] = HistoryChartMode.FocusDisk,
        [HistoryChartMode.DiskLatency] = HistoryChartMode.FocusDisk,
        [HistoryChartMode.Network] = HistoryChartMode.FocusNetwork
    };

    private static HistoryChartMode SavedMode(int value)
    {
        var mode = (HistoryChartMode)value;
        return LegacyLiveChartModes.GetValueOrDefault(mode, mode);
    }

    private void SavePreferences()
    {
        if (!_preferencesLoaded || _applyingPreferences || _stopping.IsCancellationRequested) return;
        var preferences = new Preferences(1, _devices.PrimaryDisk, _devices.SecondaryDisk, _devices.NetworkInterface, _bootId,
            _pins.Snapshot(), _processSort, GroupProcessesBox.IsChecked == true, CompactMenu.IsChecked,
            _appearance.Theme, HistoryModeBox.SelectedIndex, (int)LiveChart.Mode, _liveRangeIndex,
            _appearance.Palette, _appearance.Gauge, _appearance.Peak, _captureOptions, null, _startupView, Topmost, ChartRangeMinutes[_liveRangeIndex], _overviewResources, _pinnedUnits.ToArray(), _chartCollapsed, _activityCollapsed, _appearance.Library, _appearance.CustomId, _activityActionsCollapsed, ActivityLimit, SortAscending(ProcessSortBox), MeterDetails.DetailsHeight >= MeterDetailsStrip.ExpandedHeight, new Dictionary<HistoryChartMode, ChartResource>(_focusResources),
            _monitoring.HardwareSensors, _monitoring.CpuFan, _monitoring.GpuFan, _monitoring.ProcessTraffic, _historyPreferences.RetentionMinutes,
            _historyPreferences.KeepAcrossRestarts, _historyPreferences.KeepTrends, _devices.GpuId, _devices.GpuName, _appearance.Temperature, _captureReport,
            _automaticUpdateChecks, _lastUpdateCheckUtc);
        _preferencesWrite = WritePreferencesAsync(_preferencesWrite, preferences);
    }

    private async Task WritePreferencesAsync(Task previous, Preferences preferences)
    {
        await previous;
        try
        {
            await Task.Run(async () =>
            {
                if (!OperatingSystem.IsLinux()) return;
                var directory = Path.GetDirectoryName(_preferencesPath)!;
                Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                var temporary = Path.Combine(directory, $"settings-{Guid.NewGuid():N}.tmp");
                try
                {
                    await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        await JsonSerializer.SerializeAsync(file, preferences);
                    File.Move(temporary, _preferencesPath, overwrite: true);
                }
                finally
                {
                    File.Delete(temporary);
                }
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            StatusText.Text = $"Could not save settings: {ex.Message}";
        }
    }

    private sealed record Preferences(int Version, string? PrimaryDisk, string? SecondaryDisk,
        string? NetworkInterface, string? BootId, SavedProcessPin[]? Pins, int ProcessSort, bool GroupProcesses,
        bool Compact, int Theme, int Chart, int LiveChart = 0, int LiveRange = 0,
        int Palette = 0, GaugePresentation Gauge = GaugePresentation.Bowl, int Peak = 2,
        AutomaticCaptureOption[]? AutomaticCaptures = null, string[]? CustomPalette = null,
        StartupView Startup = StartupView.RememberLast, bool AlwaysOnTop = false,
        int LiveRangeMinutes = 0, ChartResource PlotResources = ChartResource.All, string[]? PinnedUnits = null, bool ChartCollapsed = false, bool ActivityCollapsed = false,
        NamedChartPalette[]? CustomPalettes = null, Guid? CustomPaletteId = null, bool ActivityActionsCollapsed = false, int? ActivityTop = null, bool? ProcessAscending = null, bool MetersExpanded = false,
        Dictionary<HistoryChartMode, ChartResource>? FocusPlotResources = null,
        bool HardwareSensors = true, string? CpuFan = null, string? GpuFan = null, bool ProcessTraffic = true,
        int HistoryRetentionMinutes = 30, bool KeepHistory = true, bool KeepTrends = true, string? GpuId = null, string? GpuName = null,
        TemperatureUnit Temperature = TemperatureUnit.Celsius, CaptureReportOptions? CaptureReport = null,
        bool AutomaticUpdateChecks = false, DateTimeOffset? LastUpdateCheckUtc = null);
}
