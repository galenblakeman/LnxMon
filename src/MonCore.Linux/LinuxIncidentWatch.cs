using System.Diagnostics;
using MonCore.Monitoring;

namespace MonCore.Linux;

public sealed record LinuxWatchOptions(string Folder, CaptureMetric Metric, double Threshold, int HoldSeconds,
    int MaximumSeconds, int MaxCaptures)
{
    public string? Target { get; init; }
    public bool User { get; init; }

    public static LinuxWatchOptions Create(string folder, string metric, double threshold, int hold, int seconds, int count,
        string? target = null, bool user = false)
    {
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
            throw new ArgumentException("Provide an existing absolute output directory.");
        var captureMetric = metric.ToLowerInvariant() switch
        {
            "process" => CaptureMetric.Process,
            "applicationcpu" => CaptureMetric.ApplicationCpu,
            "applicationmemory" => CaptureMetric.ApplicationMemory,
            "applicationnetwork" => CaptureMetric.ApplicationNetwork,
            "servicecpu" => CaptureMetric.ServiceCpu,
            "servicememory" => CaptureMetric.ServiceMemory,
            "servicenetwork" => CaptureMetric.ServiceNetwork,
            _ => ParseMetric(metric)
        };
        var rule = new CaptureRuleSetting(captureMetric, true, threshold, hold);
        if (rule.IsTargeted != !string.IsNullOrWhiteSpace(target) || target?.Length > 512 ||
            (!rule.IsTargeted && target is not null) || (user && !rule.IsService))
            throw new ArgumentException("Targeted rules need an exact target. User scope applies only to service rules.");
        if (rule.IsService && !LinuxServiceInventory.IsControllableUnit(target!.Trim()))
            throw new ArgumentException("Provide an exact instantiated systemd service unit.");
        if (!double.IsFinite(threshold) || threshold <= 0 || threshold > CaptureRuleSetting.MaximumThreshold(captureMetric))
            throw new ArgumentException("Threshold must be positive and within the selected metric's range.");
        if (seconds is < 1 or > 3600 || hold is < 1 or > 300 || hold > seconds || count is < 1 or > 20)
            throw new ArgumentException("Watch requires 1–3600 seconds, 1–20 captures, and a hold of 1–300 seconds within the deadline.");
        return new(Path.GetFullPath(folder), captureMetric, threshold, hold, seconds, count) { Target = target?.Trim(), User = user };
    }

    public static CaptureMetric ParseMetric(string metric) => metric.ToLowerInvariant() switch
        {
            "cpu" => CaptureMetric.Cpu,
            "memory" => CaptureMetric.Memory,
            "primary-disk" or "primarydisk" => CaptureMetric.PrimaryDisk,
            "secondary-disk" or "secondarydisk" => CaptureMetric.SecondaryDisk,
            "network" => CaptureMetric.Network,
            "gpu" => CaptureMetric.Gpu,
            "cputemperature" => CaptureMetric.CpuTemperature,
            "gputemperature" => CaptureMetric.GpuTemperature,
            "primarydisktemperature" => CaptureMetric.PrimaryDiskTemperature,
            "secondarydisktemperature" => CaptureMetric.SecondaryDiskTemperature,
            "primarydisklatency" => CaptureMetric.PrimaryDiskLatency,
            "secondarydisklatency" => CaptureMetric.SecondaryDiskLatency,
            _ => throw new ArgumentException("Unknown watch metric.")
        };
}

public sealed record LinuxWatchResult(int SavedCount, string? LastFileName, string Reason);

public static class LinuxIncidentWatch
{
    public static async Task<LinuxWatchResult> RunAsync(LinuxWatchOptions options,
        Action<LinuxWatchResult> progress, CancellationToken cancellationToken, string? destination = null)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(options.MaximumSeconds));
        const int followUp = 15;
        var before = new Queue<IncidentObservation>();
        var setting = new CaptureRuleSetting(options.Metric, true, options.Threshold, options.HoldSeconds)
            { Target = options.Target ?? "" };
        ProcessLifetimeIdentity? host = null;
        Task<ProcessLifetimeIdentity?>? lookup = setting.IsService
            ? LinuxServiceInventory.ReadMainProcessAsync(setting.Target, options.User, stop.Token) : null;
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
            await LinuxLiveReports.ObserveAsync(Observe, stop.Token,
                monitoring: () => new LinuxMonitoringOptions(ProcessTraffic: setting.IsTargeted && setting.IsNetwork)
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
            if (lookup is { IsCompletedSuccessfully: true })
            {
                var currentHost = lookup.Result;
                lookup = null;
                if (host != currentHost)
                {
                    host = currentHost;
                    if (trigger is null) rules = NewRules();
                }
            }
            if (setting.IsService && lookup is null && Environment.TickCount64 - lastLookup >= 5000)
            {
                lastLookup = Environment.TickCount64;
                lookup = LinuxServiceInventory.ReadMainProcessAsync(setting.Target, options.User, stop.Token);
            }
            traffic = sample.IsGap || ReferenceEquals(connections, previousConnections)
                ? null : TcpTrafficSnapshot.For(connections);
            previousConnections = connections;
            var sampleDevice = options.Metric switch
            {
                CaptureMetric.PrimaryDisk or CaptureMetric.PrimaryDiskTemperature or CaptureMetric.PrimaryDiskLatency => sample.Resources.DiskName,
                CaptureMetric.SecondaryDisk or CaptureMetric.SecondaryDiskTemperature or CaptureMetric.SecondaryDiskLatency => sample.Resources.SecondaryDiskName,
                CaptureMetric.Network => sample.Resources.NetworkId,
                CaptureMetric.Gpu or CaptureMetric.GpuTemperature => sample.Resources.GpuId,
                _ => null
            };
            if (sampleDevice != device)
            {
                device = sampleDevice;
                trigger = null;
                rules = NewRules();
                before.Clear();
            }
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

            var observations = before.ToArray();
            var selected = Array.FindIndex(observations, row => SampleKey.Of(row.Sample) == SampleKey.Of(trigger.Peak));
            if (selected < 0) selected = observations.Length - 1;
            var recording = new IncidentRecording(IncidentRecording.CurrentVersion, Stopwatch.Frequency, observations,
                TimelineMetric(options.Metric), selected)
            {
                Trigger = new(options.Metric, options.Threshold, options.HoldSeconds, trigger.PeakValue,
                    options.Target ?? device ?? "", trigger.Process?.Identity, trigger.Process?.Name ?? "")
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

    private static CaptureMetric TimelineMetric(CaptureMetric metric) => metric switch
    {
        CaptureMetric.Process or CaptureMetric.ApplicationCpu or CaptureMetric.ServiceCpu => CaptureMetric.Cpu,
        CaptureMetric.ApplicationMemory or CaptureMetric.ServiceMemory => CaptureMetric.Memory,
        CaptureMetric.ApplicationNetwork or CaptureMetric.ServiceNetwork => CaptureMetric.Network,
        _ => metric
    };

    private static ProcessNetworkFrame? CaptureTraffic(MonitorSample sample, TcpTrafficSnapshot? traffic, Guid session)
    {
        if (traffic is null) return null;
        var quality = traffic.Available ? ProcessNetworkQuality.None : ProcessNetworkQuality.Unavailable;
        if (traffic.ScanIncomplete || traffic.UnattributedSockets > 0) quality |= ProcessNetworkQuality.Incomplete;
        var processes = traffic.ByProcess.OrderByDescending(pair => (pair.Value.ReceivedRate ?? 0) + (pair.Value.SentRate ?? 0))
            .Take(100).Select(pair => new ProcessNetworkReading(pair.Key.ProcessId, pair.Key.StartToken,
                (long)Math.Min(pair.Value.ReceivedBytes, (ulong)long.MaxValue),
                (long)Math.Min(pair.Value.SentBytes, (ulong)long.MaxValue),
                pair.Value.ReceivedRate, pair.Value.SentRate) { LifetimeDomain = pair.Key.Domain }).ToArray();
        if (processes.Length < traffic.ByProcess.Count) quality |= ProcessNetworkQuality.Incomplete;
        return new(sample.MonotonicTimestamp, Stopwatch.Frequency, quality, processes) { CounterSessionId = session };
    }

    private static double? TargetValue(CaptureRuleSetting rule, MonitorSample sample, ProcessLifetimeIdentity? host,
        TcpTrafficSnapshot? traffic)
    {
        var processes = sample.Processes.Where(process => rule.IsService
            ? process.Identity == host
            : Path.IsPathFullyQualified(rule.Target)
                ? process.ImagePath == rule.Target
                : process.Name == rule.Target || Path.GetFileName(process.ImagePath) == rule.Target).ToArray();
        if (processes.Length == 0) return null;
        if (rule.IsMemory)
            return processes.All(process => process.WorkingSetBytes is not null)
                ? processes.Sum(process => (double)process.WorkingSetBytes.GetValueOrDefault()) / 1_048_576 : null;
        if (!rule.IsNetwork)
            return processes.All(process => process.ObservedCpuPercent is not null)
                ? processes.Sum(process => process.CpuPercent) *
                    (sample.LogicalProcessorPercents?.Count ?? Environment.ProcessorCount) : null;
        if (traffic is not { Available: true }) return null;
        var readings = processes.Select(process => traffic.ByProcess.GetValueOrDefault(process.Identity)).ToArray();
        return readings.All(reading => reading is { SentRate: not null, ReceivedRate: not null })
            ? Math.Max(readings.Sum(reading => reading!.SentRate!.Value),
                readings.Sum(reading => reading!.ReceivedRate!.Value)) * 8 / 1_000_000 : null;
    }
}
