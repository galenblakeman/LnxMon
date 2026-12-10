using MonCore.Linux;
using MonCore.Monitoring;

internal sealed class RecentSamples
{
    private const int Capacity = 120;
    private readonly object _gate = new();
    private readonly Queue<MonitorSample> _samples = new();

    private readonly UsageLedger _usage = new(DateTimeOffset.UtcNow, ProcessIdentityPolicy.ExactPaths);
    private long _usageThrough;
    private DateTimeOffset? _usageUntil;
    private double _usageSeconds;

    public object Usage(int limit, string? filter, string sort)
    {
        lock (_gate)
            return LinuxLiveReports.Usage(_usage, limit, filter, sort, _usage.Since, _usageUntil, _usageSeconds, "mcpSession");
    }

    public async Task<LinuxLiveWindow> SampleAsync(int seconds, CancellationToken token, bool connections = false, bool processTraffic = false)
    {
        var window = await LinuxLiveReports.SampleAsync(seconds, token, connections, processTraffic: processTraffic,
            collectFileDescriptors: true);
        lock (_gate)
        {
            foreach (var (previous, sample) in window.Samples.Zip(window.Samples.Skip(1)))
            {
                // Independent concurrent collectors can overlap. Count only complete, new intervals.
                if (previous.MonotonicTimestamp < _usageThrough) continue;
                _usage.Add(sample);
                _usageThrough = sample.MonotonicTimestamp;
                _usageUntil = sample.Timestamp;
                if (!sample.IsGap) _usageSeconds += sample.IntervalSeconds;
            }

            var last = _samples.LastOrDefault();
            foreach (var sample in window.Samples)
            {
                // Concurrent calls own independent collectors. Keep just one observation per elapsed interval.
                if (last is not null && sample.MonotonicTimestamp <= last.MonotonicTimestamp +
                    System.Diagnostics.Stopwatch.Frequency / 2) continue;
                _samples.Enqueue(sample with
                {
                    Processes = sample.Processes.OrderByDescending(process => process.ObservedCpuPercent).Take(1000).ToArray(),
                    CompactedProcesses = sample.CompactedProcesses + Math.Max(0, sample.Processes.Count - 1000)
                });
                last = sample;
                if (_samples.Count > Capacity) _samples.Dequeue();
            }
        }
        return window;
    }

    public MonitorSample[] Near(DateTimeOffset center)
    {
        lock (_gate)
            return _samples.Where(sample => (sample.Timestamp - center).Duration() <= TimeSpan.FromSeconds(15)).ToArray();
    }

    public object Report(int seconds, DateTimeOffset end, string sort, int top, int? pid, long? token, string? domain)
    {
        MonitorSample[] retained;
        lock (_gate) retained = _samples.ToArray();
        var start = end.AddSeconds(-seconds);
        var rows = retained.Where(sample => sample.Timestamp > start && sample.Timestamp <= end).Select(sample =>
        {
            var exact = pid is { } id ? LinuxLiveReports.FindProcess(sample, id, token, domain) : null;
            return new
            {
                System = LinuxLiveReports.Resources(sample), sample.CompactedProcesses,
                Processes = pid is null ? LinuxLiveReports.Processes(sample, sort, top) : exact is null ? [] : new[] { exact }
            };
        }).ToArray();
        return new
        {
            Source = "mcpSession",
            Status = rows.Length == 0 || (pid is not null && rows.All(row => row.Processes.Length == 0))
                ? "notObserved" : "available",
            StartUtc = start, EndUtc = end, Observations = rows.Length,
            RetainedFromUtc = retained.FirstOrDefault()?.Timestamp, RetainedToUtc = retained.LastOrDefault()?.Timestamp,
            Samples = rows
        };
    }
}
