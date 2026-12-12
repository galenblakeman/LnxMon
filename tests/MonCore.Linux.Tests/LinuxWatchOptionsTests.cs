using MonCore.Linux;
using MonCore.Monitoring;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

public sealed class LinuxWatchOptionsTests
{
    [TestCase("CPU", CaptureMetric.Cpu)]
    [TestCase("Primary-Disk", CaptureMetric.PrimaryDisk)]
    [TestCase("primarydisk", CaptureMetric.PrimaryDisk)]
    [TestCase("secondary-disk", CaptureMetric.SecondaryDisk)]
    [TestCase("secondarydisk", CaptureMetric.SecondaryDisk)]
    public void UntargetedMetricAliasesAreCaseInsensitive(string name, CaptureMetric expected)
    {
        Assert.That(LinuxWatchOptions.ParseMetric(name), Is.EqualTo(expected));
    }

    [Test]
    public void ServiceWatchAcceptsUserScopeAndTrimsTheTarget()
    {
        var options = LinuxWatchOptions.Create(Path.GetTempPath(), "ServiceCPU", 1, 1, 30, 1,
            " example@instance.service ", user: true);

        Assert.That(options.Metric, Is.EqualTo(CaptureMetric.ServiceCpu));
        Assert.That(options.Target, Is.EqualTo("example@instance.service"));
        Assert.That(options.User, Is.True);
    }

    [TestCase("servicecpu", "example@.service", true)]
    [TestCase("applicationcpu", "example", true)]
    [TestCase("applicationcpu", null, false)]
    [TestCase("cpu", "", false)]
    public void InvalidTargetOrScopeIsRejected(string metric, string? target, bool user)
    {
        Assert.Throws<ArgumentException>(() =>
            LinuxWatchOptions.Create(Path.GetTempPath(), metric, 1, 1, 30, 1, target, user));
    }

    [Test]
    public void UntargetedParserRejectsWatchOnlyMetrics()
    {
        Assert.Throws<ArgumentException>(() => LinuxWatchOptions.ParseMetric("servicecpu"));
    }

    [TestCase(0, 1, 30, 1)]
    [TestCase(double.NaN, 1, 30, 1)]
    [TestCase(1, 2, 1, 1)]
    [TestCase(1, 1, 3601, 1)]
    [TestCase(1, 1, 30, 21)]
    public void InvalidLimitsAreRejected(double threshold, int hold, int seconds, int count)
    {
        Assert.Throws<ArgumentException>(() =>
            LinuxWatchOptions.Create(Path.GetTempPath(), "cpu", threshold, hold, seconds, count));
    }
}
