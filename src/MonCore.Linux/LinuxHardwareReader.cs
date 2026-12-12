using System.Globalization;
using MonCore.Monitoring;

namespace MonCore.Linux;

/// <summary>Optional ordinary-user readings from recognized hwmon and DRM drivers.</summary>
internal sealed class LinuxHardwareReader : IDisposable
{
    private readonly Guid _generation = Guid.NewGuid();

    private readonly string _sysRoot;
    private readonly LinuxNvidiaReader? _nvidia;

    public LinuxHardwareReader(string sysRoot)
    {
        _sysRoot = sysRoot;
        if (sysRoot == "/sys") _nvidia = new LinuxNvidiaReader(_generation);
    }

    public void Dispose() => _nvidia?.Dispose();

    public CpuTemperatureReading? CpuTemperature()
    {
        CpuTemperatureReading? hottest = null;
        foreach (var directory in Directories(Path.Combine(_sysRoot, "class", "hwmon"), "hwmon*"))
        {
            var driver = Text(directory, "name");
            var input = driver switch
            {
                "coretemp" when Text(directory, "temp1_label")?.StartsWith("Package id ", StringComparison.Ordinal) == true
                    => "temp1",
                "k10temp" when Text(directory, "temp2_label") == "Tdie" => "temp2",
                "k10temp" when Text(directory, "temp1_label") == "Tctl" => "temp1",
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

    private FanInput[] _cpuFans = [];
    private long _nextFanDiscovery;
    private int _refreshFans;

    internal void RequestFanDiscovery() => Interlocked.Exchange(ref _refreshFans, 1);

    internal (int? Rpm, IReadOnlyList<LinuxFanChannel> Channels) CpuFan(string? selected, bool sample)
    {
        var now = Environment.TickCount64;
        if (Interlocked.Exchange(ref _refreshFans, 0) != 0 || now >= _nextFanDiscovery)
        {
            _nextFanDiscovery = now + 5_000;
            _cpuFans = Directories(Path.Combine(_sysRoot, "class", "hwmon"), "hwmon*")
                .Where(directory => Text(directory, "name") is not ("amdgpu" or "nouveau" or "nvidia"))
                .SelectMany(directory => Fans(directory, gpu: false)).DistinctBy(fan => fan.Channel.Id).ToArray();
        }

        var candidates = selected is null ? _cpuFans.Where(fan => fan.CpuLabel) :
            _cpuFans.Where(fan => fan.Channel.Id == selected);
        return (sample ? candidates.Select(ReadFan).Max() : null, _cpuFans.Select(fan => fan.Channel).ToArray());
    }

    private static IEnumerable<FanInput> Fans(string directory, bool gpu)
    {
        var driver = Text(directory, "name") ?? "hwmon";
        var identity = FanDeviceIdentity(directory);
        foreach (var file in Files(directory, "fan*_input").Order(StringComparer.Ordinal))
        {
            var input = Path.GetFileName(file);
            var name = input[..^"_input".Length];
            var label = Text(directory, name + "_label");
            var fallback = $"Fan {name[3..]}";
            yield return new FanInput(
                new LinuxFanChannel($"{identity}/{driver}/{name}", $"{label ?? fallback} ({driver})", gpu),
                directory, input, label?.Contains("CPU", StringComparison.OrdinalIgnoreCase) == true);
        }
    }

    private static string FanDeviceIdentity(string directory)
    {
        try
        {
            var owner = Directory.ResolveLinkTarget(Path.Combine(directory, "device"), returnFinalTarget: true);
            if (owner is not null) return owner.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return directory;
    }

    private static int? ReadFan(FanInput fan) =>
        Number(fan.Directory, fan.Input) is >= 0 and var rpm ? rpm : null;

    private sealed record FanInput(LinuxFanChannel Channel, string Directory, string Input, bool CpuLabel);

    private static string[] Files(string parent, string pattern)
    {
        try { return Directory.GetFiles(parent, pattern); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private int _refreshGpu;
    internal string? ActiveAmdGpuId { get; private set; }
    public IReadOnlyList<LinuxGpuDevice> GpuDevices { get; private set; } = [];
    public void RequestDeviceDiscovery() => Interlocked.Exchange(ref _refreshGpu, 1);

    public LinuxGpuReading? Gpu(bool sensors = true, string? selectedFan = null, string? selectedDevice = null)
    {
        if (Interlocked.Exchange(ref _refreshGpu, 0) != 0) _nvidia?.RequestDiscovery();
        var amd = AmdDevices().ToArray();
        var nvidia = _nvidia?.Devices() ?? [];
        GpuDevices = [.. amd.Select(adapter => adapter.Device), .. nvidia.Select(adapter => adapter.Device)];
        ActiveAmdGpuId = null;
        return !string.IsNullOrEmpty(selectedDevice)
            ? ReadSelectedGpu(amd, nvidia, selectedDevice, sensors, selectedFan)
            : ReadDefaultGpu(amd, nvidia, sensors, selectedFan);
    }

    private LinuxGpuReading? ReadSelectedGpu(AmdDevice[] amd, IReadOnlyList<LinuxNvidiaReader.NvidiaDevice> nvidia,
        string selectedDevice, bool sensors, string? selectedFan)
    {
        var amdAdapter = amd.FirstOrDefault(adapter => adapter.Device.Id == selectedDevice);
        if (amdAdapter is not null)
        {
            ActiveAmdGpuId = amdAdapter.Device.Id;
            return ReadAmdGpu(amdAdapter, sensors, selectedFan);
        }
        var nvidiaAdapter = nvidia.FirstOrDefault(adapter => adapter.Device.Id == selectedDevice);
        return nvidiaAdapter is null ? null : _nvidia?.Read(nvidiaAdapter, sensors, selectedFan);
    }

    private LinuxGpuReading? ReadDefaultGpu(AmdDevice[] amd, IReadOnlyList<LinuxNvidiaReader.NvidiaDevice> nvidia,
        bool sensors, string? selectedFan)
    {
        var primary = amd.Length == 0 ? null : ReadAmdGpu(amd[0], sensors, selectedFan);
        if (primary is { Load: not null } or { Thermal: not null } or { Total: not null } || nvidia.Count == 0)
        {
            ActiveAmdGpuId = primary?.Id;
            return primary;
        }

        return _nvidia?.Read(nvidia[0], sensors, selectedFan);
    }

    private IEnumerable<AmdDevice> AmdDevices()
    {
        foreach (var directory in Directories(Path.Combine(_sysRoot, "class", "drm"), "card*").Order(StringComparer.Ordinal))
        {
            var card = Path.GetFileName(directory);
            if (card.Length <= 4 || card.AsSpan(4).ContainsAnyExceptInRange('0', '9')) continue;
            var device = Path.Combine(directory, "device");
            if (LinkName(Path.Combine(device, "driver")) != "amdgpu") continue;
            var id = LinkName(device) ?? card;
            yield return new AmdDevice(new LinuxGpuDevice(id, $"AMD GPU ({id})"), device);
        }
    }

    private sealed record AmdDevice(LinuxGpuDevice Device, string Path);

    private LinuxGpuReading ReadAmdGpu(AmdDevice adapter, bool sensors, string? selectedFan)
    {
        var (id, name) = adapter.Device;
        var device = adapter.Path;
        var status = Text(device, "power/runtime_status");
        if (status is "suspended" or "suspending" or "resuming")
            return new LinuxGpuReading(id, name, null, null, null, null);
        var load = Number(device, "gpu_busy_percent");
        var used = Bytes(device, "mem_info_vram_used");
        var total = Bytes(device, "mem_info_vram_total");
        var (thermal, watts, clockMhz, fans) = ReadAmdSensors(adapter, sensors);
        return new LinuxGpuReading(id, name, load is >= 0 and <= 100 ? load : null, used, total, thermal)
        {
            FanRpm = sensors ? fans.Where(fan => selectedFan is null || fan.Channel.Id == selectedFan).Select(ReadFan).Max() : null,
            FanChannels = fans.Select(fan => fan.Channel).DistinctBy(channel => channel.Id).ToArray(),
            Watts = watts,
            ClockMhz = clockMhz,
            SharedUsed = Bytes(device, "mem_info_gtt_used")
        };
    }

    private (GpuThermalReading? Thermal, double? Watts, double? ClockMhz, List<FanInput> Fans)
        ReadAmdSensors(AmdDevice adapter, bool sensors)
    {
        GpuThermalReading? thermal = null;
        double? watts = null;
        double? clockMhz = null;
        var fans = new List<FanInput>();
        foreach (var sensor in Directories(Path.Combine(adapter.Path, "hwmon"), "hwmon*"))
        {
            if (Text(sensor, "name") != "amdgpu") continue;
            fans.AddRange(Fans(sensor, gpu: true));
            if (!sensors) continue;
            clockMhz = ReadAmdClock(sensor) ?? clockMhz;
            watts = ReadAmdPower(sensor) ?? watts;
            thermal = ReadAmdThermal(sensor, adapter.Device) ?? thermal;
        }
        return (thermal, watts, clockMhz, fans);
    }

    private static double? ReadAmdClock(string sensor) =>
        Text(sensor, "freq1_label") == "sclk" && Bytes(sensor, "freq1_input") is > 0 and var hertz
            ? hertz / 1_000_000d : null;

    private static double? ReadAmdPower(string sensor) =>
        (Bytes(sensor, "power1_average") ?? Bytes(sensor, "power1_input")) / 1_000_000d;

    private GpuThermalReading? ReadAmdThermal(string sensor, LinuxGpuDevice device)
    {
        if (Text(sensor, "temp1_label") != "edge" || Temperature(sensor, "temp1_input") is not { } temperature)
            return null;
        return new GpuThermalReading(device.Id, device.Name, temperature, null, null, null, null)
        {
            Source = "Linux hwmon",
            SensorId = "edge",
            SensorGeneration = _generation
        };
    }

    internal static string[] Directories(string parent, string pattern)
    {
        try { return Directory.GetDirectories(parent, pattern); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static string? LinkName(string path)
    {
        try { return Path.GetFileName(new DirectoryInfo(path).LinkTarget); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static string? Text(string directory, string name)
    {
        try { return File.ReadAllText(Path.Combine(directory, name)).Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static int? Number(string directory, string name) =>
        int.TryParse(Text(directory, name), CultureInfo.InvariantCulture, out var number) ? number : null;

    private static ulong? Bytes(string directory, string name) =>
        ulong.TryParse(Text(directory, name), CultureInfo.InvariantCulture, out var bytes) ? bytes : null;

    internal static double? Temperature(string directory, string name) =>
        Number(directory, name) is >= 1_000 and <= 150_000 and var millidegrees ? millidegrees / 1000d : null;
}

internal sealed record LinuxGpuReading(string Id, string Name, double? Load, ulong? Used, ulong? Total,
    GpuThermalReading? Thermal)
{
    public int? FanRpm { get; init; }
    public uint? FanTargetPercent { get; init; }
    public double? Watts { get; init; }
    public double? ClockMhz { get; init; }
    public ulong? SharedUsed { get; init; }
    public IReadOnlyList<LinuxFanChannel> FanChannels { get; init; } = [];
}
