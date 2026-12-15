using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using MonCore.Linux.PerformanceTests;

namespace LnxMon.PerformanceTests;

public partial class PerformanceTestsWindow : Window
{
    private static readonly string[] Names = ["CPU/GPU", "Memory", "Disk", "Network"];
    private readonly string?[] _results = new string?[Names.Length];
    private readonly BenchmarkSeries[][] _charts =
    [
        [new("CPU load", "MonitorCpu", null), new("GPU load", "MonitorGpu", DashStyle.Dash)],
        [new("Read", "MonitorMemory", null), new("Write", "MonitorDisk", DashStyle.Dash),
            new("Copy", "MonitorGpu", DashStyle.Dot)],
        [new("Read", "MonitorDisk", null), new("Write", "MonitorGpu", DashStyle.Dash)],
        [new("Download", "MonitorNetwork", null), new("Upload", "MonitorMemory", DashStyle.Dash)]
    ];
    private readonly string?[] _outcomes = new string?[Names.Length];
    private readonly ListBoxItem[] _pages = Names.Select(name => new ListBoxItem { Content = name }).ToArray();
    private readonly ComboBox _provider = new() { ItemsSource = new[] { "M-Lab NDT7", "Cloudflare HTTPS" }, SelectedIndex = 0 };
    private readonly CheckBox _consent = new() { Content = "I agree to contact this provider and transfer test data" };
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
    private readonly StackPanel _stressSetup;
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

        var workload = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 12,
            Children = { _cpuMode, _gpuMode, _combinedMode }
        };
        _adapter.SelectionChanged += (_, _) => RefreshPage();
        _useGpuLimit.IsCheckedChanged += (_, _) => RefreshPage();
        _stressSetup = new StackPanel
        {
            Spacing = 8,
            Children = { new TextBlock { Text = "Workload" }, workload, _adapterField, Labeled("Duration (seconds)", _duration),
                _useCpuLimit, _cpuLimit, _useGpuLimit, _gpuLimit, _gpuAvailability }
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
            Children = { chooseFolder, _selectedFolder, Labeled("Test file size", _diskSize),
                Labeled("Passes", _diskPasses), _diskBudget }
        };
        _diskSize.SelectionChanged += (_, _) => RefreshPage();
        _diskPasses.SelectionChanged += (_, _) => RefreshPage();
        _networkSetup = new StackPanel { Spacing = 8, Children = { _provider, _disclosure, _consent } };
        _provider.SelectionChanged += (_, _) =>
        {
            _consent.IsChecked = false;
            _results[3] = _outcomes[3] = null;
            foreach (var series in _charts[3]) series.Points.Clear();
            _pages[3].Content = Names[3];
            RefreshPage();
        };
        _consent.IsCheckedChanged += (_, _) => RefreshPage();
        Navigation.ItemsSource = _pages;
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
        Heading.Text = Names[page];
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
        _disclosure.Text = _provider.SelectedIndex == 0
            ? "M-Lab collects and publishes your public IP address and test results. See measurementlab.net/privacy/."
            : "Cloudflare receives your public IP address and measurement traffic. See cloudflare.com/privacypolicy/.";
        _networkSetup.IsEnabled = _active != 3;
        var series = _charts[page];
        LiveChart.IsVisible = ChartLegend.IsVisible = series.Any(line => line.Points.Count > 0);
        var legend = string.Join(" · ", series.Select(line =>
            $"{line.Name} ({(line.Dash == null ? "solid" : line.Dash == DashStyle.Dash ? "dashed" : "dotted")})"));
        ChartLegend.Text = legend;
        var unit = page switch { 0 => "% utilization", 1 => "GB/s", 2 => "MB/s", _ => "Mbps" };
        Avalonia.Automation.AutomationProperties.SetName(LiveChart, $"{legend}, {unit}");
        LiveChart.Update(series, page is 1 or 2 ? "Pass" : "Seconds", unit);
        GpuChart.IsVisible = GpuLegend.IsVisible = page == 0 && _gpuPhases.Any(line => line.Points.Count > 0);
        GpuLegend.Text = "GPU throughput · Shader (solid) · Geometry (dashed) · Texture (dotted)";
        GpuChart.Update(_gpuPhases, "Seconds", "Frames/s");
        Result.Text = _results[page];
        Copy.IsEnabled = _results[page] is not null;
        Run.IsEnabled = _run is { } current ? !current.IsCancellationRequested : CanStart(page);
        Run.Content = _active >= 0 ? $"Stop {Names[_active]} test" : "Start test";
        Status.Text = _active >= 0
            ? (_run!.IsCancellationRequested ? $"Stopping {Names[_active]}…" : _phase ?? $"Running {Names[_active]}…")
            : _outcomes[page];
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
        if (!DiskBenchmark.IsAvailable)
        {
            _diskBudget.Text = "Install the fio storage benchmark package to run this test.";
            return;
        }
        try
        {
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
        foreach (var series in _charts[page]) series.Points.Clear();
        if (page == 0)
            foreach (var series in _gpuPhases) series.Points.Clear();
        _pages[page].Content = $"{Names[page]} · Running";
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
            _pages[page].Content = $"{Names[page]} · {outcome.Split('.')[0]}";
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
            adapters = await GpuStress.DiscoverAsync(VulkanWorker.Path, CancellationToken.None);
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
        var elapsed = 0d;
        double? cpuRate = null, peakCpu = null, peakGpu = null;
        var rates = new double?[3];

        void Show()
        {
            _results[page] = $"Workload: {mode} v1\nElapsed: {elapsed:0.0} s";
            if (mode != "GPU")
                _results[page] += $"\nCPU throughput: {Reading(cpuRate, "million iterations/s")}\n" +
                    $"Peak CPU temperature: {Reading(peakCpu, "°C")}";
            if (mode != "CPU")
                _results[page] += $"\nAdapter: {adapter}\nPeak GPU temperature: {Reading(peakGpu, "°C")}\n" +
                    $"Shader: {Reading(rates[0], "frames/s")}\nGeometry: {Reading(rates[1], "frames/s")}\n" +
                    $"Texture: {Reading(rates[2], "frames/s")}";
            RefreshPage();
        }

        var cpuProgress = new Progress<CpuStressSample>(sample =>
        {
            if (_run != cancellation) return;
            elapsed = Math.Max(elapsed, sample.Seconds);
            if (sample.MillionsPerSecond > 0) cpuRate = sample.MillionsPerSecond;
            if (sample.Utilization is { } load) _charts[page][0].Points.Add(new(sample.Seconds, load));
            if (sample.Temperature is { } current) peakCpu = Math.Max(peakCpu ?? current, current);
            Show();
        });
        var gpuProgress = new Progress<GpuStressSample>(sample =>
        {
            if (_run != cancellation) return;
            elapsed = Math.Max(elapsed, sample.Seconds);
            if (sample.Utilization is { } load) _charts[page][1].Points.Add(new(sample.Seconds, load));
            if (sample.Temperature is { } current) peakGpu = Math.Max(peakGpu ?? current, current);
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

        var workloads = new List<Task<string>>();
        if (mode != "GPU")
            workloads.Add(Supervise(() => Task.Run(() => CpuStress.RunAsync(seconds, cpuLimit, cpuProgress, combined.Token))));
        if (mode != "CPU")
            workloads.Add(Supervise(() => Task.Run(() => GpuStress.RunAsync(VulkanWorker.Path, adapter!, seconds, gpuLimit, gpuProgress, combined.Token))));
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

        void ShowBandwidth()
        {
            _results[page] = $"Completed bandwidth passes: {passes.Count}\n" +
                $"Working set: 256 MiB per buffer\nRead: {Median(passes.Select(value => value.Read)):0.00} GB/s\n" +
                $"Write: {Median(passes.Select(value => value.Write)):0.00} GB/s\n" +
                $"Copy: {Median(passes.Select(value => value.Copy)):0.00} GB/s";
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
        ShowBandwidth();
        _results[page] += $"\nLatency: {Median(completed.Select(pass => pass.Latency)):0.0} ns";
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
            _results[page] = $"Test folder: {folder}\nFile size: {size} MiB\nPasses: {passes.Count}/{count}\n" +
                $"Median read: {Median(passes.Select(pass => pass.ReadRate)):0.00} MB/s\n" +
                $"Median write: {Median(passes.Select(pass => pass.WriteRate)):0.00} MB/s\n" +
                string.Join("\n", passes.Select((pass, index) =>
                    $"Pass {index + 1}: {pass.ReadRate:0.00} MB/s read · {pass.WriteRate:0.00} MB/s write"));
        }

        var progress = new Progress<DiskPass>(pass =>
        {
            if (_run != cancellation) return;
            passes.Add(pass);
            _charts[page][0].Points.Add(new(passes.Count, pass.ReadRate));
            _charts[page][1].Points.Add(new(passes.Count, pass.WriteRate));
            ShowPasses();
            RefreshPage();
        });
        var completed = await Task.Run(() => DiskBenchmark.RunAsync(folder, size, count, progress, cancellation.Token));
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

        string Summary(double? latency = null, long? bytes = null) =>
            $"Provider: {provider}\nServer: {server ?? "Unavailable"}\n" +
            $"Download: {Reading(download, "Mbps")}\nUpload: {Reading(upload, "Mbps")}\n" +
            $"{latencyLabel}: {Reading(latency, "ms")}\n" +
            $"Transfer: {Reading(bytes / 1_000_000d, "MB")}";

        var progress = new Progress<SpeedTestUpdate>(update =>
        {
            if (_run != cancellation) return;
            server = update.Server ?? server;
            if (update.Point is { } point)
                _charts[page][point.Phase == SpeedTestPhase.Download ? 0 : 1].Points.Add(new(point.Seconds, point.Mbps));
            if (update.Mbps is { } rate)
            {
                if (update.Phase == SpeedTestPhase.Download) download = rate;
                if (update.Phase == SpeedTestPhase.Upload) upload = rate;
                _results[page] = Summary();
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
        _results[page] = Summary(result.LatencyMs, result.Bytes);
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
