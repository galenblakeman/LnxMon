namespace MonCore.Linux;

public static class LinuxHardwareInventory
{
    public static string? ReadProcessorModel()
    {
        return OperatingSystem.IsLinux() ? ReadProcessorModel("/proc/cpuinfo") : null;
    }

    internal static string? ReadProcessorModel(string path)
    {
        try { return File.ReadLines(path).Select(ParseProcessorModel).OfType<string>().FirstOrDefault(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? ParseProcessorModel(string line)
    {
        var separator = line.IndexOf(':');
        if (separator < 0 || line[..separator].Trim() is not ("model name" or "Hardware")) return null;

        var model = line[(separator + 1)..].Trim();
        return model.Length > 0 ? model : null;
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
