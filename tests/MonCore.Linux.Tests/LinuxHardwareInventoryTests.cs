using MonCore.Linux;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

public sealed class LinuxHardwareInventoryTests
{
    [Test]
    public void CpuInfoUsesTheFirstNonemptyModelOrHardwareField()
    {
        var folder = Directory.CreateTempSubdirectory("lnxmon-cpuinfo-");
        try
        {
            var path = Path.Combine(folder.FullName, "cpuinfo");
            Assert.That(LinuxHardwareInventory.ReadProcessorModel(path), Is.Null);
            File.WriteAllText(path, "invalid\nmodel: unused\nmodel name :    \n Hardware : Fixture ARM\nmodel name: second");
            Assert.That(LinuxHardwareInventory.ReadProcessorModel(path), Is.EqualTo("Fixture ARM"));
            File.WriteAllText(path, "processor: 0\nmodel name : Fixture x86\nHardware: second");
            Assert.That(LinuxHardwareInventory.ReadProcessorModel(path), Is.EqualTo("Fixture x86"));
            File.WriteAllText(path, "processor: 0\nHardware:  ");
            Assert.That(LinuxHardwareInventory.ReadProcessorModel(path), Is.Null);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
