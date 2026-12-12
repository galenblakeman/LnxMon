using System.Diagnostics;
using MonCore.Monitoring;

namespace MonCore.Linux;

public readonly record struct TcpTrafficBytes(ulong Sent, ulong Received)
{
    public static TcpTrafficBytes operator +(TcpTrafficBytes left, TcpTrafficBytes right) =>
        new(Add(left.Sent, right.Sent), Add(left.Received, right.Received));

    private static ulong Add(ulong left, ulong right) => ulong.MaxValue - left < right ? ulong.MaxValue : left + right;
}

/// <summary>Attributed byte deltas from retained, continuous intervals in one TCP accounting run.</summary>
public sealed class TcpTrafficPeriod
{
    private readonly Dictionary<string, TcpTrafficBytes> _apps = new(StringComparer.Ordinal);
    private readonly Dictionary<ProcessLifetimeIdentity, TcpTrafficBytes> _processes = [];

    public double ObservedSeconds { get; private set; }
    public bool Incomplete { get; private set; }

    public TcpTrafficBytes? ForApp(string executable) =>
        _apps.TryGetValue(executable, out var bytes) ? bytes : null;

    public TcpTrafficBytes? ForProcess(ProcessLifetimeIdentity identity) =>
        _processes.TryGetValue(identity, out var bytes) ? bytes : null;

    /// <param name="history">Chronological retained observations. Use null for a gap or missing capture.</param>
    /// <param name="end">The capture displayed in Connections.</param>
    /// <param name="seconds">The requested period length.</param>
    public static TcpTrafficPeriod Query(IEnumerable<TcpTrafficSnapshot?> history, TcpTrafficSnapshot end, int seconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(seconds);
        var totals = new TcpTrafficPeriod();
        if (!end.Available || end.ObservedAt <= 0)
        {
            totals.Incomplete = true;
            return totals;
        }

        var start = end.ObservedAt - seconds * Stopwatch.Frequency;
        TcpTrafficSnapshot? previous = null;
        long coveredTicks = 0;
        long latestTimestamp = 0;
        foreach (var capture in history)
        {
            if (capture is null)
            {
                previous = null;
                continue;
            }
            if (capture.ObservedAt > end.ObservedAt) break;
            // A repeated socket snapshot does not restore the baseline after a missing capture.
            if (capture.ObservedAt <= latestTimestamp) continue;
            latestTimestamp = capture.ObservedAt;
            if (previous is not null && CanAddInterval(capture, previous, end.Epoch, start))
            {
                coveredTicks += capture.ObservedAt - previous.ObservedAt;
                totals.Incomplete |= IsIncompleteInterval(capture, previous);
                AddIntervals(capture.ByApp, totals._apps);
                AddIntervals(capture.ByProcess, totals._processes);
            }

            if (ReferenceEquals(capture, end))
            {
                totals.ObservedSeconds = coveredTicks / (double)Stopwatch.Frequency;
                totals.Incomplete |= coveredTicks < seconds * Stopwatch.Frequency;
                return totals;
            }

            previous = capture;
        }

        // No retained anchor means the requested observation cannot be reconstructed.
        return new TcpTrafficPeriod { Incomplete = true };
    }

    private static bool CanAddInterval(TcpTrafficSnapshot capture, TcpTrafficSnapshot previous, long epoch, long start) =>
        capture.Available && capture.Epoch == epoch && previous.Available && previous.Epoch == epoch &&
        capture.IntervalStart == previous.ObservedAt && previous.ObservedAt >= start &&
        capture.ObservedAt > previous.ObservedAt;

    private static bool IsIncompleteInterval(TcpTrafficSnapshot capture, TcpTrafficSnapshot previous) =>
        capture.ScanIncomplete || previous.ScanIncomplete || capture.UnattributedSockets > 0 ||
        previous.UnattributedSockets > 0 || capture.IntervalIncomplete;

    private static void AddIntervals<TKey>(IReadOnlyDictionary<TKey, TcpTrafficReading> readings,
        Dictionary<TKey, TcpTrafficBytes> totals) where TKey : notnull
    {
        foreach (var (key, reading) in readings)
            if (reading.IntervalBytes is { } bytes)
                totals[key] = totals.GetValueOrDefault(key) + bytes;
    }
}
