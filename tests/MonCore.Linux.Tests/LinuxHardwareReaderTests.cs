using MonCore.Linux;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

[TestFixture]
public sealed class LinuxHardwareReaderTests
{
    [Test]
    public void CpuTemperatureUsesARecognizedPhysicalReading()
    {
        WithSysfs(root =>
        {
            Write(root, "class/hwmon/hwmon0/name", "k10temp");
            Write(root, "class/hwmon/hwmon0/temp1_label", "Tctl");
            Write(root, "class/hwmon/hwmon0/temp1_input", "92000");
            Write(root, "class/hwmon/hwmon1/name", "coretemp");
            Write(root, "class/hwmon/hwmon1/temp1_label", "Package id 0");
            Write(root, "class/hwmon/hwmon1/temp1_input", "55000");
            var reader = new LinuxHardwareReader(root);
            Assert.That(reader.CpuTemperature()?.Celsius, Is.EqualTo(55));

            Write(root, "class/hwmon/hwmon0/temp2_label", "Tdie");
            Write(root, "class/hwmon/hwmon0/temp2_input", "65500");
            Assert.That(reader.CpuTemperature()?.Celsius, Is.EqualTo(65.5));
            Write(root, "class/hwmon/hwmon0/temp2_input", "0");
            Assert.That(reader.CpuTemperature()?.Celsius, Is.EqualTo(55));
        });
    }

    [Test]
    public void AmdGpuOmitsReadingsWhenTheDeviceIsRuntimeSuspended()
    {
        if (!OperatingSystem.IsLinux()) Assert.Ignore("Linux sysfs symlink fixture.");
        WithSysfs(root =>
        {
            const string device = "class/drm/card1/device/";
            Write(root, device + "power/runtime_status", "active");
            Write(root, device + "gpu_busy_percent", "24");
            Write(root, device + "mem_info_vram_used", "1024");
            Write(root, device + "mem_info_vram_total", "4096");
            Write(root, device + "hwmon/hwmon9/name", "amdgpu");
            Write(root, device + "hwmon/hwmon9/temp1_label", "edge");
            Write(root, device + "hwmon/hwmon9/temp1_input", "48000");
            var driver = Directory.CreateDirectory(Path.Combine(root, "drivers", "amdgpu"));
            Directory.CreateSymbolicLink(Path.Combine(root, device + "driver"), driver.FullName);

            var reader = new LinuxHardwareReader(root);
            var active = reader.Gpu();
            Write(root, device + "power/runtime_status", "suspended");
            var suspended = reader.Gpu();
            Assert.Multiple(() =>
            {
                Assert.That(active?.Load, Is.EqualTo(24));
                Assert.That(active?.Used, Is.EqualTo(1024));
                Assert.That(active?.Thermal?.TemperatureCelsius, Is.EqualTo(48));
                Assert.That(suspended?.Id, Is.EqualTo(active?.Id));
                Assert.That(suspended?.Load, Is.Null);
                Assert.That(suspended?.Thermal, Is.Null);
            });
        });
    }

    private static void WithSysfs(Action<string> check)
    {
        var directory = Directory.CreateTempSubdirectory("lnxmon-hwmon-");
        try { check(directory.FullName); }
        finally { directory.Delete(recursive: true); }
    }

    private static void Write(string root, string relativePath, string value)
    {
        var path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, value);
    }
}
