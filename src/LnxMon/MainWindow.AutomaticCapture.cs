using System.Diagnostics;
using MonCore.Linux;
using MonCore.Monitoring;

namespace LnxMon;

public partial class MainWindow
{
    private CaptureReportOptions _captureReport = new(false);
    private string _captureDirectory => _captureReport.SaveFolder;
    private AutomaticCaptureOption[] _captureOptions = [];
    private ArmedCapture[] _armedCaptures = [];
    private long _nextCaptureJobRefresh;
    private long _captureJobsValidUntil;
    private Task _captureJobRefresh = Task.CompletedTask;
    private Dictionary<string, ProcessLifetimeIdentity> _captureJobHosts = new(StringComparer.Ordinal);
    private DateTimeOffset? _latestCaptureAt;
    private string _captureStatus = "Automatic captures are off.";
    private Task _automaticSave = Task.CompletedTask;

    private sealed class ArmedCapture(AutomaticCaptureOption option, int cooldown)
    {
        internal AutomaticCaptureOption Option { get; } = option;
        internal int Cooldown { get; } = cooldown;
        internal CaptureRules Rules { get; set; } = NewCaptureRules(option, cooldown);
        internal string? Device { get; set; }
        private MonitorSample? _peak;
        private double _peakValue;
        private int _consecutive;
        private DateTimeOffset _lastCapture;
        private DateTimeOffset? _lastObservation;
        private ProcessLifetimeIdentity? _targetHost;
        private int _below;
        private bool _ready = true;

        internal (MonitorSample Peak, double Value)? ObserveTarget(MonitorSample sample, double? value, ProcessLifetimeIdentity? host)
        {
            if (_targetHost != host || _lastObservation is { } last &&
                (sample.Timestamp <= last || sample.Timestamp - last > TimeSpan.FromSeconds(2.5)))
            {
                _consecutive = _below = 0;
                _peak = null;
            }
            _targetHost = host;
            _lastObservation = sample.Timestamp;
            if (sample.IsGap || value is null || value <= Option.Threshold)
            {
                _consecutive = 0;
                _peak = null;
                var margin = Math.Min(5, Option.Threshold / 2);
                _below = !sample.IsGap && value < Option.Threshold - margin ? _below + 1 : 0;
                if (_below >= Option.Seconds) _ready = true;
                return null;
            }
            _below = 0;
            if (!_ready) return null;
            if (_peak is null || value > _peakValue)
            {
                _peak = sample;
                _peakValue = value.Value;
            }
            if (++_consecutive < Option.Seconds || sample.Timestamp - _lastCapture < TimeSpan.FromSeconds(Cooldown))
                return null;
            var result = (_peak, _peakValue);
            _lastCapture = sample.Timestamp;
            _ready = false;
            _consecutive = 0;
            _peak = null;
            return result;
        }

    }

    private void ApplyCaptureOptions(IEnumerable<AutomaticCaptureOption>? options, CaptureReportOptions? report)
    {
        _captureOptions = (options ?? []).Where(option => option is not null && option.IsValid &&
                (PreferencesWindow.CaptureMetrics.Any(metric => metric.Metric == option.Metric) || PreferencesWindow.IsTargetMetric(option.Metric)))
            .DistinctBy(option => (option.Metric, option.Target)).Take(128).ToArray();
        _captureReport = report is null ? new CaptureReportOptions(_captureOptions.Any(option => option.Enabled))
            : report with { Cooldown = Math.Clamp(report.Cooldown, 1, 3600) };
        _armedCaptures = _captureOptions.Where(option => option.Enabled && _captureReport.Enabled)
            .Select(option => _armedCaptures.FirstOrDefault(armed => armed.Option == option && armed.Cooldown == _captureReport.Cooldown)
                ?? new ArmedCapture(option, _captureReport.Cooldown)).ToArray();
        var status = _armedCaptures.Length switch
        {
            0 => "Automatic captures are off.",
            1 => "Watching one rule.",
            _ => $"Watching {_armedCaptures.Length} rules."
        };
        SetCaptureStatus(_latestCaptureAt is { } time ? $"{status} Latest capture at {time:t}." : status);
    }

    private static CaptureRules NewCaptureRules(AutomaticCaptureOption option, int cooldown) =>
        new([option.Setting], TimeSpan.FromSeconds(cooldown), Environment.ProcessorCount, ProcessIdentityPolicy.ExactPaths);

    private void ObserveAutomaticCapture(MonitorSample sample)
    {
        if (_session is not { } session || _armedCaptures.Length == 0) return;
        if (_armedCaptures.Any(armed => armed.Option.Setting.IsService) &&
            Environment.TickCount64 >= _nextCaptureJobRefresh && _captureJobRefresh.IsCompleted)
        {
            _nextCaptureJobRefresh = Environment.TickCount64 + 15_000;
            _captureJobRefresh = RefreshCaptureJobsAsync();
        }

        foreach (var armed in _armedCaptures)
        {
            var option = armed.Option;
            var device = option.Metric switch
            {
                CaptureMetric.PrimaryDisk or CaptureMetric.PrimaryDiskLatency or CaptureMetric.PrimaryDiskTemperature => sample.Resources.DiskName,
                CaptureMetric.SecondaryDisk or CaptureMetric.SecondaryDiskLatency or CaptureMetric.SecondaryDiskTemperature => sample.Resources.SecondaryDiskName,
                CaptureMetric.Network => sample.Resources.NetworkId,
                CaptureMetric.Gpu or CaptureMetric.GpuTemperature => sample.Resources.GpuId,
                _ => null
            };
            if (option.Setting.IsTargeted)
            {
                ProcessLifetimeIdentity? host = option.Setting.IsService && Environment.TickCount64 < _captureJobsValidUntil &&
                    _captureJobHosts.TryGetValue(option.Target, out var identity) ? identity : null;
                var value = TargetValue(option, sample, host);
                if (armed.ObserveTarget(sample, value, host) is { } target)
                    SaveCapture(session, sample, target.Peak, option, target.Value, option.Target, null);
                continue;
            }

            if (device != armed.Device)
            {
                armed.Rules = NewCaptureRules(option, armed.Cooldown);
                armed.Device = device;
            }
            var matches = armed.Rules.Observe(sample);
            if (matches.FirstOrDefault() is { } fired)
                SaveCapture(session, sample, fired.Peak, option, fired.PeakValue, device ?? "", fired.Process);
        }
    }

    private void SaveCapture(MonitorSession session, MonitorSample sample, MonitorSample peak, AutomaticCaptureOption option,
        double value, string target, ProcessUsage? process)
    {
        var retainedPeak = session.History.Samples.Any(item => item.MonotonicTimestamp == peak.MonotonicTimestamp) ? peak : sample;
        var timelineMetric = option.Metric switch
        {
            CaptureMetric.Process or CaptureMetric.ApplicationCpu or CaptureMetric.ServiceCpu => CaptureMetric.Cpu,
            CaptureMetric.ApplicationMemory or CaptureMetric.ServiceMemory => CaptureMetric.Memory,
            CaptureMetric.ApplicationNetwork or CaptureMetric.ServiceNetwork => CaptureMetric.Network,
            _ => option.Metric
        };
        var recording = LinuxIncidentRecording.Capture(session, retainedPeak, timelineMetric) with
        {
            Trigger = new IncidentTrigger(option.Metric, option.Threshold, option.Seconds, value, target, process?.Identity, process?.Name)
        };
        _automaticSave = WriteAutomaticCaptureAsync(_automaticSave, recording, _captureReport);
    }

    private async Task RefreshCaptureJobsAsync()
    {
        try
        {
            var system = LinuxServiceInventory.ReadAsync(false, _stopping.Token);
            var user = LinuxServiceInventory.ReadAsync(true, _stopping.Token);
            var inventories = await Task.WhenAll(system, user);
            var services = inventories.Where(result => result.Available).SelectMany(result => result.Services)
                .Where(service => service.MainProcess is not null).ToArray();
            var unshared = services.GroupBy(service => service.MainProcess!.Value).Where(group => group.Count() == 1)
                .Select(group => group.First()).GroupBy(service => service.Unit, StringComparer.Ordinal)
                .Where(group => group.Count() == 1);
            _captureJobHosts = unshared.ToDictionary(group => group.Key, group => group.First().MainProcess!.Value, StringComparer.Ordinal);
            _captureJobsValidUntil = Environment.TickCount64 + 30_000;
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
    }

    private double? TargetValue(AutomaticCaptureOption option, MonitorSample sample, ProcessLifetimeIdentity? host)
    {
        var setting = option.Setting;
        ProcessUsage[] processes;
        if (setting.IsService)
        {
            if (host is null) return null;
            processes = sample.Processes.Where(process => process.Identity == host).ToArray();
        }
        else processes = sample.Processes.Where(process => process.ImagePath.Equals(option.Target, StringComparison.Ordinal)).ToArray();
        if (processes.Length == 0) return null;
        if (setting.IsMemory) return processes.All(process => process.WorkingSetBytes is not null)
            ? processes.Sum(process => (double)process.WorkingSetBytes.GetValueOrDefault()) / 1_048_576 : null;
        if (!setting.IsNetwork)
            return processes.All(process => process.ObservedCpuPercent is not null)
                ? processes.Sum(process => process.CpuPercent) * (sample.LogicalProcessorPercents?.Count ?? Environment.ProcessorCount)
                : null;

        var capture = _session?.Connections.Latest;
        if (capture?.Sample.MonotonicTimestamp != sample.MonotonicTimestamp ||
            CurrentTraffic(capture.Connections) is not { Available: true } traffic) return null;
        if (!setting.IsService)
            return TrafficMbps(traffic.ByApp.GetValueOrDefault(option.Target));
        return TrafficMbps(traffic.ByProcess.GetValueOrDefault(processes[0].Identity));
    }

    private static double? TrafficMbps(TcpTrafficReading? traffic) =>
        traffic is { SentRate: { } sent, ReceivedRate: { } received } ? Math.Max(sent, received) * 8 / 1_000_000 : null;

    private void SetCaptureStatus(string status)
    {
        _captureStatus = status;
        _preferencesWindow?.SetCaptureStatus(status);
    }

    private async Task WriteAutomaticCaptureAsync(Task previous, IncidentRecording recording, CaptureReportOptions report)
    {
        await previous;
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            var file = await Task.Run(() =>
            {
                if (!OperatingSystem.IsLinux()) throw new InvalidDataException("Automatic capture requires Linux.");
                var folder = report.SaveFolder;
                Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                if (Directory.EnumerateFiles(folder, "Auto-*.lnxincident").Take(20).Count() >= 20)
                    throw new InvalidDataException("The automatic capture folder already contains 20 files.");
                var filename = $"Auto-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.lnxincident";
                var path = Path.Combine(folder, filename);
                recording.Save(path, overwrite: false);
                return path;
            });
            var savedAt = DateTimeOffset.Now;
            _latestCaptureAt = savedAt;
            SetCaptureStatus($"Capture saved at {savedAt:t}.");
            await RememberIncidentAsync(file);
            if (report.Notify && File.Exists("/usr/bin/notify-send"))
            {
                try
                {
                    using var notification = Process.Start(new ProcessStartInfo("/usr/bin/notify-send")
                    { UseShellExecute = false, ArgumentList = { "LnxMon", "Automatic capture saved" } });
                }
                catch (System.ComponentModel.Win32Exception) { }
            }
            await RefreshSavedIncidentsAsync();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            SetCaptureStatus($"Automatic capture failed: {ex.Message}");
        }
    }

    private async Task OpenLatestCaptureAsync()
    {
        try
        {
            var result = await Task.Run(ReadSavedIncidents);
            var path = result.Rows.FirstOrDefault(row => row.Automatic)?.Path;
            if (path is null) ShowHistoryNotice("No automatic captures saved.");
            else await OpenIncidentFileAsync(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowHistoryNotice($"Automatic captures unavailable: {ex.Message}");
        }
    }
}
