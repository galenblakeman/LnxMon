namespace MonCore.Linux;

/// <summary>Reads physical drive sensors through sysfs at a slower cadence than resource counters.</summary>
internal sealed class LinuxDiskTemperatures(string sysRoot, Func<long>? clock = null)
{
    private const long PollMilliseconds = 60_000;
    private readonly Dictionary<string, (long NextRead, double? Celsius)> _readings = new(StringComparer.Ordinal);

    internal void Clear() => _readings.Clear();

    public (double? Primary, double? Secondary) Read(string? primary, string? secondary)
    {
        foreach (var name in _readings.Keys.ToArray())
            if (name != primary && name != secondary) _readings.Remove(name);

        var now = clock?.Invoke() ?? Environment.TickCount64;
        return (ReadDisk(primary, now), ReadDisk(secondary, now));
    }

    private double? ReadDisk(string? name, long now)
    {
        if (string.IsNullOrEmpty(name) || name != Path.GetFileName(name) || name is "." or "..") return null;
        if (_readings.TryGetValue(name, out var reading) && now < reading.NextRead) return reading.Celsius;

        var celsius = ReadSensor(name);
        _readings[name] = (now + PollMilliseconds, celsius);
        return celsius;
    }

    private double? ReadSensor(string name)
    {
        var block = ResolveBlockDevice(name);
        if (block is null) return null;

        var parent = Path.GetDirectoryName(block);
        var device = ResolveDirectory(Path.Combine(block, "device"));
        foreach (var directory in LinuxHardwareReader.Directories(Path.Combine(sysRoot, "class", "hwmon"), "hwmon*"))
        {
            var driver = LinuxHardwareReader.Text(directory, "name");
            if (driver is not ("nvme" or "drivetemp")) continue;

            var hwmon = ResolveDirectory(directory);
            var owner = hwmon is null ? null : ResolveDirectory(Path.Combine(hwmon, "device"));
            if (owner is null) continue;

            if (!MatchesSensorOwner(driver, owner, block, parent, device)) continue;
            if (LinuxHardwareReader.Text(owner, "power/runtime_status") is "suspended" or "suspending" or "resuming")
                return null;
            if (LinuxHardwareReader.Number(directory, "temp1_input") is >= -40_000 and <= 150_000 and var value)
                return value / 1000d;
        }

        return null;
    }

    private string? ResolveBlockDevice(string name)
    {
        var block = ResolveDirectory(Path.Combine(sysRoot, "class", "block", name));
        if (block is null) return null;
        return File.Exists(Path.Combine(block, "partition")) ? Path.GetDirectoryName(block) : block;
    }

    // NVMe publishes a controller temperature shared by its namespaces.
    private static bool MatchesSensorOwner(string driver, string owner, string block, string? parent, string? device) =>
        driver == "nvme" ? owner == parent || owner == device : owner == device || owner == block;

    private static string? ResolveDirectory(string path)
    {
        try
        {
            var directory = new DirectoryInfo(path);
            return directory.ResolveLinkTarget(returnFinalTarget: true)?.FullName ??
                (directory.Exists ? directory.FullName : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }
}
