using System.Runtime.InteropServices;
using System.Text;
using MonCore.Monitoring;

namespace MonCore.Linux;

/// <summary>Optional driver-provided NVML readings for the first accessible NVIDIA adapter.</summary>
internal sealed class LinuxNvidiaReader(Guid generation, LinuxNvidiaReader.INvml nvml) : IDisposable
{
    public LinuxNvidiaReader(Guid generation) : this(generation, new NativeNvml()) { }

    private const string Library = "libnvidia-ml.so.1";
    private bool _initialized;
    private bool _unavailable;
    private long _nextProbe;

    private NvidiaDevice[] _devices = [];

    internal sealed record NvidiaDevice(LinuxGpuDevice Device, nint Handle);

    public IReadOnlyList<NvidiaDevice> Devices()
    {
        var now = Environment.TickCount64;
        if (_unavailable || now < _nextProbe) return _devices;
        _nextProbe = now + 3_000;
        var devices = new List<NvidiaDevice>();
        try
        {
            if (!_initialized) _initialized = nvml.Initialize();
            if (_initialized) ReadDevices(devices);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _unavailable = true;
        }
        return _devices = devices.ToArray();
    }

    private void ReadDevices(List<NvidiaDevice> devices)
    {
        var count = nvml.GetDeviceCount();
        var buffer = new byte[96];
        for (uint index = 0; index < count; index++)
        {
            if (ReadDevice(index, buffer) is { } device) devices.Add(device);
        }
    }

    private NvidiaDevice? ReadDevice(uint index, byte[] buffer)
    {
        if (!nvml.TryGetDevice(index, out var device)) return null;
        Array.Clear(buffer);
        if (!nvml.TryGetUuid(device, buffer)) return null;
        var id = ReadString(buffer);
        if (id.Length == 0) return null;
        Array.Clear(buffer);
        var name = nvml.TryGetName(device, buffer) ? ReadString(buffer) : "";
        return new NvidiaDevice(new LinuxGpuDevice(id, name.Length == 0 ? "NVIDIA GPU" : name), device);
    }

    public void RequestDiscovery() => _nextProbe = 0;

    public LinuxGpuReading Read(NvidiaDevice adapter, bool sensors, string? selectedFan)
    {
        var (identity, device) = adapter;
        var (id, name) = identity;
        var (used, total) = nvml.GetMemory(device);
        var utilization = nvml.GetLoad(device);
        var channels = ReadFanChannels(id, device);
        var thermal = sensors ? ReadThermal(device, id, name) : null;
        return new LinuxGpuReading(id, name, utilization, used, total, thermal)
        {
            FanTargetPercent = sensors ? ReadFanTarget(device, channels, selectedFan) : null,
            FanChannels = channels,
            Watts = sensors ? nvml.GetPower(device) : null
        };
    }

    private LinuxFanChannel[] ReadFanChannels(string id, nint device)
    {
        var count = nvml.GetFanCount(device);
        return Enumerable.Range(0, (int)Math.Min(32, count))
            .Select(fan => new LinuxFanChannel($"{id}/fan/{fan}", $"Fan {fan + 1} (NVIDIA target)", true)).ToArray();
    }

    private GpuThermalReading? ReadThermal(nint device, string id, string name)
    {
        var celsius = nvml.GetTemperature(device);
        return celsius is > 0 and <= 150 and var reading
            ? new GpuThermalReading(id, name, reading, null, null, null, null)
            {
                Source = "NVIDIA NVML", SensorId = "core", SensorGeneration = generation
            } : null;
    }

    private uint? ReadFanTarget(nint device, LinuxFanChannel[] channels, string? selectedFan)
    {
        if (selectedFan is null)
            return nvml.GetFanSpeed(device);

        var index = Array.FindIndex(channels, fan => fan.Id == selectedFan);
        return index < 0 ? null : nvml.GetFanSpeed(device, (uint)index);
    }

    private static string ReadString(byte[] buffer)
    {
        var end = Array.IndexOf(buffer, (byte)0);
        return Encoding.UTF8.GetString(buffer, 0, end < 0 ? buffer.Length : end);
    }

    public void Dispose()
    {
        if (!_initialized) return;
        _initialized = false;
        try { nvml.Shutdown(); }
        catch (EntryPointNotFoundException) { }
    }

    internal interface INvml
    {
        bool Initialize();
        void Shutdown();
        uint GetDeviceCount();
        bool TryGetDevice(uint index, out nint device);
        bool TryGetUuid(nint device, byte[] buffer);
        bool TryGetName(nint device, byte[] buffer);
        (ulong? Used, ulong? Total) GetMemory(nint device);
        uint? GetLoad(nint device);
        uint GetFanCount(nint device);
        uint? GetTemperature(nint device);
        uint? GetFanSpeed(nint device);
        uint? GetFanSpeed(nint device, uint index);
        double? GetPower(nint device);
    }

    private sealed class NativeNvml : INvml
    {
        public bool Initialize() => LinuxNvidiaReader.Initialize() == 0;
        public void Shutdown() => LinuxNvidiaReader.Shutdown();
        public uint GetDeviceCount() => DeviceCount(out var count) == 0 ? count : 0;
        public bool TryGetDevice(uint index, out nint device) => DeviceHandle(index, out device) == 0;
        public bool TryGetUuid(nint device, byte[] buffer) => DeviceUuid(device, buffer, (uint)buffer.Length) == 0;
        public bool TryGetName(nint device, byte[] buffer) => DeviceName(device, buffer, (uint)buffer.Length) == 0;

        public (ulong? Used, ulong? Total) GetMemory(nint device)
        {
            var memory = Optional<MemoryInfo>(() => DeviceMemory(device, out var info) == 0 ? info : null);
            return (memory?.Used, memory?.Total);
        }

        public uint? GetLoad(nint device) =>
            Optional<uint>(() => DeviceUtilization(device, out var info) == 0 ? info.Gpu : null);

        public uint GetFanCount(nint device) =>
            Optional<uint>(() => DeviceFanCount(device, out var fans) == 0 ? fans : null) ?? 0;

        public uint? GetTemperature(nint device) =>
            Optional<uint>(() => DeviceTemperature(device, 0, out var temperature) == 0 ? temperature : null);

        public uint? GetFanSpeed(nint device) =>
            Optional<uint>(() => DeviceFan(device, out var speed) == 0 ? speed : null);

        public uint? GetFanSpeed(nint device, uint index) =>
            Optional<uint>(() => DeviceFanByIndex(device, index, out var speed) == 0 ? speed : null);

        public double? GetPower(nint device) =>
            Optional<double>(() => DevicePower(device, out var milliwatts) == 0 ? milliwatts / 1000d : null);
    }

    private static T? Optional<T>(Func<T?> query) where T : struct
    {
        try { return query(); }
        catch (EntryPointNotFoundException) { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInfo { public ulong Total, Free, Used; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Utilization { public uint Gpu, Memory; }

    [DllImport(Library, EntryPoint = "nvmlDeviceGetMemoryInfo")]
    private static extern int DeviceMemory(nint device, out MemoryInfo info);

    [DllImport(Library, EntryPoint = "nvmlDeviceGetUtilizationRates")]
    private static extern int DeviceUtilization(nint device, out Utilization utilization);

    [DllImport(Library, EntryPoint = "nvmlDeviceGetNumFans")]
    private static extern int DeviceFanCount(nint device, out uint count);

    [DllImport(Library, EntryPoint = "nvmlDeviceGetFanSpeed_v2")]
    private static extern int DeviceFanByIndex(nint device, uint index, out uint speed);

    [DllImport(Library, EntryPoint = "nvmlDeviceGetFanSpeed")]
    private static extern int DeviceFan(nint device, out uint speed);

    [DllImport(Library, EntryPoint = "nvmlDeviceGetPowerUsage")]
    private static extern int DevicePower(nint device, out uint milliwatts);

    [DllImport(Library, EntryPoint = "nvmlInit_v2")]
    private static extern int Initialize();

    [DllImport(Library, EntryPoint = "nvmlShutdown")]
    private static extern int Shutdown();

    [DllImport(Library, EntryPoint = "nvmlDeviceGetCount_v2")]
    private static extern int DeviceCount(out uint count);

    [DllImport(Library, EntryPoint = "nvmlDeviceGetHandleByIndex_v2")]
    private static extern int DeviceHandle(uint index, out nint device);

    [DllImport(Library, EntryPoint = "nvmlDeviceGetTemperature")]
    private static extern int DeviceTemperature(nint device, uint sensor, out uint celsius);

    [DllImport(Library, EntryPoint = "nvmlDeviceGetUUID")]
    private static extern int DeviceUuid(nint device, [Out] byte[] buffer, uint length);

    [DllImport(Library, EntryPoint = "nvmlDeviceGetName")]
    private static extern int DeviceName(nint device, [Out] byte[] buffer, uint length);
}
