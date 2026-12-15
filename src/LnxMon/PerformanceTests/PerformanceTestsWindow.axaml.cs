using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using MonCore.Linux.PerformanceTests;

namespace LnxMon.PerformanceTests;

public partial class PerformanceTestsWindow : Window
{
    private static readonly string[] TestTitles =
        ["CPU/GPU Stress Test", "Memory Speed Test", "Disk Speed Test", "Network Speed Test"];
    private static readonly string[] NavigationLabels = ["CPU/GPU", "Memory", "Disk", "Network"];
    private static readonly MonitorIcon[] PageIcons =
        [MonitorIcon.StressTest, MonitorIcon.MemoryTest, MonitorIcon.DiskTest, MonitorIcon.NetworkTest];
    private readonly string?[] _results = new string?[TestTitles.Length];
    private readonly BenchmarkSeries[][] _charts =
    [
        [new("CPU load", "MonitorCpu", null), new("GPU load", "MonitorGpu", DashStyle.Dash)],
        [new("Read", "MonitorMemory", null), new("Write", "MonitorDisk", DashStyle.Dash),
            new("Copy", "MonitorGpu", DashStyle.Dot)],
        [new("Read", "MonitorDisk", null), new("Write", "MonitorGpu", DashStyle.Dash)],
        [new("Download (left)", "MonitorNetwork", null), new("Upload (right)", "MonitorMemory", DashStyle.Dash) { RightAxis = true }]
    ];
    private readonly string?[] _outcomes = new string?[TestTitles.Length];
    private readonly ListBoxItem[] _pages = TestTitles.Select(_ => new ListBoxItem()).ToArray();
    private readonly (string Label, string Value)[]?[] _readings = new (string, string)[]?[TestTitles.Length];
    private DiskPass[] _completedDiskPasses = [];
    private int _displayedPage = -1;
    private int _displayedAction = -2;
    private readonly ComboBox _provider = new() { ItemsSource = new[] { "Automatic (M-Lab)", "Cloudflare" }, SelectedIndex = 0 };
    private readonly CheckBox _consent = new()
    {
        Content = new TextBlock { Text = "I agree to contact this provider and transfer test data", TextWrapping = TextWrapping.Wrap }
    };
    private readonly TextBlock _networkServer = new() { TextWrapping = TextWrapping.Wrap };
    private readonly HyperlinkButton _privacyLink = new() { Content = "Privacy" };
    private readonly HyperlinkButton _termsLink = new() { Content = "Terms" };
    private readonly TextBlock _disclosure = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly StackPanel _networkSetup;
    private string _diskFolder = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private readonly TextBlock _selectedFolder = new() { TextWrapping = TextWrapping.Wrap };
    private bool _diskReady;
    private readonly ComboBox _diskSize = new() { ItemsSource = new[] { "256 MiB", "1 GiB", "2 GiB" }, SelectedIndex = 0 };
    private readonly ComboBox _diskPasses = new() { ItemsSource = new[] { 1, 3, 5 }, SelectedIndex = 1 };
    private readonly TextBlock _diskBudget = new() { TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly StackPanel _diskSetup;
    private readonly ComboBox _duration = new() { ItemsSource = new[] { 30, 60, 120, 300 }, SelectedIndex = 1 };
    private readonly NumericUpDown _cpuLimit = new() { Minimum = 40, Maximum = 105, Increment = 1, Value = 90 };
    private readonly CheckBox _useCpuLimit = new() { Content = "Stop at a CPU temperature limit" };
    private readonly WrapPanel _stressSetup;
    private readonly RadioButton _cpuMode = new() { GroupName = "StressWorkload", Content = "CPU", IsChecked = true };
    private readonly RadioButton _gpuMode = new() { GroupName = "StressWorkload", Content = "GPU", IsEnabled = false };
    private readonly RadioButton _combinedMode = new() { GroupName = "StressWorkload", Content = "CPU + GPU", IsEnabled = false };
    private readonly ComboBox _adapter = new();
    private readonly StackPanel _adapterField;
    private readonly NumericUpDown _gpuLimit = new() { Minimum = 40, Maximum = 105, Increment = 1, Value = 90 };
    private readonly CheckBox _useGpuLimit = new() { Content = "Stop at a GPU temperature limit" };
    private readonly TextBlock _gpuAvailability = new() { TextWrapping = TextWrapping.Wrap };
    private readonly BenchmarkSeries[] _gpuPhases =
    [
        new("Shader", "MonitorGpu", null),
        new("Geometry", "MonitorMemory", DashStyle.Dash),
        new("Texture", "MonitorDisk", DashStyle.Dot)
    ];
    private CancellationTokenSource? _run;
    private int _active = -1;
    private string? _phase;
    private bool _closeAfterRun;
    private bool _confirmingClose;

    public PerformanceTestsWindow()
    {
        InitializeComponent();
        Avalonia.Automation.AutomationProperties.SetName(_provider, "Network test provider");
        Avalonia.Automation.AutomationProperties.SetName(_cpuLimit, "CPU temperature limit in degrees Celsius");
        _cpuLimit.IsEnabled = false;
        _useCpuLimit.IsCheckedChanged += (_, _) => _cpuLimit.IsEnabled = _useCpuLimit.IsChecked == true;
        Avalonia.Automation.AutomationProperties.SetName(_gpuLimit, "GPU temperature limit in degrees Celsius");
        _adapterField = Labeled("GPU adapter", _adapter);
        foreach (var button in new[] { _cpuMode, _gpuMode, _combinedMode })
            button.IsCheckedChanged += (_, _) => RefreshPage();

        var workload = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            ItemSpacing = 12,
            Children = { _cpuMode, _gpuMode, _combinedMode }
        };
        _adapter.SelectionChanged += (_, _) => RefreshPage();
        _useGpuLimit.IsCheckedChanged += (_, _) => RefreshPage();
        _stressSetup = new WrapPanel
        {
            ItemSpacing = 24, LineSpacing = 10,
            Children = {
                new StackPanel { Spacing = 5, MaxWidth = 300, Children = {
                    SectionTitle("Configuration"), new TextBlock { Text = "Workload" }, workload,
                    _adapterField, Labeled("Duration (seconds)", _duration), _gpuAvailability
                } },
                new StackPanel { Spacing = 5, MaxWidth = 250, Children = {
                    SectionTitle("Temperature limits"), _useCpuLimit, _cpuLimit, _useGpuLimit, _gpuLimit
                } }
            }
        };
        var chooseFolder = new Button { Content = "Choose test folder…" };
        chooseFolder.Click += async (_, _) =>
        {
            var selected = await StorageProvider.OpenFolderPickerAsync(new() { Title = "Choose a disk test folder" });
            if (selected.FirstOrDefault()?.TryGetLocalPath() is not { } folder) return;
            _diskFolder = folder;
            RefreshPage();
        };
        _diskSetup = new StackPanel
        {
            Spacing = 8,
            Children = { new WrapPanel { ItemSpacing = 18, LineSpacing = 8,
                Children = {
                    new StackPanel { Spacing = 4, MaxWidth = 220, Children = { SectionTitle("Drive"), chooseFolder, _selectedFolder } },
                    new StackPanel { Spacing = 4, MaxWidth = 145, Children = { new TextBlock { Text = "Free space" }, _diskBudget } },
                    Labeled("Test file size", _diskSize), Labeled("Passes", _diskPasses) } } }
        };
        _diskSize.SelectionChanged += (_, _) => RefreshPage();
        _diskPasses.SelectionChanged += (_, _) => RefreshPage();
        _networkSetup = new StackPanel
        {
            Spacing = 8,
            Children = { new WrapPanel { ItemSpacing = 24, LineSpacing = 8, Children = {
                Labeled("Provider", _provider),
                new StackPanel { Spacing = 4, MaxWidth = 230, Children = { new TextBlock { Text = "Tested against" }, _networkServer } }
            } }, _disclosure, _consent,
                new WrapPanel { ItemSpacing = 8, Children = { _privacyLink, _termsLink } } }
        };
        _provider.SelectionChanged += (_, _) =>
        {
            _consent.IsChecked = false;
            UpdateNetworkPolicy();
            _networkServer.Text = "—";
            _results[3] = _outcomes[3] = null;
            foreach (var series in _charts[3]) series.Points.Clear();
            _readings[3] = null;
            SetSidebarStatus(3, null);
            RefreshPage();
        };
        UpdateNetworkPolicy();
        _networkServer.Text = "—";
        _consent.IsCheckedChanged += (_, _) => RefreshPage();
        for (var page = 0; page < _pages.Length; page++) SetSidebarStatus(page, null);
        Navigation.ItemsSource = _pages;
        Footer.SizeChanged += (_, _) => PositionFooter();
        PageScroll.SizeChanged += (_, _) =>
        {
            if (_displayedPage == 0)
            {
                PositionGpuPreview();
                UpdateReadings(0);
            }
        };
        GpuLegend.Content = CreateLegend(_gpuPhases);
        TemperatureLegend.Content = CreateLegend(_temperatures);
        DiskChartPass.SelectionChanged += (_, _) =>
        {
            if (_displayedPage == 2) UpdatePrimaryChart(2);
        };
        Closed += (_, _) => ResetGpuPreview();
        Navigation.SelectionChanged += (_, _) => RefreshPage();
        Run.Click += async (_, _) => await RunOrStopAsync();
        AddHandler(KeyDownEvent, OnRunShortcut, RoutingStrategies.Tunnel);
        Copy.Click += async (_, _) =>
        {
            if (Navigation.SelectedIndex < 0 || _results[Navigation.SelectedIndex] is not { } result ||
                Clipboard is not { } clipboard) return;
            try { await clipboard.SetTextAsync(result); }
            catch (Exception error) when (error is InvalidOperationException or IOException or NotSupportedException)
            {
                Status.Text = "The clipboard is unavailable.";
            }
        };
        Opened += async (_, _) => await DiscoverGpusAsync();
        Navigation.SelectedIndex = 0;
        RefreshPage();
    }

    private void RefreshPage()
    {
        var page = Navigation.SelectedIndex;
        if (page < 0) return;
        if (_displayedPage != page)
        {
            _displayedPage = page;
            PageScroll.Offset = default;
            ChartLegend.Content = page == 2
                ? new TextBlock { Text = "Read (solid) · Write (dashed)" }
                : CreateLegend(_charts[page]);
        }
        Heading.Text = TestTitles[page];
        Description.Text = page switch
        {
            0 => "Stress the CPU, a Vulkan GPU, or both. The run starts with five seconds of warm-up.",
            1 => "Measure single-threaded read, write and copy bandwidth and dependent-load latency using two 256 MiB buffers.",
            2 => "Measure sequential direct writes and reads using a temporary file on a local filesystem.",
            3 => "Measure download and upload throughput to an internet speed-test provider.",
            _ => "This test is unavailable."
        };
        Setup.Content = page switch { 0 => _stressSetup, 2 => _diskSetup, 3 => _networkSetup, _ => null };
        _stressSetup.IsEnabled = _active != 0;
        _adapterField.IsVisible = _useGpuLimit.IsVisible = _gpuLimit.IsVisible = _cpuMode.IsChecked != true;
        _useCpuLimit.IsVisible = _cpuLimit.IsVisible = _gpuMode.IsChecked != true;
        _gpuLimit.IsEnabled = _useGpuLimit.IsChecked == true;
        _diskSetup.IsEnabled = _active != 2;
        if (page == 2) RefreshDiskBudget();
        _networkSetup.IsEnabled = _active != 3;
        UpdatePrimaryChart(page);
        PositionGpuPreview();
        GpuPlot.IsVisible = page == 0 && _gpuPhases.Any(line => line.Points.Count > 0);
        GpuChart.Update(_gpuPhases, "Seconds", "Frames/s");
        UpdateReadings(page);
        Copy.IsEnabled = _results[page] is not null;
        Run.IsEnabled = _run is { } current ? !current.IsCancellationRequested : CanStart(page);
        if (_displayedAction != _active)
        {
            _displayedAction = _active;
            var action = _active >= 0 ? $"Stop {TestTitles[_active]}" : "Start test";
            Run.Content = MonitorButton.Label(_active >= 0 ? MonitorIcon.Stop : MonitorIcon.Play, action);
            AutomationProperties.SetName(Run, action);
        }
        ActiveTitle.IsVisible = _active >= 0;
        ActiveTitle.Text = _active >= 0 ? TestTitles[_active] : null;
        Status.Text = _run switch
        {
            null => _outcomes[page],
            { IsCancellationRequested: true } => "Stopping…",
            _ when _phase is not null => _phase,
            _ => "Running…"
        };
    }

    private void UpdatePrimaryChart(int page)
    {
        DiskChartPass.IsVisible = page == 2 && _diskSeries.Count > 0;
        DiskPassLegend.IsVisible = DiskChartPass.IsVisible && DiskChartPass.SelectedIndex == 0;
        var hasTemperatures = page == 0 &&
            (_temperatures.Any(line => line.Points.Count > 0) || _temperatureGuides.Length > 0);
        TemperatureLegend.IsVisible = hasTemperatures;
        var series = page switch
        {
            0 when hasTemperatures => [.. _charts[0], .. _temperatures],
            2 => SelectedDiskSeries(),
            _ => _charts[page]
        };
        ChartHeading.Text = page switch
        {
            0 => "Utilization over time", 1 => "Bandwidth by pass", 2 => "Throughput over time",
            _ => "Throughput over time"
        };
        LiveChart.IsVisible = series.Any(line => line.Points.Count > 0);
        ChartEmpty.IsVisible = !LiveChart.IsVisible;
        ChartEmpty.Text = page < 2 ? "The chart starts with the test." : "Throughput appears when measurements are available.";
        var legend = string.Join(" · ", series.Select(line =>
            $"{line.Name} ({(line.Dash == null ? "solid" : line.Dash == DashStyle.Dash ? "dashed" : "dotted")})"));
        var unit = page switch { 0 => "% utilization", 1 => "GB/s", 2 => "MB/s", _ => "Mbps" };
        Avalonia.Automation.AutomationProperties.SetName(LiveChart, $"{legend}, {unit}");
        LiveChart.Update(series, page == 1 ? "Pass" : page == 2 ? "Seconds from phase start" : "Seconds", unit,
            DiskPassLegend.IsVisible && _highlightedDiskPass > 0 ? _diskSeries[_highlightedDiskPass - 1] : null,
            rightUnit: page == 3 ? "Mbps" : hasTemperatures ? "°C" : null,
            rightGuides: hasTemperatures ? _temperatureGuides : null);
    }

    private void UpdateNetworkPolicy()
    {
        var cloudflare = _provider.SelectedIndex == 1;
        _disclosure.Text = cloudflare
            ? "Cloudflare receives your public IP address and measurement traffic."
            : "M-Lab collects and publishes your public IP address and test results.";
        _privacyLink.NavigateUri = new Uri(cloudflare
            ? "https://www.cloudflare.com/privacypolicy/" : "https://www.measurementlab.net/privacy/");
        _termsLink.NavigateUri = new Uri(cloudflare
            ? "https://www.cloudflare.com/website-terms/" : "https://www.measurementlab.net/aup/");
    }

    private int FileSizeMiB => _diskSize.SelectedIndex switch { 1 => 1024, 2 => 2048, _ => 256 };
    private int DiskPassCount => _diskPasses.SelectedItem is int count ? count : 3;

    private static StackPanel Labeled(string label, ComboBox input)
    {
        Avalonia.Automation.AutomationProperties.SetName(input, label);
        return new StackPanel { Spacing = 4, Children = { new TextBlock { Text = label }, input } };
    }

    private void RefreshDiskBudget()
    {
        _selectedFolder.Text = _diskFolder;
        _diskReady = false;
        try
        {
            if (!File.Exists(BundledWorker.Disk.Value))
            {
                _diskBudget.Text = "The bundled disk test worker is unavailable in this build.";
                return;
            }
            var free = DiskBenchmark.AvailableSpace(_diskFolder);
            _diskReady = free >= (FileSizeMiB + 64L) * 1024 * 1024;
            _diskBudget.Text = $"{free / (1024d * 1024 * 1024):0.00} GiB available · " +
                $"Planned writes: {FileSizeMiB * DiskPassCount} MiB";
            if (!_diskReady) _diskBudget.Text += " · Insufficient free space";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _diskBudget.Text = error.Message;
        }
    }

    private bool CanStart(int page) => page switch
    {
        0 => _cpuMode.IsChecked == true || _adapter.SelectedItem is VulkanAdapter,
        1 => true,
        2 => _diskReady,
        3 => _consent.IsChecked == true,
        _ => false
    };

    private async Task RunOrStopAsync()
    {
        if (_run is { } active)
        {
            active.Cancel();
            RefreshPage();
            return;
        }

        var page = Navigation.SelectedIndex;
        if (!CanStart(page)) return;
        using var cancellation = new CancellationTokenSource();
        _run = cancellation;
        _active = page;
        _phase = null;
        _results[page] = null;
        _readings[page] = null;
        if (page == 0)
        {
            _stressReadings = [];
            ResetStressPreview();
        }
        if (page == 2)
        {
            _completedDiskPasses = [];
            _diskSeries.Clear();
            _highlightedDiskPass = 0;
            DiskPassLegend.Children.Clear();
            DiskChartPass.ItemsSource = new[] { "All passes", "Latest pass" };
            DiskChartPass.SelectedIndex = 0;
        }
        if (page == 3) _networkServer.Text = "—";
        foreach (var series in _charts[page]) series.Points.Clear();
        if (page == 0)
            foreach (var series in _gpuPhases) series.Points.Clear();
        SetSidebarStatus(page, "Running");
        RefreshPage();
        var outcome = "Completed";
        try
        {
            outcome = page switch
            {
                0 => await RunStressAsync(page, cancellation),
                1 => await RunMemoryAsync(page, cancellation),
                2 => await RunDiskAsync(page, cancellation),
                _ => await RunNetworkAsync(page, cancellation)
            };
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            outcome = "Stopped";
        }
        catch (Exception exception)
        {
            outcome = $"Failed. {exception.Message}";
        }
        finally
        {
            if (_results[page] is { } result) _results[page] = $"{outcome}\n{result}";
            _outcomes[page] = outcome;
            SetSidebarStatus(page, outcome.Split(['.', '·'], 2)[0].TrimEnd());
            _run = null;
            _active = -1;
            RefreshPage();
            if (_closeAfterRun) Close();
        }
    }

    private async Task DiscoverGpusAsync()
    {
        _gpuAvailability.Text = "Checking Vulkan adapters…";
        VulkanAdapter[] adapters = [];
        try
        {
            adapters = await GpuStress.DiscoverAsync(BundledWorker.Vulkan.Value, CancellationToken.None);
            _gpuAvailability.Text = adapters.Length == 0 ? "No supported hardware Vulkan 1.3 adapter is available." : "";
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            _gpuAvailability.Text = "Vulkan adapter discovery failed.";
        }

        if (adapters.Length == 0) return;
        _adapter.ItemsSource = adapters;
        _adapter.SelectedIndex = 0;
        _gpuMode.IsEnabled = _combinedMode.IsEnabled = true;
        RefreshPage();
    }

    private async Task<string> RunStressAsync(int page, CancellationTokenSource cancellation)
    {
        var seconds = (int)_duration.SelectedItem!;
        var mode = _gpuMode.IsChecked == true ? "GPU" : _combinedMode.IsChecked == true ? "CPU + GPU" : "CPU";
        var adapter = _adapter.SelectedItem as VulkanAdapter;
        var cpuLimit = _useCpuLimit.IsChecked == true ? (double?)_cpuLimit.Value : null;
        var gpuLimit = _useGpuLimit.IsChecked == true ? (double?)_gpuLimit.Value : null;
        var guides = new List<BenchmarkGuide>(2);
        if (mode != "GPU" && cpuLimit is { } cpuThreshold)
            guides.Add(new("CPU stop", "MonitorCpu", cpuThreshold));
        if (mode != "CPU" && gpuLimit is { } gpuThreshold)
            guides.Add(new("GPU stop", "MonitorGpu", gpuThreshold));
        _temperatureGuides = [.. guides];
        var elapsed = 0d;
        double? cpuRate = null, cpuLoad = null, gpuLoad = null;
        double? cpuTemperature = null, gpuTemperature = null, peakCpu = null, peakGpu = null;
        var rates = new double?[3];

        void Show()
        {
            var live = new List<StressReading>(2);
            var readings = new List<(string, string)> { ("Workload", $"{mode} v1"), ("Elapsed", $"{elapsed:0.0} s") };
            if (mode != "GPU")
            {
                live.Add(new("CPU", Reading(cpuLoad, "%"), Reading(cpuTemperature, "°C"),
                    Reading(peakCpu, "°C"), Reading(cpuRate, "M iter/s")));
                readings.Add(("CPU throughput", Reading(cpuRate, "million iterations/s")));
                readings.Add(("Peak CPU temperature", Reading(peakCpu, "°C")));
            }
            if (mode != "CPU")
            {
                var currentPhaseRate = rates.LastOrDefault(rate => rate.HasValue);
                live.Add(new("GPU", Reading(gpuLoad, "%"), Reading(gpuTemperature, "°C"),
                    Reading(peakGpu, "°C"), Reading(currentPhaseRate, "frames/s")));
                readings.Add(("Adapter", adapter!.Name));
                readings.Add(("Peak GPU temperature", Reading(peakGpu, "°C")));
                readings.Add(("Shader", Reading(rates[0], "frames/s")));
                readings.Add(("Geometry", Reading(rates[1], "frames/s")));
                readings.Add(("Texture", Reading(rates[2], "frames/s")));
            }
            _stressReadings = [.. live];
            SetReadings(page, [.. readings]);
            RefreshPage();
        }

        var cpuProgress = new Progress<CpuStressSample>(sample =>
        {
            if (_run != cancellation) return;
            elapsed = Math.Max(elapsed, sample.Seconds);
            if (sample.MillionsPerSecond > 0) cpuRate = sample.MillionsPerSecond;
            cpuLoad = sample.Utilization;
            cpuTemperature = sample.Temperature;
            if (sample.Utilization is { } load) _charts[page][0].Points.Add(new(sample.Seconds, load));
            ShowCpuPreview(sample.Cores);
            if (sample.Temperature is { } current)
            {
                peakCpu = Math.Max(peakCpu ?? current, current);
                _temperatures[0].Points.Add(new(sample.Seconds, current));
            }
            Show();
        });
        var gpuProgress = new Progress<GpuStressSample>(sample =>
        {
            if (_run != cancellation) return;
            elapsed = Math.Max(elapsed, sample.Seconds);
            gpuLoad = sample.Utilization;
            gpuTemperature = sample.Temperature;
            if (sample.Utilization is { } load) _charts[page][1].Points.Add(new(sample.Seconds, load));
            if (sample.Temperature is { } current)
            {
                peakGpu = Math.Max(peakGpu ?? current, current);
                _temperatures[1].Points.Add(new(sample.Seconds, current));
            }
            if (sample.Phase is >= 0 and < 3)
            {
                rates[sample.Phase] = sample.FramesPerSecond;
                _gpuPhases[sample.Phase].Points.Add(new(sample.Seconds, sample.FramesPerSecond));
            }
            _phase = $"GPU · {GpuStressSample.PhaseName(sample.Phase)}";
            Show();
        });

        using var combined = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
        async Task<string> Supervise(Func<Task<string>> run)
        {
            try
            {
                var outcome = await run().ConfigureAwait(false);
                if (outcome != "Completed") combined.Cancel();
                return outcome;
            }
            catch
            {
                combined.Cancel();
                throw;
            }
        }

        var preview = new Progress<byte[]>(pixels =>
        {
            if (_run == cancellation && !cancellation.IsCancellationRequested) ShowGpuPreview(pixels);
        });
        var workloads = new List<Task<string>>();
        if (mode != "GPU")
            workloads.Add(Supervise(() => Task.Run(() => CpuStress.RunAsync(seconds, cpuLimit, cpuProgress, combined.Token))));
        if (mode != "CPU")
            workloads.Add(Supervise(() => Task.Run(() => GpuStress.RunAsync(BundledWorker.Vulkan.Value, adapter!, seconds, gpuLimit, gpuProgress, combined.Token, preview))));
        var all = Task.WhenAll(workloads);
        try { await all; }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && all.IsCanceled) { }
        cancellation.Token.ThrowIfCancellationRequested();
        return workloads.Where(task => task.IsCompletedSuccessfully).Select(task => task.Result)
            .FirstOrDefault(outcome => outcome != "Completed") ?? "Completed";
    }

    private async Task<string> RunMemoryAsync(int page, CancellationTokenSource cancellation)
    {
        var passes = new List<MemoryBandwidth>();

        void ShowBandwidth(double? latency = null)
        {
            SetReadings(page,
                ("Sequential read", Reading(Median(passes.Select(value => value.Read)), "GB/s")),
                ("Sequential write", Reading(Median(passes.Select(value => value.Write)), "GB/s")),
                ("Memory copy", Reading(Median(passes.Select(value => value.Copy)), "GB/s")),
                ("Random-access latency", Reading(latency, "ns")),
                ("Working set", "256 MiB per buffer"),
                ("Completed bandwidth passes", passes.Count.ToString()));
        }

        var progress = new Progress<MemoryBandwidth>(sample =>
        {
            if (_run != cancellation) return;
            passes.Add(sample);
            _charts[page][0].Points.Add(new(passes.Count, sample.Read));
            _charts[page][1].Points.Add(new(passes.Count, sample.Write));
            _charts[page][2].Points.Add(new(passes.Count, sample.Copy));
            ShowBandwidth();
            RefreshPage();
        });
        var completed = await Task.Run(() => MemoryBenchmark.Run(progress, cancellation.Token));
        passes = completed.Select(pass => pass.Bandwidth).ToList();
        ShowBandwidth(Median(completed.Select(pass => pass.Latency)));
        return "Completed";
    }

    private async Task<string> RunDiskAsync(int page, CancellationTokenSource cancellation)
    {
        var folder = _diskFolder;
        var size = FileSizeMiB;
        var count = DiskPassCount;
        var passes = new List<DiskPass>();

        void ShowPasses()
        {
            _completedDiskPasses = [.. passes];
            SetReadings(page, ("Test folder", folder), ("File size", $"{size} MiB"), ("Passes", $"{passes.Count}/{count}"),
                ("Median read", Reading(Median(passes.Select(pass => pass.ReadRate)), "MB/s")),
                ("Median write", Reading(Median(passes.Select(pass => pass.WriteRate)), "MB/s")));
            _results[page] += "\n" + string.Join("\n", passes.Select((pass, index) =>
                $"Pass {index + 1}: {pass.ReadRate:0.00} MB/s read · {pass.WriteRate:0.00} MB/s write"));
        }

        var progress = new Progress<DiskPass>(pass =>
        {
            if (_run != cancellation) return;
            passes.Add(pass);
            ShowPasses();
            RefreshPage();
        });
        var throughput = new Progress<DiskThroughputSample>(sample =>
        {
            if (_run != cancellation || cancellation.IsCancellationRequested) return;
            AddDiskSample(sample);
        });
        var completed = await Task.Run(() =>
            DiskBenchmark.RunAsync(BundledWorker.Disk.Value, folder, size, count, progress, cancellation.Token, throughput));
        passes = completed.ToList();
        ShowPasses();
        return "Completed";
    }

    private async Task<string> RunNetworkAsync(int page, CancellationTokenSource cancellation)
    {
        var cloudflare = _provider.SelectedIndex == 1;
        var provider = cloudflare ? "Cloudflare HTTPS" : "M-Lab NDT7";
        var latencyLabel = cloudflare ? "HTTP request latency" : "Minimum TCP RTT";
        string? server = null;
        double? download = null;
        double? upload = null;

        void ShowNetwork(double? latency = null, long? bytes = null) =>
            SetReadings(page, ("Provider", provider), ("Tested against", server ?? "Unavailable"),
                ("Download", Reading(download, "Mbps")), ("Upload", Reading(upload, "Mbps")),
                (latencyLabel, Reading(latency, "ms")), ("Transfer", Reading(bytes / 1_000_000d, "MB")));

        var progress = new Progress<SpeedTestUpdate>(update =>
        {
            if (_run != cancellation) return;
            server = update.Server ?? server;
            _networkServer.Text = server ?? "—";
            if (update.Point is { } point)
                _charts[page][point.Phase == SpeedTestPhase.Download ? 0 : 1].Points.Add(new(point.Seconds, point.Mbps));
            if (update.Mbps is { } rate)
            {
                if (update.Phase == SpeedTestPhase.Download) download = rate;
                if (update.Phase == SpeedTestPhase.Upload) upload = rate;
                ShowNetwork();
            }
            _phase = update.Phase switch
            {
                SpeedTestPhase.FindingServer => "Network · Finding server…",
                SpeedTestPhase.Latency => "Network · Measuring latency…",
                SpeedTestPhase.Download => "Network · Downloading…",
                _ => "Network · Uploading…"
            };
            RefreshPage();
        });
        var result = cloudflare
            ? await CloudflareSpeedTestClient.RunAsync(progress, cancellation.Token)
            : await Ndt7Client.RunAsync(progress, cancellation.Token);
        download = result.DownloadMbps;
        upload = result.UploadMbps;
        ShowNetwork(result.LatencyMs, result.Bytes);
        return result.Interrupted ? "Interrupted" : "Completed";
    }

    private static string Reading(double? value, string unit) =>
        value is { } number ? $"{number:0.00} {unit}" : "Unavailable";

    private static double Median(IEnumerable<double> values)
    {
        var ordered = values.Order().ToArray();
        return (ordered[(ordered.Length - 1) / 2] + ordered[ordered.Length / 2]) / 2;
    }

    private async void OnRunShortcut(object? sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.F5 || e.KeyModifiers != KeyModifiers.None || !Run.IsEnabled) return;
        e.Handled = true;
        await RunOrStopAsync();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (_run is null) return;
        e.Cancel = true;
        if (_confirmingClose || _closeAfterRun) return;
        _confirmingClose = true;
        Avalonia.Threading.Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                if (!await MainWindow.ConfirmHistoryClearAsync(this, "Performance Tests", "Stop and close",
                        "A performance test is running. Stop it and close this window?")) return;
                _closeAfterRun = true;
                if (_run is { } running)
                {
                    running.Cancel();
                    RefreshPage();
                }
                else Close();
            }
            finally { _confirmingClose = false; }
        });
    }
}
