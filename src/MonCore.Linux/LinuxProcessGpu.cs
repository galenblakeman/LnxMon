using System.Globalization;

namespace MonCore.Linux;

/// <summary>Observed AMDGPU engine busy time for DRM clients with one readable owner.</summary>
internal sealed class LinuxProcessGpu(string procRoot, long clockTicksPerSecond)
{
    private const int DescriptorBudget = 8192;
    private const int DescriptorsPerProcess = 1024;
    private Dictionary<(string Device, uint Client), Client> _previous = [];

    private sealed record Client(RawProcess? Owner, Dictionary<string, ulong> Engines);

    public void Reset() => _previous.Clear();

    public Dictionary<int, double> Read(string? device, IEnumerable<RawProcess> processes, double elapsed)
    {
        var baseline = _previous;
        _previous = [];
        var rates = new Dictionary<int, double>();
        if (device is null || !CollectClients(device, processes) || elapsed is <= 0 or > 10) return rates;
        foreach (var (key, client) in _previous)
        {
            if (client.Owner is not { } owner || !baseline.TryGetValue(key, out var old) ||
                !HasSameOwner(owner, old.Owner)) continue;
            if (ReadEngineDelta(client, old) is { } delta)
                rates[owner.Pid] = rates.GetValueOrDefault(owner.Pid) + delta / (elapsed * 10_000_000);
        }
        return rates;
    }

    private bool CollectClients(string device, IEnumerable<RawProcess> processes)
    {
        var budget = DescriptorBudget;
        foreach (var process in processes)
        {
            var clients = ReadClients(process, device, ref budget);
            if (budget < 0)
            {
                _previous.Clear();
                return false;
            }

            foreach (var (id, engines) in clients)
            {
                var key = (device, id);
                // One client may appear under multiple PIDs after a descriptor is shared.
                if (!_previous.TryAdd(key, new Client(process, engines)))
                    _previous[key] = new Client(null, engines);
            }
        }
        return true;
    }

    private static bool HasSameOwner(RawProcess owner, RawProcess? previous) =>
        previous is not null && owner.Pid == previous.Pid &&
        owner.StartMicroseconds == previous.StartMicroseconds && owner.ExecutablePath == previous.ExecutablePath;

    private static double? ReadEngineDelta(Client current, Client previous)
    {
        double? delta = null;
        foreach (var (engine, nanoseconds) in current.Engines)
        {
            if (!previous.Engines.TryGetValue(engine, out var before)) continue;
            if (nanoseconds < before)
            {
                current.Engines[engine] = before;
                continue;
            }
            delta = delta.GetValueOrDefault() + (nanoseconds - before);
        }
        return delta;
    }

    private Dictionary<uint, Dictionary<string, ulong>> ReadClients(RawProcess process, string device, ref int budget)
    {
        var clients = new Dictionary<uint, Dictionary<string, ulong>>();
        var pid = process.Pid.ToString(CultureInfo.InvariantCulture);
        try
        {
            var remaining = DescriptorsPerProcess;
            foreach (var path in Directory.EnumerateFiles(Path.Combine(procRoot, pid, "fdinfo")))
            {
                if (--budget < 0) return [];
                if (--remaining < 0) break;
                ReadClient(path, device, clients);
            }
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }

        return clients.Count != 0 &&
            LinuxProcReader.ReadStartMicroseconds(procRoot, process.Pid, clockTicksPerSecond) != process.StartMicroseconds
            ? [] : clients;
    }

    private static void ReadClient(string path, string device, Dictionary<uint, Dictionary<string, ulong>> clients)
    {
        try
        {
            string? driver = null;
            string? pci = null;
            uint? id = null;
            var engines = new Dictionary<string, ulong>(StringComparer.Ordinal);
            foreach (var line in File.ReadLines(path))
            {
                var colon = line.IndexOf(':');
                if (colon < 0) continue;
                var key = line.AsSpan(0, colon);
                var value = line.AsSpan(colon + 1).Trim();
                if (key.SequenceEqual("drm-driver")) driver = value.ToString();
                else if (key.SequenceEqual("drm-pdev")) pci = value.ToString();
                else if (key.SequenceEqual("drm-client-id") && uint.TryParse(value, CultureInfo.InvariantCulture, out var client))
                    id = client;
                else if (key.StartsWith("drm-engine-", StringComparison.Ordinal) &&
                    value.EndsWith(" ns", StringComparison.Ordinal) &&
                    ulong.TryParse(value[..^3].TrimEnd(), CultureInfo.InvariantCulture, out var time))
                    engines[key.ToString()] = time;
            }

            if (driver == "amdgpu" && pci == device && id is { } clientId && engines.Count > 0)
                clients.TryAdd(clientId, engines);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
