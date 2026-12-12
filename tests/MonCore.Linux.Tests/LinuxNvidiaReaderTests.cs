using System.Text;
using MonCore.Linux;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

public sealed class LinuxNvidiaReaderTests
{
    [Test]
    public void DiscoveryKeepsIdentifiedAdaptersAndCachesTheResult()
    {
        var driver = new FixtureNvml();
        using var reader = new LinuxNvidiaReader(Guid.Empty, driver);
        var devices = reader.Devices();

        Assert.That(devices.Select(adapter => adapter.Device), Is.EqualTo(new[]
        {
            new LinuxGpuDevice("GPU-fixture", "Fixture NVIDIA"),
            new LinuxGpuDevice("GPU-fallback", "NVIDIA GPU")
        }));
        Assert.That(reader.Devices(), Is.SameAs(devices));

        reader.RequestDiscovery();
        Assert.That(reader.Devices(), Is.Not.SameAs(devices));
        Assert.That(driver.InitializeCalls, Is.EqualTo(1));
        reader.Dispose();
        Assert.That(driver.ShutdownCalls, Is.EqualTo(1));
    }

    [Test]
    public void DriverLoadFailureDisablesDiscoveryRetries()
    {
        var driver = new FixtureNvml { MissingDriver = true };
        using var reader = new LinuxNvidiaReader(Guid.Empty, driver);

        Assert.That(reader.Devices(), Is.Empty);
        reader.RequestDiscovery();
        Assert.That(reader.Devices(), Is.Empty);
        Assert.That(driver.InitializeCalls, Is.EqualTo(1));
    }

    [Test]
    public void DisabledSensorsKeepLoadMemoryAndFanDiscoveryWithoutQueryingSensors()
    {
        var driver = new FixtureNvml();
        using var reader = new LinuxNvidiaReader(Guid.Empty, driver);
        var adapter = reader.Devices().First();
        var reading = reader.Read(adapter, sensors: false, selectedFan: null);

        Assert.That(reading.Load, Is.EqualTo(25));
        Assert.That(reading.Used, Is.EqualTo(256));
        Assert.That(reading.Total, Is.EqualTo(1024));
        Assert.That(reading.FanChannels.Select(fan => fan.Id), Is.EqualTo(new[] { "GPU-fixture/fan/0", "GPU-fixture/fan/1" }));
        Assert.That(reading.Thermal, Is.Null);
        Assert.That(reading.FanTargetPercent, Is.Null);
        Assert.That(reading.Watts, Is.Null);
        Assert.That(driver.SensorQueries, Is.Zero);
    }

    [Test]
    public void EnabledSensorsReadTemperaturePowerAndTheSelectedFan()
    {
        var generation = Guid.NewGuid();
        var driver = new FixtureNvml();
        using var reader = new LinuxNvidiaReader(generation, driver);
        var adapter = reader.Devices().First();
        var reading = reader.Read(adapter, sensors: true, selectedFan: "GPU-fixture/fan/1");

        Assert.That(reading.Thermal?.TemperatureCelsius, Is.EqualTo(62));
        Assert.That(reading.Thermal?.SensorGeneration, Is.EqualTo(generation));
        Assert.That(reading.Watts, Is.EqualTo(44.5));
        Assert.That(reading.FanTargetPercent, Is.EqualTo(51));
        Assert.That(reader.Read(adapter, true, null).FanTargetPercent, Is.EqualTo(48));

        driver.Temperature = 151;
        var missing = reader.Read(adapter, true, "unknown");
        Assert.That(missing.Thermal, Is.Null);
        Assert.That(missing.FanTargetPercent, Is.Null);
    }

    private sealed class FixtureNvml : LinuxNvidiaReader.INvml
    {
        public bool MissingDriver { get; init; }
        public uint? Temperature { get; set; } = 62;
        public int InitializeCalls { get; private set; }
        public int ShutdownCalls { get; private set; }
        public int SensorQueries { get; private set; }

        public bool Initialize()
        {
            InitializeCalls++;
            if (MissingDriver) throw new DllNotFoundException();
            return true;
        }

        public void Shutdown() => ShutdownCalls++;
        public uint GetDeviceCount() => 5;

        public bool TryGetDevice(uint index, out nint device)
        {
            device = (nint)index;
            return index != 2;
        }

        public bool TryGetUuid(nint device, byte[] buffer)
        {
            if (device == 3) return false;
            var uuid = device switch { 0 => "GPU-fixture", 1 => "GPU-fallback", _ => "" };
            Encoding.UTF8.GetBytes(uuid, buffer);
            return true;
        }

        public bool TryGetName(nint device, byte[] buffer)
        {
            if (device != 0) return false;
            Encoding.UTF8.GetBytes("Fixture NVIDIA", buffer);
            return true;
        }

        public (ulong? Used, ulong? Total) GetMemory(nint device) => (256, 1024);
        public uint? GetLoad(nint device) => 25;
        public uint GetFanCount(nint device) => 2;

        public uint? GetTemperature(nint device)
        {
            SensorQueries++;
            return Temperature;
        }

        public uint? GetFanSpeed(nint device)
        {
            SensorQueries++;
            return 48;
        }

        public uint? GetFanSpeed(nint device, uint index)
        {
            SensorQueries++;
            return 50 + index;
        }

        public double? GetPower(nint device)
        {
            SensorQueries++;
            return 44.5;
        }
    }
}
