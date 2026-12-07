using MonCore.Linux;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

[TestFixture]
public sealed class LinuxServiceInventoryTests
{
    [Test]
    public void ParsesPendingJobsAndReportsPartialOutput()
    {
        var result = LinuxServiceInventory.ParseJobs("17 worker.service start running\n18 default.target start waiting\nunexpected");
        Assert.Multiple(() =>
        {
            Assert.That(result.Jobs, Is.EqualTo(new LinuxServiceJob[]
            {
                new(17, "worker.service", "start", "running"),
                new(18, "default.target", "start", "waiting")
            }));
            Assert.That(result.Error, Is.Not.Null);
            Assert.That(LinuxServiceInventory.ParseJobs("").Jobs, Is.Empty);
        });
    }

    [Test]
    public void StartupUnitFilesRetainActivationTypesAndReportedEnablement()
    {
        const string json = """
            [{"unit_file":"worker.socket","state":"enabled"},
             {"unit_file":"worker.timer","state":"disabled"},
             {"unit_file":"worker.service","state":"static"}]
            """;
        var startup = LinuxServiceInventory.ParseUnitFiles(json);
        var services = LinuxServiceInventory.Merge(new LinuxServiceInventoryResult([], null), json);
        Assert.Multiple(() =>
        {
            Assert.That(startup.Error, Is.Null);
            Assert.That(startup.Units, Is.EqualTo(new LinuxStartupUnit[]
            {
                new("worker.service", "static"), new("worker.socket", "enabled"), new("worker.timer", "disabled")
            }));
            Assert.That(services.Services.Select(service => service.Unit), Is.EqualTo(new[] { "worker.service" }));
        });
    }

    [TestCase("worker.service", true)]
    [TestCase("worker@instance.service", true)]
    [TestCase("worker@.service", false)]
    [TestCase("worker*.service", false)]
    [TestCase("worker.timer", false)]
    public void AllowsOnlyExactInstantiatedServiceNames(string unit, bool allowed) =>
        Assert.That(LinuxServiceInventory.IsControllableUnit(unit), Is.EqualTo(allowed));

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

    [Test]
    public void InstalledUnitsMergeWithRuntimeStatesAndIncludeTemplates()
    {
        var live = LinuxServiceInventory.Parse("""
            [{"unit":"work.service","load":"loaded","active":"active","sub":"running","description":"Worker"}]
            """);
        const string files = """
            [{"unit_file":"work.service","state":"enabled","vendor_preset":"enabled"},
             {"unit_file":"idle.service","state":"disabled","vendor_preset":"disabled"},
             {"unit_file":"worker@.service","state":"static","vendor_preset":null}]
            """;
        var result = LinuxServiceInventory.Merge(live, files);
        Assert.Multiple(() =>
        {
            Assert.That(result.Available, Is.True);
            Assert.That(result.Warning, Is.Null);
            Assert.That(result.Services, Has.Count.EqualTo(3));
            Assert.That(result.Services.Single(service => service.Unit == "work.service").Enablement, Is.EqualTo("enabled"));
            Assert.That(result.Services.Single(service => service.Unit == "idle.service").Active, Is.EqualTo("not loaded"));
            Assert.That(result.Services.Single(service => service.Unit == "worker@.service").Enablement, Is.EqualTo("static"));
        });
    }

    [Test]
    public void MissingInstalledListPreservesLiveUnitsWithPartialStatus()
    {
        var live = LinuxServiceInventory.Parse("""
            [{"unit":"work.service","load":"loaded","active":"active","sub":"running","description":"Worker"}]
            """);
        var result = LinuxServiceInventory.Merge(live, null, "unit-file query failed");
        Assert.Multiple(() =>
        {
            Assert.That(result.Available, Is.True);
            Assert.That(result.Warning, Is.EqualTo("unit-file query failed"));
            Assert.That(result.Services, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void MissingRuntimeListPreservesInstalledUnitsWithUnknownState()
    {
        var live = new LinuxServiceInventoryResult([], "runtime query failed");
        var result = LinuxServiceInventory.Merge(live, """
            [{"unit_file":"work.service","state":"enabled","vendor_preset":null}]
            """);
        Assert.Multiple(() =>
        {
            Assert.That(result.Available, Is.True);
            Assert.That(result.Warning, Is.EqualTo("runtime query failed"));
            Assert.That(result.Services.Single().Active, Is.EqualTo("unknown"));
        });
    }
}
