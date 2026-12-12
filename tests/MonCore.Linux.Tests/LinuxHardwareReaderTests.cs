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
            using var reader = new LinuxHardwareReader(root);
            Assert.That(reader.CpuTemperature()?.Celsius, Is.EqualTo(92));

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
            Write(root, device + "hwmon/hwmon9/freq1_label", "sclk");
            Write(root, device + "hwmon/hwmon9/freq1_input", "400000000");
            var driver = Directory.CreateDirectory(Path.Combine(root, "drivers", "amdgpu"));
            Directory.CreateSymbolicLink(Path.Combine(root, device + "driver"), driver.FullName);

            using var reader = new LinuxHardwareReader(root);
            Write(root, device + "hwmon/hwmon9/fan1_input", "700");
            Write(root, device + "hwmon/hwmon9/fan2_input", "900");
            Write(root, device + "hwmon/hwmon9/power1_input", "77500000");
            Write(root, device + "mem_info_gtt_used", "512");
            var active = reader.Gpu();
            Write(root, device + "hwmon/hwmon9/power1_average", "66250000");
            var chosen = reader.Gpu(selectedFan: active!.FanChannels[0].Id);
            var sensorsOff = reader.Gpu(sensors: false, selectedFan: active.FanChannels[0].Id);
            Write(root, device + "power/runtime_status", "suspended");
            var suspended = reader.Gpu();
            Assert.Multiple(() =>
            {
                Assert.That(active?.Load, Is.EqualTo(24));
                Assert.That(active?.Used, Is.EqualTo(1024));
                Assert.That(active?.SharedUsed, Is.EqualTo(512));
                Assert.That(active?.Watts, Is.EqualTo(77.5));
                Assert.That(chosen?.Watts, Is.EqualTo(66.25));
                Assert.That(active?.Thermal?.TemperatureCelsius, Is.EqualTo(48));
                Assert.That(active?.ClockMhz, Is.EqualTo(400));
                Assert.That(active?.FanRpm, Is.EqualTo(900));
                Assert.That(chosen?.FanRpm, Is.EqualTo(700));
                Assert.That(sensorsOff?.Load, Is.EqualTo(24));
                Assert.That(sensorsOff?.Thermal, Is.Null);
                Assert.That(sensorsOff?.ClockMhz, Is.Null);
                Assert.That(sensorsOff?.FanRpm, Is.Null);
                Assert.That(sensorsOff?.Watts, Is.Null);
                Assert.That(sensorsOff?.FanChannels, Has.Count.EqualTo(2));
                Assert.That(suspended?.Id, Is.EqualTo(active?.Id));
                Assert.That(suspended?.Load, Is.Null);
                Assert.That(suspended?.Thermal, Is.Null);
                Assert.That(suspended?.ClockMhz, Is.Null);
            });
        });
    }

    [Test]
    public void DiskTemperaturesFollowTheSelectedDevicesAndRefreshAtTheDiskCadence()
    {
        if (!OperatingSystem.IsLinux()) Assert.Ignore("Linux sysfs symlink fixture.");
        WithSysfs(root =>
        {
            const string nvme = "devices/pci/nvme/nvme0";
            const string sata = "devices/pci/ata/host/target/0:0:0:0";
            Link(root, "class/block/nvme0n1", nvme + "/nvme0n1");
            Link(root, "class/block/sda", sata + "/block/sda");
            Link(root, sata + "/block/sda/device", sata);
            Link(root, "class/hwmon/hwmon2", sata + "/hwmon/hwmon2");
            Link(root, "class/hwmon/hwmon4", nvme + "/hwmon/hwmon4");
            Link(root, sata + "/hwmon/hwmon2/device", sata);
            Link(root, nvme + "/hwmon/hwmon4/device", nvme);
            Write(root, sata + "/hwmon/hwmon2/name", "drivetemp");
            Write(root, sata + "/hwmon/hwmon2/temp1_input", "41000");
            Write(root, nvme + "/hwmon/hwmon4/name", "nvme");
            Write(root, nvme + "/hwmon/hwmon4/temp1_input", "55500");
            long now = 100;
            var reader = new LinuxDiskTemperatures(root, () => now);

            Assert.That(reader.Read("nvme0n1", "sda"), Is.EqualTo((55.5, 41d)));
            Write(root, nvme + "/hwmon/hwmon4/temp1_input", "60000");
            Assert.That(reader.Read("sda", "nvme0n1"), Is.EqualTo((41d, 55.5)));

            now += 60_000;
            Write(root, sata + "/power/runtime_status", "suspended");
            Assert.That(reader.Read("nvme0n1", "sda"), Is.EqualTo(((double?)60, (double?)null)));
            now += 60_000;
            Write(root, nvme + "/hwmon/hwmon4/temp1_input", "150001");
            Assert.That(reader.Read("nvme0n1", "sda"), Is.EqualTo(((double?)null, (double?)null)));
            now += 60_000;
            Write(root, nvme + "/hwmon/hwmon4/temp1_input", "0");
            Assert.That(reader.Read("nvme0n1", "sda"), Is.EqualTo(((double?)null, (double?)null)));
            Assert.That(reader.Read("vda", null), Is.EqualTo(((double?)null, (double?)null)));
        });
    }

    [Test]
    public void CpuFanUsesTheSelectedChannelAndSkipsSamplingWhenDisabled()
    {
        WithSysfs(root =>
        {
            const string path = "class/hwmon/hwmon0/";
            Write(root, path + "name", "testboard");
            Write(root, path + "fan1_label", "CPU Fan");
            Write(root, path + "fan1_input", "1250");
            Write(root, path + "fan2_label", "Chassis Fan");
            Write(root, path + "fan2_input", "900");
            using var reader = new LinuxHardwareReader(root);

            var automatic = reader.CpuFan(null, sample: true);
            var chassis = automatic.Channels.Single(fan => fan.Name.Contains("Chassis", StringComparison.Ordinal));
            Assert.That(automatic.Rpm, Is.EqualTo(1250));
            Assert.That(reader.CpuFan(chassis.Id, sample: true).Rpm, Is.EqualTo(900));
            Assert.That(reader.CpuFan("missing-id", sample: true).Rpm, Is.Null);
            var disabled = reader.CpuFan(chassis.Id, sample: false);
            Assert.That(disabled.Rpm, Is.Null);
            Assert.That(disabled.Channels, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public void CpuFrequencyUsesOnlinePolicyWeightsAndFallsBackToProcfs()
    {
        WithSysfs(root =>
        {
            const string policy = "devices/system/cpu/cpufreq/";
            Write(root, policy + "policy0/affected_cpus", "0 1 2");
            Write(root, policy + "policy0/cpuinfo_cur_freq", "4000000");
            Write(root, policy + "policy0/scaling_cur_freq", "2000000");
            Write(root, policy + "policy3/affected_cpus", "3");
            Write(root, policy + "policy3/scaling_cur_freq", "2000000");
            Write(root, "cpuinfo", "cpu MHz : 2150.0\ncpu MHz : 1850.0\ncpu MHz : invalid\n");

            Assert.That(LinuxCpuFrequency.Read(root, root)?.Gigahertz, Is.EqualTo(3.5));
            Directory.Delete(Path.Combine(root, policy), recursive: true);
            Assert.That(LinuxCpuFrequency.Read(root, root)?.Gigahertz, Is.EqualTo(2));
            File.Delete(Path.Combine(root, "cpuinfo"));
            Assert.That(LinuxCpuFrequency.Read(root, root), Is.Null);
        });
    }

    [Test]
    public void GpuSelectionUsesItsHardwareIdentityAndDoesNotFallBackWhenDisconnected()
    {
        if (!OperatingSystem.IsLinux()) Assert.Ignore("Linux sysfs symlink fixture.");
        WithSysfs(root =>
        {
            const string first = "devices/pci/0000:01:00.0";
            const string second = "devices/pci/0000:02:00.0";
            Link(root, "class/drm/card0/device", first);
            Link(root, "class/drm/card1/device", second);
            Link(root, first + "/driver", "drivers/amdgpu");
            Link(root, second + "/driver", "drivers/amdgpu");
            Write(root, first + "/gpu_busy_percent", "20");
            Write(root, second + "/gpu_busy_percent", "65");
            using var reader = new LinuxHardwareReader(root);

            Assert.That(reader.Gpu()?.Load, Is.EqualTo(20));
            Assert.That(reader.Gpu(selectedDevice: "0000:02:00.0")?.Load, Is.EqualTo(65));
            Assert.That(reader.GpuDevices.Select(device => device.Id), Is.EqualTo(new[] { "0000:01:00.0", "0000:02:00.0" }));

            Directory.Delete(Path.Combine(root, "class/drm/card1/device"));
            Assert.That(reader.Gpu(selectedDevice: "0000:02:00.0"), Is.Null);
            Assert.That(reader.GpuDevices, Has.Count.EqualTo(1));

            Link(root, "class/drm/card4/device", second);
            Assert.That(reader.Gpu(selectedDevice: "0000:02:00.0")?.Load, Is.EqualTo(65));
        });
    }

    private static void Link(string root, string relativePath, string target)
    {
        var path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Directory.CreateDirectory(Path.Combine(root, target));
        Directory.CreateSymbolicLink(path, Path.Combine(root, target));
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
