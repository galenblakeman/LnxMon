using MonCore.Linux;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

[TestFixture]
public sealed class LinuxServiceInventoryTests
{
    [Test]
    public void ParsesSystemd249ServiceRowsAndPrioritizesFailures()
    {
        const string json = """
            [
              {"unit":"idle.service","load":"loaded","active":"inactive","sub":"dead","description":"Idle"},
              {"unit":"work.service","load":"loaded","active":"active","sub":"running","description":"Work"},
              {"unit":"bad.service","load":"loaded","active":"failed","sub":"failed","description":"Failed service"},
              {"unit":"timer.timer","load":"loaded","active":"active","sub":"waiting","description":"Timer"}
            ]
            """;
        var result = LinuxServiceInventory.Parse(json);
        Assert.Multiple(() =>
        {
            Assert.That(result.Available, Is.True);
            Assert.That(result.Services.Select(service => service.Unit), Is.EqualTo(new[]
                { "bad.service", "work.service", "idle.service" }));
            Assert.That(result.Services[1].Sub, Is.EqualTo("running"));
        });
    }

    [Test]
    public void InvalidResponseIsReportedUnavailable()
    {
        Assert.Multiple(() =>
        {
            Assert.That(LinuxServiceInventory.Parse("not json").Available, Is.False);
            Assert.That(LinuxServiceInventory.Parse("{}").Available, Is.False);
        });
    }
}
