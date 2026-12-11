using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using MonCore.Monitoring;

namespace LnxMon;

public partial class MainWindow
{
    internal static readonly string[] ChartMetrics = ["Overview", "CPU", "Memory", "Disk activity", "Disk I/O", "Disk latency", "Network", "Temperatures"];
    internal static readonly int[] ChartRangeMinutes = [2, 10, 30, 60];
    internal static readonly string[] ChartRanges = ChartRangeMinutes.Select(minutes => $"{minutes} minutes").ToArray();
    internal sealed record LiveChartChoice(string Label, HistoryChartMode Mode)
    {
        public override string ToString() => Label;
    }

    private static readonly LiveChartChoice[] LiveChartChoices =
    [
        new("Overlay", HistoryChartMode.Overview), new("Small multiples", HistoryChartMode.SmallMultiples),
        new("Heatmap", HistoryChartMode.Heatmap), new("Logical processors", HistoryChartMode.LogicalProcessors),
        new("Temperatures", HistoryChartMode.Temperatures), new("Focus · CPU", HistoryChartMode.FocusCpu),
        new("Focus · Memory", HistoryChartMode.FocusMemory), new("Focus · Disk 1", HistoryChartMode.FocusDisk),
        new("Focus · Disk 2", HistoryChartMode.FocusDisk2), new("Focus · Network", HistoryChartMode.FocusNetwork),
        new("Focus · GPU", HistoryChartMode.FocusGpu)
    ];

    internal static void SetLiveChartChoices(ComboBox box, MonitoredDevices devices, HistoryChartMode mode)
    {
        var choices = devices.SecondaryDiskEnabled ? LiveChartChoices :
            LiveChartChoices.Where(choice => choice.Mode != HistoryChartMode.FocusDisk2).ToArray();
        if (mode == HistoryChartMode.FocusDisk2 && !devices.SecondaryDiskEnabled) mode = HistoryChartMode.FocusDisk;
        box.ItemsSource = choices;
        box.SelectedItem = choices.FirstOrDefault(choice => choice.Mode == mode) ?? choices[0];
    }

    private readonly Queue<MonitorSample> _chartSamples = new();
    private MonitorSample[]? _pausedChartSamples;
    private bool _liveChartSnapshot;
    private ChartResource _overviewResources = ChartResource.All;
    private readonly Dictionary<HistoryChartMode, ChartResource> _focusResources = [];
    private int _liveRangeIndex;
    private double _expandedHeight = 820;
    private bool _chartCollapsed;
    private bool _activityCollapsed;
    private GridLength _chartHeight = new(0.9, GridUnitType.Star);
    private GridLength _activityHeight = new(1, GridUnitType.Star);

    private ToggleButton[] RangeChips => [ChartRange2, ChartRange10, ChartRange30, ChartRange60];

    private (CheckBox Box, ChartResource Resource)[] PlotOptions =>
    [
        (PlotCpu, ChartResource.Cpu), (PlotMemory, ChartResource.Memory), (PlotDisk, ChartResource.Disk),
        (PlotSecondDisk, ChartResource.SecondDisk), (PlotNetwork, ChartResource.Network), (PlotGpu, ChartResource.Gpu)
    ];

    private void InitializeDashboard()
    {
        HistoryModeBox.ItemsSource = ChartMetrics;
        LiveModeBox.SelectionChanged += (_, _) =>
        {
            if (LiveModeBox.SelectedItem is not LiveChartChoice choice) return;
            LiveChart.Mode = choice.Mode;
            UpdateChartOptions();
        };
        foreach (var (chip, index) in RangeChips.Select((chip, index) => (chip, index)))
            chip.Click += (_, _) => SetChartRange(index);
        foreach (var (box, resource) in PlotOptions)
            box.Click += (_, _) =>
            {
                var mode = LiveChart.Mode;
                var focused = ResourceHistoryChart.FocusResource(mode);
                var resources = focused == ChartResource.None ? _overviewResources : _focusResources.GetValueOrDefault(mode, focused);
                resources = box.IsChecked == true ? resources | resource : resources & ~resource;
                if (focused == ChartResource.None) _overviewResources = resources;
                else _focusResources[mode] = resources | focused;
                UpdateChartOptions();
                SavePreferences();
            };
        MeterDetails.HeightRequested += SetMeterDetailsHeight;
        InitializeMeterToolTips();
        ChartPauseButton.Click += (_, _) => ToggleChartPause();
        ToggleChartPanel.Click += (_, _) => SetPanelCollapsed(chart: true, !_chartCollapsed);
        ToggleActivityPanel.Click += (_, _) => SetPanelCollapsed(chart: false, !_activityCollapsed);
        SizeChanged += (_, _) => UpdateDashboardMinimumHeights();
        MainTabs.SelectionChanged += (_, args) =>
        {
            if (args.Source != MainTabs) return;
            if (_activityCollapsed) SetPanelCollapsed(chart: false, false);
            else UpdateDashboardMinimumHeights();
        };
        MainTabs.AddHandler(PointerPressedEvent, (_, args) =>
        {
            if (_activityCollapsed && args.Source is Avalonia.Visual source &&
                (source is TabItem || source.FindAncestorOfType<TabItem>() is not null))
                SetPanelCollapsed(chart: false, false);
        }, RoutingStrategies.Tunnel);
        ActivitySearchBox.GotFocus += (_, _) =>
        {
            if (_activityCollapsed) SetPanelCollapsed(chart: false, false);
        };
        SetLiveChartChoices(LiveModeBox, _devices, HistoryChartMode.Overview);
        SetChartRange(0);
        HistoryModeBox.SelectionChanged += (_, _) => UpdateHistoryPlot();
        HistoryModeBox.SelectedIndex = 0;
        FullViewButton.Click += (_, _) => CompactMenu.IsChecked = false;
        FullViewMenu.Click += (_, _) => CompactMenu.IsChecked = false;
        CompactMenu.Click += (_, _) => CompactMenu.IsChecked = true;
        KeepOnTopMenu.Click += (_, _) =>
        {
            Topmost = KeepOnTopMenu.IsChecked;
            SavePreferences();
        };
        PropertyChanged += (_, change) =>
        {
            if (change.Property == TopmostProperty)
                KeepOnTopMenu.IsChecked = Topmost;
        };
        KeepOnTopButton.Click += (_, _) =>
        {
            Topmost = KeepOnTopButton.IsChecked == true;
            SavePreferences();
        };
        CompactMenu.PropertyChanged += (_, change) =>
        {
            if (change.Property != MenuItem.IsCheckedProperty) return;
            FullViewMenu.IsChecked = !CompactMenu.IsChecked;
            SetCompact(CompactMenu.IsChecked);
            SavePreferences();
        };
    }

    private void SetChartRange(int index)
    {
        var changed = _liveRangeIndex != index;
        _liveRangeIndex = index;
        var chips = RangeChips;
        for (var i = 0; i < chips.Length; i++) chips[i].IsChecked = i == index;
        UpdateLiveChart();
        if (changed) SavePreferences();
    }

    private void UpdateChartOptions()
    {
        var focused = ResourceHistoryChart.FocusResource(LiveChart.Mode);
        var applicable = LiveChart.Mode switch
        {
            HistoryChartMode.LogicalProcessors => ChartResource.Cpu,
            HistoryChartMode.Temperatures => ChartResource.Cpu | ChartResource.Gpu | ChartResource.Disk |
                (_devices.SecondaryDiskEnabled ? ChartResource.SecondDisk : ChartResource.None),
            _ => ChartResource.All
        };
        if (!_devices.SecondaryDiskEnabled) applicable &= ~ChartResource.SecondDisk;
        var resources = focused == ChartResource.None
            ? _overviewResources : _focusResources.GetValueOrDefault(LiveChart.Mode, focused);
        LiveChart.VisibleResources = (resources & applicable) | focused;
        foreach (var (box, resource) in PlotOptions)
        {
            box.IsVisible = (applicable & resource) != 0;
            box.IsEnabled = resource != focused;
            box.IsChecked = (LiveChart.VisibleResources & resource) != 0;
        }
    }

    private void ToggleChartPause()
    {
        if (_liveChartSnapshot) ResumeLiveChart();
        else SetChartPaused(_pausedChartSamples is null);
    }

    private void SetChartPaused(bool paused)
    {
        _pausedChartSamples = paused ? _chartSamples.ToArray() : null;
        MonitorButton.SetLabel(ChartPauseButton, paused ? MonitorIcon.Play : MonitorIcon.Pause, paused ? "Live" : "Pause");
        var label = paused ? "Return to live chart" : "Pause chart";
        AutomationProperties.SetName(ChartPauseButton, label);
        ToolTip.SetTip(ChartPauseButton, label);
        UpdateLiveChart();
    }

    private void RecordChartSample(MonitorSample sample)
    {
        if (_chartSamples.Count == 3601) _chartSamples.Dequeue();
        _chartSamples.Enqueue(sample with { Processes = [] });
    }

    private void SetCompact(bool compact)
    {
        if (compact)
        {
            _expandedHeight = Bounds.Height > 0 ? Bounds.Height : Height;
            ReturnToLive();
        }
        ApplyDashboardPanels();
        UpdateMeterWindowMinimum();
        SizeToContent = compact ? SizeToContent.Height : SizeToContent.Manual;
        ApplyMeterAppearance();
        if (!compact)
        {
            Height = Math.Max(MinHeight, _expandedHeight);
            UpdateLiveChart();
        }
    }

    private void SetPanelCollapsed(bool chart, bool collapsed)
    {
        if (!_chartCollapsed && !_activityCollapsed && !CompactMenu.IsChecked)
        {
            _chartHeight = DashboardLayout.RowDefinitions[1].Height;
            _activityHeight = DashboardLayout.RowDefinitions[3].Height;
        }
        if (chart) _chartCollapsed = collapsed;
        else _activityCollapsed = collapsed;
        ApplyDashboardPanels();
        if (!_chartCollapsed) UpdateLiveChart();
        SavePreferences();
    }

    private void ApplyDashboardPanels()
    {
        var full = !CompactMenu.IsChecked;
        CompactActions.IsVisible = !full;
        LiveChartPanel.IsVisible = ActivityPanel.IsVisible = full;
        LiveChart.IsVisible = ChartFooter.IsVisible = !_chartCollapsed;
        ActivityFooter.IsVisible = !_activityCollapsed;
        DashboardGrip.IsVisible = DashboardSplitter.IsVisible = full && !_chartCollapsed && !_activityCollapsed;
        UpdateDashboardMinimumHeights();
        ActivityPanel.Height = _activityCollapsed ? 41 : double.NaN;
        DashboardLayout.RowDefinitions[1].Height = !full || _chartCollapsed ? GridLength.Auto : _chartHeight;
        DashboardLayout.RowDefinitions[3].Height = !full || _activityCollapsed ? GridLength.Auto : _activityHeight;
        SetChevron(ToggleChartPanel, "chart", _chartCollapsed);
        SetChevron(ToggleActivityPanel, "activity", _activityCollapsed, expandsUpward: true);
    }

    private void UpdateDashboardMinimumHeights()
    {
        var stacked = ActivityActionsLayout.Classes.Contains("stackedActions") && !_activityCollapsed;
        var reserveJobsSpace = CurrentActivity == ActivityTab.Jobs && !_activityCollapsed && !_chartCollapsed &&
            ActivityActionButtons.Children.Count > 0 &&
            !CompactMenu.IsChecked && Bounds.Height is > 0 and <= 660;
        var chartLimit = reserveJobsSpace ? 124 + Math.Max(0, Bounds.Height - MinHeight) * 2 : double.PositiveInfinity;
        LiveChartPanel.MinHeight = _chartCollapsed ? 0 : reserveJobsSpace ? 124 : stacked ? 130 : 156;
        DashboardLayout.RowDefinitions[1].MaxHeight = chartLimit;
        ActivityPanel.MinHeight = _activityCollapsed ? 0 : stacked ? 235 : 155;
    }

    private static void SetChevron(Button button, string section, bool collapsed, bool expandsUpward = false)
    {
        var label = $"{(collapsed ? "Expand" : "Collapse")} {section}";
        button.Content = MonitorButton.Label(collapsed != expandsUpward ? MonitorIcon.Down : MonitorIcon.Up);
        AutomationProperties.SetName(button, label);
        ToolTip.SetTip(button, label);
    }

    private void UpdateHistoryPlot()
    {
        var mode = HistoryModeBox.SelectedIndex == ChartMetrics.Length - 1
            ? HistoryChartMode.Temperatures
            : (HistoryChartMode)Math.Max(HistoryModeBox.SelectedIndex, 0);
        HistoryChart.Mode = mode;
        HistoryLegend.Text = ChartLegend(mode);
    }

    private void UpdateLiveChart()
    {
        if (!LiveChart.IsVisible || !LiveChartPanel.IsVisible) return;
        IReadOnlyCollection<MonitorSample> samples = _pausedChartSamples is { } paused ? paused : _chartSamples;
        if (samples.Count == 0) return;
        var end = _pausedChartSamples is { Length: > 0 } frozen ? frozen[^1].Timestamp : _chartSamples.Last().Timestamp;
        var cutoff = end.AddMinutes(-ChartRangeMinutes[_liveRangeIndex]);
        LiveChart.LiveTimeAxis = _pausedChartSamples is null;
        LiveChart.WindowStart = cutoff;
        LiveChart.WindowEnd = end;
        LiveChart.Samples = samples.Where(sample => sample.Timestamp >= cutoff).ToArray();
    }

    private static string ChartLegend(HistoryChartMode mode) => mode switch
        {
            HistoryChartMode.Overview => "CPU · Memory · Disk activity · GPU",
            HistoryChartMode.Cpu => "All processors · %",
            HistoryChartMode.Memory => "Used memory · %",
            HistoryChartMode.DiskActivity => "Disk 1 · Disk color   Disk 2 · Gold   %",
            HistoryChartMode.DiskThroughput => "Disk 1 · Disk color   Disk 2 · Gold   total bytes/s",
            HistoryChartMode.DiskLatency => "Disk 1 · Disk color   Disk 2 · Gold   ms per completed I/O",
            HistoryChartMode.Temperatures => "CPU · Disk 1 · Disk 2 · GPU temperatures",
            _ => "Receive · Network color   Send · Memory color   bytes/s"
        };

    private void ShowDashboardSample(MonitorSample sample)
    {
        if (_liveChartSnapshot && LiveChart.Selected is { } snapshot) sample = snapshot;
        var resources = sample.Resources;
        var cutoff = sample.Timestamp.AddMinutes(-_appearance.Peak);
        IEnumerable<MonitorSample> history = _liveChartSnapshot && _pausedChartSamples is { } held ? held : _chartSamples;
        var recent = history.Reverse()
            .SkipWhile(observation => observation.Timestamp > sample.Timestamp)
            .TakeWhile(observation => !observation.IsGap && observation.Timestamp >= cutoff).ToArray();
        MonitorSample PeakSample(Func<MonitorSample, double?> value) =>
            recent.TakeWhile(observation => value(observation) is not null).MaxBy(value) ?? sample;
        void ShowPercent(MeterGauge gauge, Func<MonitorSample, double?> value, string detail,
            Func<MonitorSample, string?>? nativePeak = null)
        {
            var reading = value(sample);
            var atPeak = PeakSample(value);
            var peak = value(atPeak);
            var peakText = reading is not null && peak is not null ? nativePeak?.Invoke(atPeak) ?? GaugePercent(peak) : null;
            var tip = reading is null ? null : new MeterPeak(_appearance.Peak, GaugePercent(peak), peakText,
                peak is null ? null : atPeak.Timestamp, "0–100%");
            gauge.Update(reading / 100, peak / 100, GaugePercent(reading), detail, peakText, tip, sample);
        }

        var second = _devices.SecondaryDiskEnabled &&
            (!string.IsNullOrEmpty(_devices.SecondaryDisk) || resources.SecondaryDiskName.Length != 0);
        if (SecondaryDiskMeter.IsVisible != second)
        {
            SecondaryDiskMeter.IsVisible = second;
            GaugeStrip.Columns = second ? 6 : 5;
            MeterDetails.SetSecondDisk(second);
            DiskGauge.Title = second ? "Disk 1" : "Disk";
        }

        var liveReadings = LiveMeterReadings(sample);
        var frequency = liveReadings?.CpuFrequency;
        var cpuDetail = frequency is not null ? CpuSpeed(frequency) :
            $"{sample.LogicalProcessorPercents?.Count ?? Environment.ProcessorCount} logical CPUs";
        if (resources.CpuTemperature is { } cpu)
            cpuDetail = frequency is null ? Temperature(cpu.Celsius) : $"{cpuDetail} · {Temperature(cpu.Celsius)}";
        ShowPercent(CpuGauge, observation => observation.TotalCpuPercent, cpuDetail);
        ShowPercent(MemoryGauge, observation => observation.Resources.MemoryPercent,
            $"{Size(resources.UsedMemoryBytes)} / {Size(resources.TotalMemoryBytes)}",
            observation => observation.Resources.UsedMemoryBytes is { } bytes ? Size(bytes) : null);
        ShowPercent(DiskGauge, observation => observation.Resources.DiskName == resources.DiskName
                ? observation.Resources.DiskActivePercent : null,
            DiskSubtitle(resources.DiskName, resources.DiskBytesPerSecond, resources.DiskTemperatureCelsius),
            observation => observation.Resources.DiskBytesPerSecond is { } rate ? Rate(rate) : null);
        if (second)
        {
            ShowPercent(SecondaryDiskMeter, observation => observation.Resources.SecondaryDiskName == resources.SecondaryDiskName
                    ? observation.Resources.SecondaryDiskActivePercent : null,
                DiskSubtitle(resources.SecondaryDiskName, resources.SecondaryDiskBytesPerSecond, resources.SecondaryDiskTemperatureCelsius),
                observation => observation.Resources.SecondaryDiskBytesPerSecond is { } rate ? Rate(rate) : null);
        }

        double? Receive(MonitorSample observation) => observation.Resources.NetworkId == resources.NetworkId
            ? observation.Resources.ReceiveBytesPerSecond : null;
        var rx = Receive(sample);
        var networkPeakSample = PeakSample(Receive);
        var networkPeak = rx is null ? null : Receive(networkPeakSample);
        var scale = MeterNetworkScale(networkPeak.GetValueOrDefault());
        NetworkGauge.Update(rx / scale, networkPeak / scale, Rate(rx),
            resources.NetworkName.Length == 0 ? "Unavailable" : $"↑ {Rate(resources.SendBytesPerSecond)}",
            networkPeak is null ? null : Rate(networkPeak),
            rx is null ? null : new MeterPeak(_appearance.Peak, Rate(networkPeak), null,
                networkPeak is null ? null : networkPeakSample.Timestamp, $"0–{Rate(scale)}"), sample);

        var gpuTemperature = resources.GpuThermals.FirstOrDefault()?.TemperatureCelsius;
        var gpuDetail = gpuTemperature is { } gpu ? Temperature(gpu) :
            resources.GpuName.Length == 0 ? "Unavailable" : resources.GpuName;
        if (liveReadings?.GpuClockMhz is { } clockMhz)
            gpuDetail = gpuTemperature is null ? GpuClock(clockMhz) : $"{GpuClock(clockMhz)} · {gpuDetail}";
        ShowPercent(GpuGauge, observation => observation.Resources.GpuId == resources.GpuId ? observation.Resources.GpuPercent : null,
            gpuDetail,
            observation => observation.Resources.GpuMemoryUsedBytes is { } bytes ? Size(bytes) : null);
        if (MeterDetails.DetailsHeight > 0) UpdateMeterReadouts(sample);
        UpdatePreferenceReadings(sample);
    }

}
