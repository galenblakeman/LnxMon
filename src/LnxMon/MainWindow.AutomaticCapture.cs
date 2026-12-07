using System.Globalization;
using MonCore.Linux;
using MonCore.Monitoring;

namespace LnxMon;

public partial class MainWindow
{
    private static readonly CaptureMetric[] AutomaticMetrics =
        [CaptureMetric.Cpu, CaptureMetric.Memory, CaptureMetric.PrimaryDisk, CaptureMetric.SecondaryDisk, CaptureMetric.Network];
    private readonly string _captureDirectory = LinuxUsageArchiveStore.StatePath("captures");
    private CaptureRules? _automaticRules;
    private CaptureRuleSetting? _automaticSetting;
    private string? _automaticDevice;
    private Task _automaticSave = Task.CompletedTask;

    private void InitializeAutomaticCapture()
    {
        AutomaticMetricBox.ItemsSource = new[] { "CPU %", "Memory %", "Disk 1 %", "Disk 2 %", "Network Mbps" };
        AutomaticMetricBox.SelectedIndex = 0;
        AutomaticThresholdBox.Text = "90";
        AutomaticHoldBox.Text = "10";
        AutomaticToggleButton.Click += (_, _) => ToggleAutomaticCapture();
        OpenLatestCaptureButton.Click += async (_, _) => await OpenLatestCaptureAsync();
    }

    private void ToggleAutomaticCapture()
    {
        if (_automaticRules is not null)
        {
            _automaticRules = null;
            _automaticSetting = null;
            AutomaticToggleButton.Content = "Enable";
            AutomaticMetricBox.IsEnabled = AutomaticThresholdBox.IsEnabled = AutomaticHoldBox.IsEnabled = true;
            AutomaticStatusText.Text = "Automatic capture disabled.";
            return;
        }
        if (!OperatingSystem.IsLinux() || _session is null || AutomaticMetricBox.SelectedIndex < 0) return;
        var metric = AutomaticMetrics[AutomaticMetricBox.SelectedIndex];
        var minimum = metric == CaptureMetric.Network ? 0.1 : 1;
        var maximum = CaptureRuleSetting.MaximumThreshold(metric);
        if (!double.TryParse(AutomaticThresholdBox.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var threshold)
            || !double.IsFinite(threshold) || threshold < minimum || threshold > maximum
            || !int.TryParse(AutomaticHoldBox.Text, out var hold) || hold is < 1 or > 300)
        {
            AutomaticStatusText.Text = $"Enter a threshold of {minimum}–{maximum} and 1–300 consecutive samples.";
            return;
        }

        _automaticDevice = null;
        _automaticSetting = new CaptureRuleSetting(metric, true, threshold, hold);
        _automaticRules = NewCaptureRules(_automaticSetting);
        AutomaticToggleButton.Content = "Disable";
        AutomaticMetricBox.IsEnabled = AutomaticThresholdBox.IsEnabled = AutomaticHoldBox.IsEnabled = false;
        AutomaticStatusText.Text = "Watching live observations.";
    }

    private static CaptureRules NewCaptureRules(CaptureRuleSetting rule) =>
        new([rule], TimeSpan.FromMinutes(5), Environment.ProcessorCount, ProcessIdentityPolicy.ExactPaths);

    private void ObserveAutomaticCapture(MonitorSample sample)
    {
        if (_automaticRules is null || _automaticSetting is not { } setting || _session is null) return;
        var device = setting.Metric switch
        {
            CaptureMetric.PrimaryDisk => sample.Resources.DiskName,
            CaptureMetric.SecondaryDisk => sample.Resources.SecondaryDiskName,
            CaptureMetric.Network => sample.Resources.NetworkId,
            _ => null
        };
        if (device != _automaticDevice)
        {
            _automaticRules = NewCaptureRules(setting);
            _automaticDevice = device;
        }
        var matches = _automaticRules.Observe(sample);
        if (matches.Count == 0 || !_automaticSave.IsCompleted) return;

        var fired = matches[0];
        var recording = LinuxIncidentRecording.Capture(_session, fired.Peak, fired.Rule.Metric) with
        {
            Trigger = new IncidentTrigger(fired.Rule.Metric, fired.Rule.Threshold, fired.Rule.Seconds,
                fired.PeakValue, device ?? "", null, null)
        };
        _automaticSave = WriteAutomaticCaptureAsync(recording);
    }

    private async Task WriteAutomaticCaptureAsync(IncidentRecording recording)
    {
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            var file = await Task.Run(() =>
            {
                if (!OperatingSystem.IsLinux()) throw new InvalidDataException("Automatic capture requires Linux.");
                Directory.CreateDirectory(_captureDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                if (Directory.EnumerateFiles(_captureDirectory, "Auto-*.lnxincident").Take(20).Count() >= 20)
                    throw new InvalidDataException("The automatic capture folder already contains 20 files.");
                var filename = $"Auto-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.lnxincident";
                recording.Save(Path.Combine(_captureDirectory, filename), overwrite: false);
                return filename;
            });
            AutomaticStatusText.Text = $"Saved {file}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            AutomaticStatusText.Text = $"Automatic capture failed: {ex.Message}";
        }
    }

    private async Task OpenLatestCaptureAsync()
    {
        try
        {
            var path = await Task.Run(() => Directory.Exists(_captureDirectory)
                ? Directory.EnumerateFiles(_captureDirectory, "Auto-*.lnxincident").Order(StringComparer.Ordinal).LastOrDefault()
                : null);
            if (path is null) AutomaticStatusText.Text = "No automatic captures saved.";
            else await OpenIncidentFileAsync(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AutomaticStatusText.Text = $"Automatic captures unavailable: {ex.Message}";
        }
    }
}
