using MonCore.Monitoring;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

[TestFixture]
public sealed class LinuxProcessPresentationTests
{
    [Test]
    public void IndividualPinDoesNotFollowReusedPid()
    {
        var original = Process(42, 1, "/usr/bin/worker");
        var replacement = Process(42, 2, "/usr/bin/worker");
        var pins = new ProcessPins(ProcessIdentityPolicy.ExactPaths);
        pins.Toggle(original, grouped: false);
        var selection = new ProcessSelection(ProcessIdentityPolicy.ExactPaths);
        selection.Select(original, grouped: false);

        var resolved = pins.Resolve(Sample(replacement), [replacement], grouped: false, historical: false);

        Assert.Multiple(() =>
        {
            Assert.That(resolved, Has.Length.EqualTo(1));
            Assert.That(resolved[0].State, Is.EqualTo(PinnedProcessState.Exited));
            Assert.That(resolved[0].Usage.Identity, Is.EqualTo(original.Identity));
            Assert.That(pins.Contains(replacement, grouped: false), Is.False);
            Assert.That(selection.Contains(replacement, grouped: false), Is.False);
            Assert.That(pins.RetentionSnapshot()!(replacement), Is.False);
        });
    }

    [Test]
    public void GroupPinFollowsExactExecutablePathOnly()
    {
        var original = Process(42, 1, "/usr/bin/Worker");
        var samePath = Process(43, 2, "/usr/bin/Worker");
        var differentCase = Process(44, 3, "/usr/bin/worker");
        var pins = new ProcessPins(ProcessIdentityPolicy.ExactPaths);
        pins.Toggle(original, grouped: true);

        var resolved = pins.Resolve(Sample(samePath), [samePath], grouped: true, historical: false);

        Assert.Multiple(() =>
        {
            Assert.That(resolved.Single().State, Is.EqualTo(PinnedProcessState.Present));
            Assert.That(resolved.Single().Usage.Identity, Is.EqualTo(samePath.Identity));
            Assert.That(pins.Contains(differentCase, grouped: true), Is.False);
            Assert.That(pins.RetentionSnapshot()!(samePath), Is.True);
            Assert.That(pins.RetentionSnapshot()!(differentCase), Is.False);
        });
    }

    private static ProcessUsage Process(int pid, long start, string path) =>
        new(pid, start, "worker", 1) { LifetimeDomain = ProcessLifetimeDomain.UnixMicroseconds, ImagePath = path };

    private static MonitorSample Sample(params ProcessUsage[] processes) =>
        new(DateTimeOffset.UtcNow, 1, processes, 0) { IndependentProcessReadings = true };
}
