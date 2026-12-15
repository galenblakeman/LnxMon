using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Styling;
using MonCore.Monitoring;
using MonCore.Linux;
using static LnxMon.MainWindow;

namespace LnxMon;

internal enum PreferenceSection { General, Appearance, Devices, History, HardwareSensors, ProcessTraffic, BackgroundCollection, AutomaticCaptures, Updates }
internal enum StartupView { RememberLast, Full, Compact }

internal sealed record MonitoredDevices(string? PrimaryDisk = null, string? SecondaryDisk = null, string? NetworkInterface = null,
    string? GpuId = null, string? GpuName = null)
{
    internal bool SecondaryDiskEnabled => SecondaryDisk != "";
}

internal sealed record DesktopPreferences(MonitoredDevices Devices, StartupView Startup = StartupView.RememberLast,
    bool AlwaysOnTop = false, int LiveRange = 0, HistoryChartMode LiveMetric = HistoryChartMode.Overview, int HistoryMetric = 0,
    LinuxMonitoringOptions? Monitoring = null, HistoryPreferences? History = null);

internal sealed record PreferenceSelection(MonitorAppearance Appearance, AutomaticCaptureOption[] Rules,
    DesktopPreferences Desktop, CaptureReportOptions? CaptureReport = null, bool OpenLatest = false, bool OpenBackground = false);

public partial class PreferencesWindow : Window
{
    private static readonly int[] Peaks = [1, 2, 5, 10];
    private static readonly (GaugePresentation Style, string Label)[] GaugeStyles =
    [
        (GaugePresentation.Bowl, "Bowl"),
        (GaugePresentation.Needle, "Needle"),
        (GaugePresentation.SegmentedArc, "Segmented arc"),
        (GaugePresentation.LeftBar, "Left bar"),
        (GaugePresentation.BottomBar, "Bottom bar"),
        (GaugePresentation.SegmentedBar, "Segmented bar"),
        (GaugePresentation.None, "None")
    ];
    private readonly (MeterGauge Gauge, double Reading)[] _preview;


    public PreferencesWindow() : this(new MonitorAppearance(), [], new DesktopPreferences(new MonitoredDevices()), false, "") { }

    internal PreferencesWindow(MonitorAppearance appearance, IReadOnlyList<AutomaticCaptureOption> rules,
        DesktopPreferences desktop, bool captures, string status, CaptureReportOptions? report = null)
    {
        InitializeComponent();
        AddHandler(KeyDownEvent, (_, args) =>
        {
            if (!MainWindow.TryGetTabCycle(args, out var step)) return;
            Sections.SelectedIndex = (Sections.SelectedIndex + Sections.ItemCount + step) % Sections.ItemCount;
            args.Handled = true;
        }, RoutingStrategies.Tunnel);
        InitializeLoginStartup();
        StartupViewChoice.ItemsSource = new[] { "Remember last view", "Full view", "Compact view" };
        StartupViewChoice.SelectedIndex = (int)desktop.Startup;
        AlwaysOnTopChoice.IsChecked = desktop.AlwaysOnTop;
        var history = desktop.History ?? new HistoryPreferences();
        RetentionChoice.ItemsSource = ChartRangeMinutes.Select(minutes => $"{minutes} minutes").ToArray();
        RetentionChoice.SelectedIndex = Array.IndexOf(ChartRangeMinutes, history.RetentionMinutes);
        KeepHistoryChoice.IsChecked = history.KeepAcrossRestarts;
        KeepTrendsChoice.IsChecked = history.KeepTrends;
        ClearTrendsButton.Click += async (_, _) =>
        {
            if (ClearTrendsRequested is not { } clear) return;
            ClearTrendsButton.IsEnabled = false;
            try
            {
                if (await clear() is { } status)
                {
                    HistoryPreferencesStatus.Text = status;
                    HistoryPreferencesStatus.IsVisible = true;
                }
            }
            finally { ClearTrendsButton.IsEnabled = true; }
        };
        LiveRangeChoice.ItemsSource = MainWindow.ChartRanges;
        HistoryMetricChoice.ItemsSource = ChartMetrics;
        LiveRangeChoice.SelectedIndex = desktop.LiveRange;
        HistoryMetricChoice.SelectedIndex = desktop.HistoryMetric;
        SetDeviceChoices(desktop.Devices);
        SetLiveChartChoices(LiveMetricChoice, desktop.Devices, desktop.LiveMetric);
        SecondaryDiskBox.SelectionChanged += (_, _) =>
        {
            if (!_refreshingDeviceChoices) SetLiveChartChoices(LiveMetricChoice, SelectedDevices(), SelectedLiveMode());
        };
        RefreshDevicesButton.Click += (_, _) =>
        {
            SetDeviceChoices(SelectedDevices());
            DeviceDiscoveryRequested?.Invoke();
        };
        foreach (var box in new[] { PrimaryDiskBox, SecondaryDiskBox, GpuChoice, NetworkInterfaceBox })
            box.SelectionChanged += (_, _) => ShowDeviceStatus();
        TemperatureUnitChoice.ItemsSource = new[] { "Celsius (°C)", "Fahrenheit (°F)" };
        TemperatureUnitChoice.SelectedIndex = (int)appearance.Temperature;
        TemperatureUnitChoice.SelectionChanged += (_, _) => RefreshPreview();
        ThemeChoice.ItemsSource = MonitorAppearance.ThemeNames;
        GaugeChoice.ItemsSource = GaugeStyles.Select(option => option.Label).ToArray();
        PeakChoice.ItemsSource = Peaks.Select(value => value == 1 ? "1 minute" : $"{value} minutes").ToArray();
        ThemeChoice.SelectedIndex = appearance.Theme;
        GaugeChoice.SelectedIndex = Math.Max(0, Array.FindIndex(GaugeStyles, option => option.Style == appearance.Gauge));
        PeakChoice.SelectedIndex = Array.IndexOf(Peaks, appearance.Normalize().Peak);
        _preview = [PreviewGauge("CPU", .36), PreviewGauge("Memory", .67), PreviewGauge("Disk", .21),
            PreviewGauge("Network", .49), PreviewGauge("GPU", .52), PreviewGauge("Disk 2", .13)];
        PreviewChart.Samples = PreviewSamples();
        InitializePaletteLibrary(appearance);
        InitializeCaptureEditor(rules, report ?? new CaptureReportOptions(false));
        InitializeMonitoringPreferences(desktop.Monitoring ?? new LinuxMonitoringOptions());
        OpenLatest.IsEnabled = captures;
        CaptureStatus.Text = status;
        var previousTheme = MonitorAppearance.ThemeNames[appearance.Theme];
        ThemeChoice.SelectionChanged += (_, _) =>
        {
            if (ThemeChoice.SelectedItem is not string theme) return;
            FollowThemePalette(previousTheme, theme);
            previousTheme = theme;
            RefreshPreview();
        };
        PaletteChoice.SelectionChanged += (_, _) => { if (!_refreshingPaletteChoices) RefreshPreview(); };
        AppearanceTabs.SelectionChanged += (_, change) =>
        {
            if (!ReferenceEquals(change.Source, AppearanceTabs)) return;
            ChartPreviewCard.IsVisible = AppearanceTabs.SelectedIndex == 0;
        };
        GaugeChoice.SelectionChanged += (_, _) => RefreshPreview();
        PeakChoice.SelectionChanged += (_, _) => RefreshPreview();
        ActualThemeVariantChanged += (_, _) =>
        {
            if (PaletteChoice.SelectedItem is PaletteOption palette)
                RefreshPaletteLibrary(palette.Index, palette.Id, refreshPreview: false);
            PaintPreview();
        };
        var pages = new[] { GeneralPage, AppearancePage, DevicesPage, HistoryPage, SensorsPage, TrafficPage, BackgroundPage, CapturePage, UpdatesPage };
        Sections.SelectionChanged += (_, _) =>
        {
            for (var index = 0; index < pages.Length; index++)
                pages[index].IsVisible = index == Sections.SelectedIndex;
            if (DevicesPage.IsVisible) SetDeviceChoices(SelectedDevices());
        };
        CancelButton.Click += (_, _) => Close();
        SaveButton.Click += async (_, _) => await CommitAsync();
        InitializeBackgroundPreferences();
        OpenLatest.Click += (_, _) => Close(new PreferenceSelection(SelectedAppearance(), [], SelectedDesktop(), OpenLatest: true));
        RefreshPreview();
    }

    internal void FitToWorkArea(Window owner)
    {
        var screen = owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary;
        if (screen is null) return;

        const double workAreaClearance = 32;
        var workAreaHeight = screen.WorkingArea.Height / screen.Scaling;
        Height = Math.Clamp(workAreaHeight - workAreaClearance, MinHeight, Height);
    }

    private void OnChartPreviewSizeChanged(object? sender, SizeChangedEventArgs args)
    {
        PreviewChart.Height = args.NewSize.Width < 460 ? 132 : 172;
    }

    internal void ShowSection(PreferenceSection section) => Sections.SelectedIndex = (int)section;

    internal Func<Task<string?>>? ClearTrendsRequested { get; set; }

    internal void SetCaptureStatus(string status) => CaptureStatus.Text = status;

    private TemperatureUnit SelectedTemperatureUnit =>
        TemperatureUnitChoice.SelectedIndex == 1 ? TemperatureUnit.Fahrenheit : TemperatureUnit.Celsius;

    private MonitorAppearance SelectedAppearance()
    {
        var palette = PaletteChoice.SelectedItem as PaletteOption;
        return new MonitorAppearance(ThemeChoice.SelectedIndex, palette?.Index ?? 0,
            GaugeStyles[Math.Max(0, GaugeChoice.SelectedIndex)].Style,
            PeakChoice.SelectedIndex < 0 ? 2 : Peaks[PeakChoice.SelectedIndex],
            _customPalettes.ToArray(), palette?.Id, SelectedTemperatureUnit).Normalize();
    }

    private void RefreshPreview()
    {
        SaveStatus.Text = "";
        var appearance = SelectedAppearance();
        RequestedThemeVariant = appearance.Theme == 0
            ? Application.Current?.PlatformSettings?.GetColorValues().ThemeVariant == PlatformThemeVariant.Dark ? ThemeVariant.Dark : ThemeVariant.Light
            : appearance.Variant;
        PaintPreview();
    }

    private void PaintPreview()
    {
        var appearance = SelectedAppearance();
        appearance.ApplySurfaces(Resources, ActualThemeVariant == ThemeVariant.Dark);
        appearance.ApplyPalette(this);
        for (var index = 0; index < _preview.Length; index++)
        {
            var (gauge, reading) = _preview[index];
            if (this.TryFindResource(MonitorAppearance.MetricKeys[index], ActualThemeVariant, out var resource) &&
                resource is IBrush brush)
                gauge.Accent = brush;
            gauge.SetPresentation(appearance.Gauge, compact: false);
            var peak = PreviewPeak(reading, appearance.Peak);
            gauge.Update(reading, peak, $"{reading * 100:F1}%", "", $"{peak * 100:F1}%", null);
        }
        PreviewChart.TemperatureUnit = appearance.Temperature;
        PreviewChart.InvalidateVisual();
    }

    private static double PreviewPeak(double reading, int minutes) =>
        Math.Min(1, reading + (minutes switch
        {
            1 => 0.08,
            2 => 0.12,
            5 => 0.18,
            _ => 0.22
        }));

    private (MeterGauge, double) PreviewGauge(string name, double reading)
    {
        var gauge = new MeterGauge { Title = name, Margin = new Thickness(3) };
        PreviewGauges.Children.Add(gauge);
        return (gauge, reading);
    }

    private static MonitorSample[] PreviewSamples()
    {
        var start = DateTimeOffset.Now.AddSeconds(-24);
        return Enumerable.Range(0, 25).Select(index =>
            new MonitorSample(start.AddSeconds(index), 36 + 12 * Math.Sin(index / 3d), [], 0,
                MonotonicTimestamp: index)
            {
                Resources = new ResourceSample
                {
                    TotalMemoryBytes = 100,
                    UsedMemoryBytes = (ulong)(65 + 5 * Math.Sin(index / 4d)),
                    DiskActivePercent = 21 + 10 * Math.Cos(index / 2d),
                    SecondaryDiskActivePercent = 13 + 6 * Math.Sin(index / 2d),
                    GpuPercent = 52 + 16 * Math.Sin(index / 4d + 1),
                    ReceiveBytesPerSecond = 520_000 + 190_000 * Math.Sin(index / 2d - 1)
                }
            }).ToArray();
    }

    private HistoryChartMode SelectedLiveMode() =>
        (LiveMetricChoice.SelectedItem as LiveChartChoice)?.Mode ?? HistoryChartMode.Overview;

    private DesktopPreferences SelectedDesktop() => new(SelectedDevices(), (StartupView)StartupViewChoice.SelectedIndex,
        AlwaysOnTopChoice.IsChecked == true, LiveRangeChoice.SelectedIndex, SelectedLiveMode(),
        HistoryMetricChoice.SelectedIndex, SelectedMonitoring(),
        new HistoryPreferences(ChartRangeMinutes[Math.Max(0, RetentionChoice.SelectedIndex)],
            KeepHistoryChoice.IsChecked == true, KeepTrendsChoice.IsChecked == true));

    internal void UpdateReadings(MonitorSample sample, LinuxMeterReadings? readings, TcpTrafficSnapshot? traffic)
    {
        UpdateMonitoringReadings(sample, readings, traffic);
        UpdateDeviceReadings(sample.Resources, readings);
        if (SensorsPage.IsVisible) UpdateSensorReadings(sample);
    }

    private void UpdateSensorReadings(MonitorSample sample)
    {
        var resources = sample.Resources;
        var unit = SelectedTemperatureUnit;
        var cpu = TemperatureDisplay.Format(resources.CpuTemperature?.Celsius, unit);
        var gpu = TemperatureDisplay.Format(resources.GpuThermals.FirstOrDefault()?.TemperatureCelsius, unit);
        var disk = TemperatureDisplay.Format(resources.DiskTemperatureCelsius, unit);
        var second = TemperatureDisplay.Format(resources.SecondaryDiskTemperatureCelsius, unit);
        HardwareReadings.Text = SensorsEnabled.IsChecked == true
            ? $"CPU {cpu} · GPU {gpu} · Disk 1 {disk} · Disk 2 {second}"
            : "Temperature and fan sampling disabled.";
        ProcessorReadings.Text = sample.LogicalProcessorPercents is { Count: > 0 } processors
            ? "Logical CPUs  " + string.Join("   ", processors.Select((percent, index) => $"{index + 1}: {Percent(percent)}"))
            : "Logical CPU readings unavailable";
    }

    private async Task CommitAsync()
    {
        if (ReadCaptureRules() is not { } rules) return;
        if (!await ApplyBackgroundPreferenceAsync()) return;
        Close(new PreferenceSelection(SelectedAppearance(), rules, SelectedDesktop(),
            new CaptureReportOptions(EnableCaptures.IsChecked == true, (int)(CaptureCooldown.Value ?? 300),
                CaptureFolder.Text, NotifyCapture.IsChecked == true)));
    }
}
