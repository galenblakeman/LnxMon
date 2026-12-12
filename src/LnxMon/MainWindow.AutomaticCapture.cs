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
    private long _captureJobsValidUntil;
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
        internal Func<MonitorSample, string?>? SelectDevice { get; } = LinuxIncidentRecording.CaptureDeviceSelector(option.Metric);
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
            ObserveTargetContinuity(sample.Timestamp, host);
            if (BreaksTargetStreak(sample, value))
            {
                ObserveBelowThreshold(sample, value);
                return null;
            }

            _below = 0;
            if (!_ready) return null;
            return ObserveAboveThreshold(sample, value!.Value);
        }

        private void ObserveTargetContinuity(DateTimeOffset timestamp, ProcessLifetimeIdentity? host)
        {
            if (_targetHost != host || HasObservationDiscontinuity(timestamp))
            {
                ResetTargetPeak();
                _below = 0;
            }
            _targetHost = host;
            _lastObservation = timestamp;
        }

        private bool HasObservationDiscontinuity(DateTimeOffset timestamp) =>
            _lastObservation is { } last && (timestamp <= last || timestamp - last > TimeSpan.FromSeconds(2.5));

        private bool BreaksTargetStreak(MonitorSample sample, double? value) =>
            sample.IsGap || value is null || value <= Option.Threshold;

        private void ObserveBelowThreshold(MonitorSample sample, double? value)
        {
            ResetTargetPeak();
            var margin = Math.Min(5, Option.Threshold / 2);
            _below = !sample.IsGap && value < Option.Threshold - margin ? _below + 1 : 0;
            if (_below >= Option.Seconds) _ready = true;
        }

        private (MonitorSample Peak, double Value)? ObserveAboveThreshold(MonitorSample sample, double value)
        {
            if (_peak is null || value > _peakValue)
            {
                _peak = sample;
                _peakValue = value;
            }
            if (++_consecutive < Option.Seconds || sample.Timestamp - _lastCapture < TimeSpan.FromSeconds(Cooldown))
                return null;

            var result = (_peak, _peakValue);
            _lastCapture = sample.Timestamp;
            _ready = false;
            ResetTargetPeak();
            return result;
        }

        private void ResetTargetPeak()
        {
            _consecutive = 0;
            _peak = null;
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
        SetCaptureStatus(CaptureWatchStatus());
    }

    private string CaptureWatchStatus()
    {
        var status = _armedCaptures.Length switch
        {
            0 => "Automatic captures are off.",
            1 => "Watching one rule.",
            _ => $"Watching {_armedCaptures.Length} rules."
        };
        return _latestCaptureAt is { } time ? $"{status} Latest capture at {time:t}." : status;
    }

    private static CaptureRules NewCaptureRules(AutomaticCaptureOption option, int cooldown) =>
        new([option.Setting], TimeSpan.FromSeconds(cooldown), Environment.ProcessorCount, ProcessIdentityPolicy.ExactPaths);

    private void ObserveAutomaticCapture(MonitorSample sample)
    {
        if (_session is not { } session || _armedCaptures.Length == 0) return;
        foreach (var armed in _armedCaptures)
        {
            if (armed.Option.Setting.IsTargeted)
                ObserveTargetCapture(session, sample, armed);
            else
                ObserveResourceCapture(session, sample, armed);
        }
    }

    private void ObserveTargetCapture(MonitorSession session, MonitorSample sample, ArmedCapture armed)
    {
        var option = armed.Option;
        var host = CaptureTargetHost(option);
        var value = TargetValue(option, sample, host);
        if (armed.ObserveTarget(sample, value, host) is { } target)
            SaveCapture(session, sample, target.Peak, option, target.Value, option.Target, null);
    }

    private ProcessLifetimeIdentity? CaptureTargetHost(AutomaticCaptureOption option) =>
        option.Setting.IsService && Environment.TickCount64 < _captureJobsValidUntil &&
        _captureJobHosts.TryGetValue(option.Target, out var identity) ? identity : null;

    private void ObserveResourceCapture(MonitorSession session, MonitorSample sample, ArmedCapture armed)
    {
        var option = armed.Option;
        var device = armed.SelectDevice?.Invoke(sample);
        if (device != armed.Device)
        {
            armed.Rules = NewCaptureRules(option, armed.Cooldown);
            armed.Device = device;
        }
        if (armed.Rules.Observe(sample).FirstOrDefault() is { } fired)
            SaveCapture(session, sample, fired.Peak, option, fired.PeakValue, device ?? "", fired.Process);
    }

    private void SaveCapture(MonitorSession session, MonitorSample sample, MonitorSample peak, AutomaticCaptureOption option,
        double value, string target, ProcessUsage? process)
    {
        RecordCaptureMarker(sample);
        var retainedPeak = session.History.Samples.Any(item => item.MonotonicTimestamp == peak.MonotonicTimestamp) ? peak : sample;
        var timelineMetric = LinuxIncidentRecording.TimelineMetric(option.Metric);
        var recording = LinuxIncidentRecording.Capture(session, retainedPeak, timelineMetric) with
        {
            Trigger = new IncidentTrigger(option.Metric, option.Threshold, option.Seconds, value, target, process?.Identity, process?.Name)
        };
        _automaticSave = WriteAutomaticCaptureAsync(_automaticSave, recording, CaptureActivity(session, recording), _captureReport);
    }

    private void UpdateCaptureJobHosts()
    {
        var services = _latestServiceSnapshots.Select(snapshot => snapshot?.Inventory)
            .Where(inventory => inventory?.Available == true)
            .SelectMany(inventory => inventory!.Services)
            .Where(service => service.MainProcess is not null);
        var unshared = services.GroupBy(service => service.MainProcess!.Value).Where(group => group.Count() == 1)
            .Select(group => group.First()).GroupBy(service => service.Unit, StringComparer.Ordinal)
            .Where(group => group.Count() == 1);
        _captureJobHosts = unshared.ToDictionary(group => group.Key, group => group.First().MainProcess!.Value, StringComparer.Ordinal);
        _captureJobsValidUntil = Environment.TickCount64 + 30_000;
    }

    private double? TargetValue(AutomaticCaptureOption option, MonitorSample sample, ProcessLifetimeIdentity? host)
    {
        var setting = option.Setting;
        var processes = TargetProcesses(setting, option.Target, sample, host);
        if (processes.Length == 0) return null;
        if (setting.IsMemory) return TargetMemory(processes);
        if (setting.IsNetwork) return TargetNetwork(option, sample, processes[0].Identity);
        return TargetCpu(sample, processes);
    }

    private static ProcessUsage[] TargetProcesses(CaptureRuleSetting setting, string target, MonitorSample sample,
        ProcessLifetimeIdentity? host)
    {
        if (!setting.IsService)
            return sample.Processes.Where(process => process.ImagePath.Equals(target, StringComparison.Ordinal)).ToArray();
        return host is null ? [] : sample.Processes.Where(process => process.Identity == host).ToArray();
    }

    private static double? TargetMemory(ProcessUsage[] processes) =>
        processes.All(process => process.WorkingSetBytes is not null)
            ? processes.Sum(process => (double)process.WorkingSetBytes.GetValueOrDefault()) / 1_048_576 : null;

    private static double? TargetCpu(MonitorSample sample, ProcessUsage[] processes) =>
        processes.All(process => process.ObservedCpuPercent is not null)
            ? processes.Sum(process => process.CpuPercent) * (sample.LogicalProcessorPercents?.Count ?? Environment.ProcessorCount)
            : null;

    private double? TargetNetwork(AutomaticCaptureOption option, MonitorSample sample, ProcessLifetimeIdentity identity)
    {
        if (TrafficForCaptureSample(sample) is not { Available: true } traffic) return null;
        return option.Setting.IsService
            ? TrafficMbps(traffic.ByProcess.GetValueOrDefault(identity))
            : TrafficMbps(traffic.ByApp.GetValueOrDefault(option.Target));
    }

    private TcpTrafficSnapshot? TrafficForCaptureSample(MonitorSample sample)
    {
        var capture = _session?.Connections.Latest;
        return capture?.Sample.MonotonicTimestamp == sample.MonotonicTimestamp ? CurrentTraffic(capture.Connections) : null;
    }

    private static double? TrafficMbps(TcpTrafficReading? traffic) =>
        traffic is { SentRate: { } sent, ReceivedRate: { } received } ? Math.Max(sent, received) * 8 / 1_000_000 : null;

    private void SetCaptureStatus(string status)
    {
        _captureStatus = status;
        _preferencesWindow?.SetCaptureStatus(status);
    }

    private async Task WriteAutomaticCaptureAsync(Task previous, IncidentRecording recording, IncidentActivity activity, CaptureReportOptions report)
    {
        await previous;
        if (!OperatingSystem.IsLinux()) return;
        try
        {
            var file = await Task.Run(() => SaveAutomaticCapture(recording, activity, report.SaveFolder));
            var savedAt = DateTimeOffset.Now;
            _latestCaptureAt = savedAt;
            SetCaptureStatus($"Capture saved at {savedAt:t}.");
            await RememberIncidentAsync(file);
            if (report.Notify) NotifyAutomaticCaptureSaved();
            await RefreshSavedIncidentsAsync();
        }
        catch (Exception ex) when (IsArchiveFileError(ex))
        {
            SetCaptureStatus($"Automatic capture failed: {ex.Message}");
        }
    }

    private static string SaveAutomaticCapture(IncidentRecording recording, IncidentActivity activity, string folder)
    {
        if (!OperatingSystem.IsLinux()) throw new InvalidDataException("Automatic capture requires Linux.");
        Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (Directory.EnumerateFiles(folder, "Auto-*.lnxincident").Take(20).Count() >= 20)
            throw new InvalidDataException("The automatic capture folder already contains 20 files.");
        var filename = $"Auto-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.lnxincident";
        var path = Path.Combine(folder, filename);
        DesktopIncidentFile.Save(path, recording, activity, overwrite: false);
        return path;
    }

    private static void NotifyAutomaticCaptureSaved()
    {
        if (!File.Exists("/usr/bin/notify-send")) return;
        try
        {
            using var notification = Process.Start(new ProcessStartInfo("/usr/bin/notify-send")
            { UseShellExecute = false, ArgumentList = { "LnxMon", "Automatic capture saved" } });
        }
        catch (System.ComponentModel.Win32Exception) { }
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
        catch (Exception ex) when (IsIncidentIndexIoError(ex))
        {
            ShowHistoryNotice($"Automatic captures unavailable: {ex.Message}");
        }
    }
}
