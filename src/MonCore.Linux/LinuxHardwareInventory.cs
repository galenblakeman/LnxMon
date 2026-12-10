namespace MonCore.Linux;

public static class LinuxHardwareInventory
{
    public static string? ReadProcessorModel()
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            foreach (var line in File.ReadLines("/proc/cpuinfo"))
            {
                var separator = line.IndexOf(':');
                if (separator < 0 || line[..separator].Trim() is not ("model name" or "Hardware")) continue;
                var model = line[(separator + 1)..].Trim();
                if (model.Length > 0) return model;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    internal static string? BoardSerial()
    {
        try
        {
            var serial = File.ReadAllText("/sys/class/dmi/id/board_serial").Trim();
            return serial.Length > 0 ? serial : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public static string[] Disks() => DiscoverNames("/sys/block", name => !name.StartsWith("loop", StringComparison.Ordinal) &&
        !name.StartsWith("ram", StringComparison.Ordinal) && !name.StartsWith("zram", StringComparison.Ordinal));

    public static string[] Interfaces() => DiscoverNames("/sys/class/net", name => name != "lo");

    private static string[] DiscoverNames(string directory, Func<string, bool> include)
    {
        if (!OperatingSystem.IsLinux()) return [];
        try
        {
            return Directory.EnumerateDirectories(directory).Select(Path.GetFileName).OfType<string>()
                .Where(include).Order(StringComparer.Ordinal).ToArray();
        }
        catch (IOException) { return []; }
        catch (UnauthorizedAccessException) { return []; }
    }
}
