using System.Diagnostics;
using System.Globalization;

namespace MonCore.Linux;

internal sealed class LinuxNetworkReader(string procRoot, string sysRoot)
{
    private const uint RouteUp = 0x1;
    private const uint RouteReject = 0x200;
    private const int TrafficWindow = 3;

    private readonly Queue<Dictionary<string, double>> _recentTraffic = new();
    private Dictionary<string, RawCounter> _previous = new(StringComparer.Ordinal);
    private long _previousTimestamp;
    private string? _automaticInterface;

    public RawCounter? Read(string? selected, long timestamp)
    {
        var counters = ReadCounters();
        var candidates = counters.Values.Where(counter => counter.Id != "lo" && IsUsable(counter.Id))
            .ToDictionary(counter => counter.Id, StringComparer.Ordinal);
        var traffic = ObserveTraffic(candidates, timestamp);

        if (selected is not null)
        {
            _automaticInterface = null;
            return counters.TryGetValue(selected, out var manual) ? WithLinkSpeed(manual, null) : null;
        }

        var ipv4 = BestDefaultInterfaces(candidates, ipv6: false);
        var ipv6 = BestDefaultInterfaces(candidates, ipv6: true);
        var defaults = ipv4.Concat(ipv6).Distinct(StringComparer.Ordinal).ToArray();
        if (defaults.Length > 0)
        {
            if (_automaticInterface is null || !defaults.Contains(_automaticInterface, StringComparer.Ordinal))
                _automaticInterface = defaults[0];
            return WithLinkSpeed(candidates[_automaticInterface], "Default route");
        }

        if (_automaticInterface is not null && candidates.TryGetValue(_automaticInterface, out var current)
            && traffic.GetValueOrDefault(current.Id) > 0)
            return WithLinkSpeed(current, "Recent traffic");

        var fallback = candidates.Values
            .OrderByDescending(counter => _recentTraffic.Sum(sample => sample.GetValueOrDefault(counter.Id)))
            .ThenByDescending(counter => counter.Id == _automaticInterface)
            .ThenBy(counter => counter.Id, StringComparer.Ordinal)
            .FirstOrDefault();
        _automaticInterface = fallback?.Id;
        if (fallback is null) return null;
        var reason = _recentTraffic.Any(sample => sample.GetValueOrDefault(fallback.Id) > 0)
            ? "Recent traffic" : "Available interface";
        return WithLinkSpeed(fallback, reason);
    }

    private Dictionary<string, RawCounter> ReadCounters()
    {
        var counters = new Dictionary<string, RawCounter>(StringComparer.Ordinal);
        foreach (var line in ReadLines(Path.Combine(procRoot, "net", "dev")).Skip(2))
        {
            var colon = line.IndexOf(':');
            if (colon < 0) continue;
            var id = line[..colon].Trim();
            var fields = Fields(line[(colon + 1)..]);
            if (fields.Length >= 9 && ulong.TryParse(fields[0], CultureInfo.InvariantCulture, out var received)
                && ulong.TryParse(fields[8], CultureInfo.InvariantCulture, out var sent))
                counters[id] = new RawCounter(id, received, sent);
        }
        return counters;
    }

    private Dictionary<string, double> ObserveTraffic(Dictionary<string, RawCounter> candidates, long timestamp)
    {
        var traffic = new Dictionary<string, double>(StringComparer.Ordinal);
        var elapsed = (timestamp - _previousTimestamp) / (double)Stopwatch.Frequency;
        if (elapsed is > 0 and <= 10)
        {
            foreach (var (id, counter) in candidates)
            {
                if (_previous.TryGetValue(id, out var previous) && counter.Read >= previous.Read && counter.Write >= previous.Write)
                    traffic[id] = ((double)(counter.Read - previous.Read) + (counter.Write - previous.Write)) / elapsed;
                else
                    foreach (var sample in _recentTraffic)
                        sample.Remove(id);
            }
        }
        else
        {
            _recentTraffic.Clear();
        }

        _previous = candidates;
        _previousTimestamp = timestamp;
        _recentTraffic.Enqueue(traffic);
        if (_recentTraffic.Count > TrafficWindow) _recentTraffic.Dequeue();
        return traffic;
    }

    private string[] BestDefaultInterfaces(Dictionary<string, RawCounter> candidates, bool ipv6)
    {
        var file = Path.Combine(procRoot, "net", ipv6 ? "ipv6_route" : "route");
        var routes = new List<(string Id, uint Metric)>();
        foreach (var line in ReadLines(file))
        {
            var fields = Fields(line);
            if (!IsDefaultRoute(fields, ipv6)) continue;
            var id = fields[ipv6 ? 9 : 0];
            if (candidates.ContainsKey(id) && RouteMetric(fields, ipv6) is { } metric)
                routes.Add((id, metric));
        }

        if (routes.Count == 0) return [];
        var bestMetric = routes.Min(route => route.Metric);
        return routes.Where(route => route.Metric == bestMetric).Select(route => route.Id).ToArray();
    }

    private static bool IsDefaultRoute(string[] fields, bool ipv6) => ipv6
        ? fields.Length >= 10 && fields[0] == "00000000000000000000000000000000" && fields[1] == "00" && fields[3] == "00"
        : fields.Length >= 8 && fields[1] == "00000000" && fields[7] == "00000000";

    private static uint? RouteMetric(string[] fields, bool ipv6)
    {
        if (!uint.TryParse(fields[ipv6 ? 8 : 3], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var flags) ||
            (flags & (RouteUp | RouteReject)) != RouteUp) return null;
        return uint.TryParse(fields[ipv6 ? 5 : 6], ipv6 ? NumberStyles.HexNumber : NumberStyles.Integer,
            CultureInfo.InvariantCulture, out var metric) ? metric : null;
    }

    private bool IsUsable(string id)
    {
        var state = ReadLines(Path.Combine(sysRoot, "class", "net", id, "operstate")).FirstOrDefault();
        return state is not ("down" or "lowerlayerdown" or "notpresent" or "dormant" or "testing");
    }

    private RawCounter WithLinkSpeed(RawCounter counter, string? reason)
    {
        var speed = ReadLines(Path.Combine(sysRoot, "class", "net", counter.Id, "speed")).FirstOrDefault();
        return counter with
        {
            LinkBitsPerSecond = long.TryParse(speed, CultureInfo.InvariantCulture, out var mbps)
                && mbps is > 0 and <= long.MaxValue / 1_000_000 ? mbps * 1_000_000 : null,
            NetworkSelection = reason
        };
    }

    private static string[] Fields(string line) =>
        line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);

    private static string[] ReadLines(string path)
    {
        try { return File.ReadAllLines(path); }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }
}
