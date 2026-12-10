using System.Runtime.InteropServices;
using System.Text;
using MonCore.Monitoring;

namespace MonCore.Linux;

/// <summary>Optional driver-provided NVML readings for the first accessible NVIDIA adapter.</summary>
internal sealed class LinuxNvidiaReader(Guid generation) : IDisposable
{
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
            if (!_initialized) _initialized = Initialize() == 0;
            if (_initialized && DeviceCount(out var count) == 0)
            {
                var buffer = new byte[96];
                for (uint index = 0; index < count; index++)
                {
                    if (DeviceHandle(index, out var device) != 0) continue;
                    Array.Clear(buffer);
                    if (DeviceUuid(device, buffer, (uint)buffer.Length) != 0) continue;
                    var id = ReadString(buffer);
                    if (id.Length == 0) continue;
                    Array.Clear(buffer);
                    var name = DeviceName(device, buffer, (uint)buffer.Length) == 0 ? ReadString(buffer) : "";
                    devices.Add(new NvidiaDevice(new LinuxGpuDevice(id, name.Length == 0 ? "NVIDIA GPU" : name), device));
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _unavailable = true;
        }
        return _devices = devices.ToArray();
    }

    public void RequestDiscovery() => _nextProbe = 0;

    public LinuxGpuReading Read(NvidiaDevice adapter, bool sensors, string? selectedFan)
    {
        var (identity, device) = adapter;
        var (id, name) = identity;
        var memory = Optional<MemoryInfo>(() => DeviceMemory(device, out var info) == 0 ? info : null);
        var utilization = Optional<Utilization>(() => DeviceUtilization(device, out var info) == 0 ? info : null);
        var fanCount = Optional<uint>(() => DeviceFanCount(device, out var count) == 0 ? count : null) ?? 0;
        var channels = Enumerable.Range(0, (int)Math.Min(32, fanCount))
            .Select(fan => new LinuxFanChannel($"{id}/fan/{fan}", $"Fan {fan + 1} (NVIDIA target)", true)).ToArray();
        var fanIndex = Array.FindIndex(channels, fan => fan.Id == selectedFan);
        var thermal = sensors && Optional<uint>(() => DeviceTemperature(device, 0, out var celsius) == 0
            ? celsius : null) is > 0 and <= 150 and var temperature
            ? new GpuThermalReading(id, name, temperature, null, null, null, null)
            {
                Source = "NVIDIA NVML", SensorId = "core", SensorGeneration = generation
            } : null;
        var fanTarget = !sensors ? null : selectedFan is null
            ? Optional<uint>(() => DeviceFan(device, out var speed) == 0 ? speed : null)
            : fanIndex < 0 ? null : Optional<uint>(() => DeviceFanByIndex(device, (uint)fanIndex, out var speed) == 0 ? speed : null);
        return new LinuxGpuReading(id, name, utilization?.Gpu, memory?.Used, memory?.Total, thermal)
        {
            FanTargetPercent = fanTarget,
            FanChannels = channels,
            Watts = sensors ? Optional<double>(() => DevicePower(device, out var milliwatts) == 0 ? milliwatts / 1000d : null) : null
        };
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
        try { Shutdown(); }
        catch (EntryPointNotFoundException) { }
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
