using System.Globalization;
using MonCore.Monitoring;

namespace MonCore.Linux;

/// <summary>Optional ordinary-user readings from recognized hwmon and DRM drivers.</summary>
internal sealed class LinuxHardwareReader(string sysRoot)
{
    private readonly Guid _generation = Guid.NewGuid();

    public CpuTemperatureReading? CpuTemperature()
    {
        CpuTemperatureReading? hottest = null;
        foreach (var directory in Directories(Path.Combine(sysRoot, "class", "hwmon"), "hwmon*"))
        {
            var driver = Text(directory, "name");
            var input = driver switch
            {
                "coretemp" when Text(directory, "temp1_label")?.StartsWith("Package id ", StringComparison.Ordinal) == true
                    => "temp1",
                "k10temp" when Text(directory, "temp2_label") == "Tdie" => "temp2",
                _ => null
            };
            if (input is null || Temperature(directory, input + "_input") is not { } celsius ||
                hottest is not null && celsius <= hottest.Celsius) continue;
            var id = Path.GetFileName(directory);
            hottest = new CpuTemperatureReading(_generation, id, driver!, $"{id}/{input}",
                Text(directory, input + "_label") ?? input, celsius, "Linux hwmon");
        }
        return hottest;
    }

    public LinuxGpuReading? Gpu()
    {
        foreach (var directory in Directories(Path.Combine(sysRoot, "class", "drm"), "card*").Order(StringComparer.Ordinal))
        {
            var card = Path.GetFileName(directory);
            if (card.Length <= 4 || card.AsSpan(4).ContainsAnyExceptInRange('0', '9')) continue;
            var device = Path.Combine(directory, "device");
            if (LinkName(Path.Combine(device, "driver")) != "amdgpu") continue;
            var id = LinkName(device) ?? card;
            var name = $"AMD GPU ({card})";
            var status = Text(device, "power/runtime_status");
            if (status is "suspended" or "suspending" or "resuming")
                return new LinuxGpuReading(id, name, null, null, null, null);
            var load = Number(device, "gpu_busy_percent");
            var used = Bytes(device, "mem_info_vram_used");
            var total = Bytes(device, "mem_info_vram_total");
            GpuThermalReading? thermal = null;
            foreach (var sensor in Directories(Path.Combine(device, "hwmon"), "hwmon*"))
            {
                if (Text(sensor, "name") != "amdgpu" || Text(sensor, "temp1_label") != "edge" ||
                    Temperature(sensor, "temp1_input") is not { } temperature) continue;
                thermal = new GpuThermalReading(id, name, temperature, null, null, null, null)
                {
                    Source = "Linux hwmon",
                    SensorId = "edge",
                    SensorGeneration = _generation
                };
                break;
            }
            return new LinuxGpuReading(id, name, load is >= 0 and <= 100 ? load : null, used, total, thermal);
        }
        return null;
    }

    private static string[] Directories(string parent, string pattern)
    {
        try { return Directory.GetDirectories(parent, pattern); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static string? LinkName(string path)
    {
        try { return Path.GetFileName(new DirectoryInfo(path).LinkTarget); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string? Text(string directory, string name)
    {
        try { return File.ReadAllText(Path.Combine(directory, name)).Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static int? Number(string directory, string name) =>
        int.TryParse(Text(directory, name), CultureInfo.InvariantCulture, out var number) ? number : null;

    private static ulong? Bytes(string directory, string name) =>
        ulong.TryParse(Text(directory, name), CultureInfo.InvariantCulture, out var bytes) ? bytes : null;

    private static double? Temperature(string directory, string name) =>
        Number(directory, name) is >= 1_000 and <= 150_000 and var millidegrees ? millidegrees / 1000d : null;
}

internal sealed record LinuxGpuReading(string Id, string Name, double? Load, ulong? Used, ulong? Total,
    GpuThermalReading? Thermal);
