using System.Diagnostics;
using MonCore.Monitoring;

namespace MonCore.Linux;

public sealed record LinuxWatchOptions(string Folder, CaptureMetric Metric, double Threshold, int HoldSeconds,
    int MaximumSeconds, int MaxCaptures)
{
    public static LinuxWatchOptions Create(string folder, string metric, double threshold, int hold, int seconds, int count)
    {
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
            throw new ArgumentException("Provide an existing absolute output directory.");
        var captureMetric = ParseMetric(metric);
        if (!double.IsFinite(threshold) || threshold <= 0 || threshold > CaptureRuleSetting.MaximumThreshold(captureMetric))
            throw new ArgumentException("Threshold must be positive and within the selected metric's range.");
        if (seconds is < 1 or > 3600 || hold is < 1 or > 300 || hold > seconds || count is < 1 or > 20)
            throw new ArgumentException("Watch requires 1–3600 seconds, 1–20 captures, and a hold of 1–300 seconds within the deadline.");
        return new(Path.GetFullPath(folder), captureMetric, threshold, hold, seconds, count);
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
        var setting = new CaptureRuleSetting(options.Metric, true, options.Threshold, options.HoldSeconds);
        CaptureRules NewRules() => new([setting], TimeSpan.FromSeconds(followUp), Environment.ProcessorCount,
            ProcessIdentityPolicy.ExactPaths);
        var rules = NewRules();
        var result = new LinuxWatchResult(0, null, "watching");
        CaptureFired? trigger = null;
        string? device = null;
        var remaining = 0;
        Exception? failure = null;
        await LinuxLiveReports.ObserveAsync((sample, _) =>
        {
            if (stop.IsCancellationRequested) return;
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
            before.Enqueue(new(sample, null, [], [], []));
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
                options.Metric, selected)
            {
                Trigger = new(options.Metric, options.Threshold, options.HoldSeconds, trigger.PeakValue, device ?? "", null, "")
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
        }, stop.Token);

        if (failure is not null) throw failure;
        return result with
        {
            Reason = result.SavedCount >= options.MaxCaptures ? "captureLimit" :
                cancellationToken.IsCancellationRequested ? "stopped" : "deadline"
        };
    }
}
