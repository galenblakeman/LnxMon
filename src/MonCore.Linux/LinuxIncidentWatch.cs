using System.Diagnostics;
using MonCore.Monitoring;

namespace MonCore.Linux;

public sealed record LinuxWatchOptions(string Folder, CaptureMetric Metric, double Threshold, int HoldSeconds,
    int MaximumSeconds, int MaxCaptures)
{
    private static readonly Dictionary<string, CaptureMetric> TargetedMetrics = new(StringComparer.Ordinal)
    {
        ["process"] = CaptureMetric.Process,
        ["applicationcpu"] = CaptureMetric.ApplicationCpu,
        ["applicationmemory"] = CaptureMetric.ApplicationMemory,
        ["applicationnetwork"] = CaptureMetric.ApplicationNetwork,
        ["servicecpu"] = CaptureMetric.ServiceCpu,
        ["servicememory"] = CaptureMetric.ServiceMemory,
        ["servicenetwork"] = CaptureMetric.ServiceNetwork,
    };

    private static readonly Dictionary<string, CaptureMetric> UntargetedMetrics = new(StringComparer.Ordinal)
    {
        ["cpu"] = CaptureMetric.Cpu,
        ["memory"] = CaptureMetric.Memory,
        ["primary-disk"] = CaptureMetric.PrimaryDisk,
        ["primarydisk"] = CaptureMetric.PrimaryDisk,
        ["secondary-disk"] = CaptureMetric.SecondaryDisk,
        ["secondarydisk"] = CaptureMetric.SecondaryDisk,
        ["network"] = CaptureMetric.Network,
        ["gpu"] = CaptureMetric.Gpu,
        ["cputemperature"] = CaptureMetric.CpuTemperature,
        ["gputemperature"] = CaptureMetric.GpuTemperature,
        ["primarydisktemperature"] = CaptureMetric.PrimaryDiskTemperature,
        ["secondarydisktemperature"] = CaptureMetric.SecondaryDiskTemperature,
        ["primarydisklatency"] = CaptureMetric.PrimaryDiskLatency,
        ["secondarydisklatency"] = CaptureMetric.SecondaryDiskLatency,
    };

    public string? Target { get; init; }
    public bool User { get; init; }

    public static LinuxWatchOptions Create(string folder, string metric, double threshold, int hold, int seconds, int count,
        string? target = null, bool user = false)
    {
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
            throw new ArgumentException("Provide an existing absolute output directory.");
        var captureMetric = TargetedMetrics.TryGetValue(metric.ToLowerInvariant(), out var targetedMetric)
            ? targetedMetric : ParseMetric(metric);
        ValidateTarget(captureMetric, threshold, hold, target, user);
        ValidateLimits(captureMetric, threshold, hold, seconds, count);
        return new(Path.GetFullPath(folder), captureMetric, threshold, hold, seconds, count) { Target = target?.Trim(), User = user };
    }

    private static void ValidateTarget(CaptureMetric captureMetric, double threshold, int hold, string? target, bool user)
    {
        var rule = new CaptureRuleSetting(captureMetric, true, threshold, hold);
        if (rule.IsTargeted != !string.IsNullOrWhiteSpace(target) || target?.Length > 512 ||
            (!rule.IsTargeted && target is not null) || (user && !rule.IsService))
            throw new ArgumentException("Targeted rules need an exact target. User scope applies only to service rules.");
        if (rule.IsService && !LinuxServiceInventory.IsControllableUnit(target!.Trim()))
            throw new ArgumentException("Provide an exact instantiated systemd service unit.");
    }

    private static void ValidateLimits(CaptureMetric captureMetric, double threshold, int hold, int seconds, int count)
    {
        if (!double.IsFinite(threshold) || threshold <= 0 || threshold > CaptureRuleSetting.MaximumThreshold(captureMetric))
            throw new ArgumentException("Threshold must be positive and within the selected metric's range.");
        if (seconds is < 1 or > 3600 || hold is < 1 or > 300 || hold > seconds || count is < 1 or > 20)
            throw new ArgumentException("Watch requires 1–3600 seconds, 1–20 captures, and a hold of 1–300 seconds within the deadline.");
    }

    public static CaptureMetric ParseMetric(string metric) =>
        UntargetedMetrics.TryGetValue(metric.ToLowerInvariant(), out var value)
            ? value : throw new ArgumentException("Unknown watch metric.");
}

public sealed record LinuxWatchResult(int SavedCount, string? LastFileName, string Reason);

public static class LinuxIncidentWatch
{
    public static Task<LinuxWatchResult> RunAsync(LinuxWatchOptions options,
        Action<LinuxWatchResult> progress, CancellationToken cancellationToken, string? destination = null) =>
        RunWithSamplerAsync(options, progress, cancellationToken, destination,
            (observe, token, monitoring) => LinuxLiveReports.ObserveAsync(observe, token, monitoring: monitoring));

    internal static async Task<LinuxWatchResult> RunWithSamplerAsync(LinuxWatchOptions options,
        Action<LinuxWatchResult> progress, CancellationToken cancellationToken, string? destination,
        Func<Action<MonitorSample, NetworkConnectionsFrame?>, CancellationToken, Func<LinuxMonitoringOptions>, Task> sampleAsync,
        Func<string, bool, CancellationToken, Task<ProcessLifetimeIdentity?>>? readServiceHost = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(options.MaximumSeconds));
        const int followUp = 15;
        var before = new Queue<IncidentObservation>();
        var setting = new CaptureRuleSetting(options.Metric, true, options.Threshold, options.HoldSeconds)
            { Target = options.Target ?? "" };
        var selectDevice = LinuxIncidentRecording.CaptureDeviceSelector(options.Metric);
        readServiceHost ??= LinuxServiceInventory.ReadMainProcessAsync;
        ProcessLifetimeIdentity? host = null;
        Task<ProcessLifetimeIdentity?>? lookup = setting.IsService
            ? readServiceHost(setting.Target, options.User, stop.Token) : null;
        long lastLookup = Environment.TickCount64;
        TcpTrafficSnapshot? traffic = null;
        NetworkConnectionsFrame? previousConnections = null;
        var trafficSession = Guid.NewGuid();
        CaptureRules NewRules() => new([setting], TimeSpan.FromSeconds(followUp), Environment.ProcessorCount,
            ProcessIdentityPolicy.ExactPaths, (rule, sample, _) => TargetValue(rule, sample, host, traffic));
        var rules = NewRules();
        var result = new LinuxWatchResult(0, null, "watching");
        CaptureFired? trigger = null;
        string? device = null;
        var remaining = 0;
        Exception? failure = null;
        try
        {
            await sampleAsync(Observe, stop.Token,
                () => new LinuxMonitoringOptions(ProcessTraffic: setting.IsTargeted && setting.IsNetwork)
                    { CollectConnections = setting.IsTargeted && setting.IsNetwork });
        }
        finally
        {
            stop.Cancel();
            if (lookup is not null)
            {
                try { await lookup; }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            }
        }

        if (failure is not null) throw failure;
        return result with
        {
            Reason = result.SavedCount >= options.MaxCaptures ? "captureLimit" :
                cancellationToken.IsCancellationRequested ? "stopped" : "deadline"
        };

        void Observe(MonitorSample sample, NetworkConnectionsFrame? connections)
        {
            if (stop.IsCancellationRequested) return;
            if (setting.IsService) RefreshServiceHost();
            traffic = sample.IsGap || ReferenceEquals(connections, previousConnections)
                ? null : TcpTrafficSnapshot.For(connections);
            previousConnections = connections;
            UpdateDevice(selectDevice?.Invoke(sample));
            before.Enqueue(new(sample, CaptureTraffic(sample, traffic, trafficSession), [], [], []));
            while (before.Count > options.HoldSeconds + followUp + 15) before.Dequeue();
            var raised = rules.Observe(sample).FirstOrDefault();
            if (trigger is null)
            {
                if (raised is null) return;
                trigger = raised;
                remaining = followUp;
                return;
            }
            if (--remaining > 0) return;

            SaveCapture(trigger);
        }

        void RefreshServiceHost()
        {
            AcceptCompletedLookup();
            var now = Environment.TickCount64;
            if (lookup is null && now - lastLookup >= 5000)
            {
                lastLookup = now;
                lookup = readServiceHost(setting.Target, options.User, stop.Token);
            }
        }

        void AcceptCompletedLookup()
        {
            if (lookup is not { IsCompletedSuccessfully: true }) return;
            var currentHost = lookup.Result;
            lookup = null;
            if (Nullable.Equals(host, currentHost)) return;
            host = currentHost;
            if (trigger is null) rules = NewRules();
        }

        void UpdateDevice(string? sampleDevice)
        {
            if (sampleDevice != device)
            {
                device = sampleDevice;
                trigger = null;
                rules = NewRules();
                before.Clear();
            }
        }

        void SaveCapture(CaptureFired capture)
        {
            var observations = before.ToArray();
            var selected = Array.FindIndex(observations, row => SampleKey.Of(row.Sample) == SampleKey.Of(capture.Peak));
            if (selected < 0) selected = observations.Length - 1;
            var recording = new IncidentRecording(IncidentRecording.CurrentVersion, Stopwatch.Frequency, observations,
                LinuxIncidentRecording.TimelineMetric(options.Metric), selected)
            {
                Trigger = new(options.Metric, options.Threshold, options.HoldSeconds, capture.PeakValue,
                    options.Target ?? device ?? "", capture.Process?.Identity, capture.Process?.Name ?? "")
            };
            var name = destination is not null ? Path.GetFileName(destination) : $"lnxmon-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.lnxincident";
            try { recording.Save(Path.Combine(options.Folder, name), false); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failure = ex;
                stop.Cancel();
                return;
            }
            trigger = null;
            result = new(result.SavedCount + 1, name, "watching");
            progress(result);
            if (result.SavedCount >= options.MaxCaptures) stop.Cancel();
        }
    }

    internal static ProcessNetworkFrame? CaptureTraffic(MonitorSample sample, TcpTrafficSnapshot? traffic, Guid session)
    {
        if (traffic is null) return null;
        var processes = traffic.ByProcess.OrderByDescending(pair => (pair.Value.ReceivedRate ?? 0) + (pair.Value.SentRate ?? 0))
            .Take(100).Select(ProjectProcessNetworkReading).ToArray();
        var quality = CapturedTrafficQuality(traffic, processes.Length);
        return new(sample.MonotonicTimestamp, Stopwatch.Frequency, quality, processes) { CounterSessionId = session };
    }

    private static ProcessNetworkReading ProjectProcessNetworkReading(KeyValuePair<ProcessLifetimeIdentity, TcpTrafficReading> pair) =>
        new(pair.Key.ProcessId, pair.Key.StartToken,
            (long)Math.Min(pair.Value.ReceivedBytes, (ulong)long.MaxValue),
            (long)Math.Min(pair.Value.SentBytes, (ulong)long.MaxValue),
            pair.Value.ReceivedRate, pair.Value.SentRate) { LifetimeDomain = pair.Key.Domain };

    private static ProcessNetworkQuality CapturedTrafficQuality(TcpTrafficSnapshot traffic, int retained)
    {
        var quality = traffic.Available ? ProcessNetworkQuality.None : ProcessNetworkQuality.Unavailable;
        if (traffic.ScanIncomplete || traffic.UnattributedSockets > 0 || retained < traffic.ByProcess.Count)
            quality |= ProcessNetworkQuality.Incomplete;
        return quality;
    }

    internal static double? TargetValue(CaptureRuleSetting rule, MonitorSample sample, ProcessLifetimeIdentity? host,
        TcpTrafficSnapshot? traffic)
    {
        var processes = sample.Processes.Where(process => MatchesTarget(rule, process, host)).ToArray();
        if (processes.Length == 0) return null;
        if (rule.IsMemory)
            return processes.All(process => process.WorkingSetBytes is not null)
                ? processes.Sum(process => (double)process.WorkingSetBytes.GetValueOrDefault()) / 1_048_576 : null;
        return rule.IsNetwork ? TargetNetworkValue(processes, traffic) : TargetCpuValue(processes, sample);
    }

    private static bool MatchesTarget(CaptureRuleSetting rule, ProcessUsage process, ProcessLifetimeIdentity? host)
    {
        if (rule.IsService) return process.Identity == host;
        if (Path.IsPathFullyQualified(rule.Target)) return process.ImagePath == rule.Target;
        return process.Name == rule.Target || Path.GetFileName(process.ImagePath) == rule.Target;
    }

    private static double? TargetCpuValue(ProcessUsage[] processes, MonitorSample sample) =>
        processes.All(process => process.ObservedCpuPercent is not null)
            ? processes.Sum(process => process.CpuPercent) *
                (sample.LogicalProcessorPercents?.Count ?? Environment.ProcessorCount)
            : null;

    private static double? TargetNetworkValue(ProcessUsage[] processes, TcpTrafficSnapshot? traffic)
    {
        if (traffic is not { Available: true }) return null;
        var readings = processes.Select(process => traffic.ByProcess.GetValueOrDefault(process.Identity)).ToArray();
        return readings.All(reading => reading is { SentRate: not null, ReceivedRate: not null })
            ? Math.Max(readings.Sum(reading => reading!.SentRate!.Value),
                readings.Sum(reading => reading!.ReceivedRate!.Value)) * 8 / 1_000_000 : null;
    }
}
