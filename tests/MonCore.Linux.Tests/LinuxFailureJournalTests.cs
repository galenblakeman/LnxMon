using System.Text.Json;
using MonCore.Linux;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

[TestFixture]
public sealed class LinuxFailureJournalTests
{
    private const string Crash = """
        {
          "__CURSOR": "dump-1", "__REALTIME_TIMESTAMP": "1796659202000000",
          "MESSAGE_ID": "fc2e22bc6ee647b6b90729ab34a250b1", "_EXE": "/usr/lib/systemd/systemd-coredump",
          "COREDUMP_EXE": "/opt/app/editor", "COREDUMP_COMM": "editor",
          "COREDUMP_SIGNAL": "11", "COREDUMP_TIMESTAMP": "1796659200000000",
          "COREDUMP_USER_UNIT": "editor.service", "MESSAGE": "sensitive dump text"
        }
        """;

    private const string Watchdog = """
        {
          "__CURSOR": "watchdog-1", "__REALTIME_TIMESTAMP": "1796659203000000",
          "MESSAGE_ID": "d9b373ed55a64feb8242e02dbe79a49c", "_EXE": "/usr/lib/systemd/systemd",
          "USER_UNIT": "editor.service", "UNIT_RESULT": "watchdog"
        }
        """;

    [Test]
    public void CrashGroupsByExecutableAndSignalWithSafeLabels()
    {
        var crash = LinuxFailureJournal.Parse(Crash)!;
        var repeated = LinuxFailureJournal.Parse(Crash.Replace("dump-1", "dump-2"))!;
        var anotherBinary = LinuxFailureJournal.Parse(Crash.Replace("/opt/app/editor", "/usr/bin/editor"))!;
        var anotherSignal = LinuxFailureJournal.Parse(Crash.Replace("\"11\"", "\"6\""))!;
        var groups = LinuxFailureJournal.Group([crash, repeated, anotherBinary, anotherSignal], "EDITOR");

        Assert.Multiple(() =>
        {
            Assert.That(groups, Has.Length.EqualTo(3));
            Assert.That(groups[0].Count, Is.EqualTo(2));
            Assert.That(groups[0].Application, Is.EqualTo("editor"));
            Assert.That(groups[0].Unit, Is.EqualTo("editor.service"));
            Assert.That(groups[0].Signal, Is.EqualTo(11));
            Assert.That(groups[0].LastUtc, Is.EqualTo(DateTimeOffset.FromUnixTimeSeconds(1796659200)));
            Assert.That(JsonSerializer.Serialize(groups), Does.Not.Contain("/opt/app").And.Not.Contain("sensitive dump text"));
        });
    }

    [Test]
    public void FreezeRequiresStructuredWatchdogEvidenceFromSystemd()
    {
        var watchdog = LinuxFailureJournal.Parse(Watchdog);
        Assert.Multiple(() =>
        {
            Assert.That(watchdog?.Kind, Is.EqualTo("freeze"));
            Assert.That(watchdog?.Unit, Is.EqualTo("editor.service"));
            Assert.That(LinuxFailureJournal.Parse(Watchdog.Replace("\"watchdog\"", "\"timeout\"")), Is.Null);
            Assert.That(LinuxFailureJournal.Parse(Watchdog.Replace("/usr/lib/systemd/systemd", "/usr/bin/logger")), Is.Null);
            Assert.That(LinuxFailureJournal.Parse(Crash.Replace("/usr/lib/systemd/systemd-coredump", "/usr/bin/logger")), Is.Null);
            Assert.That(LinuxFailureJournal.Parse("[]"), Is.Null);
            Assert.That(LinuxFailureJournal.Parse("{broken json"), Is.Null);
        });
    }

    [Test]
    public void VisibleBoundsAndRedactionKeepCoverageWithoutLabels()
    {
        var (oldest, newest) = LinuxFailureJournal.VisibleBounds("""
            -1 boot1 Thu 2026-12-10 12:00:00 UTC—Thu 2026-12-10 13:00:00 UTC
             0 boot2 Thu 2026-12-10 14:00:00 UTC Thu 2026-12-10 15:00:00 UTC
            """);
        Assert.That(oldest, Is.EqualTo(new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero)));
        Assert.That(newest, Is.EqualTo(new DateTimeOffset(2026, 12, 10, 15, 0, 0, TimeSpan.Zero)));
        Assert.That(LinuxFailureJournal.VisibleBounds("No journal files were found."), Is.EqualTo(((DateTimeOffset?)null, (DateTimeOffset?)null)));

        var groups = LinuxFailureJournal.Group([LinuxFailureJournal.Parse(Crash)!], null);
        var report = new LinuxFailureJournal.FailureSearch("ok", oldest!.Value, newest!.Value, 1, 1, false,
            groups, [new("system", "partial", "accessRestricted", oldest, newest, true, false, 1, 0)], "other");
        var redacted = JsonSerializer.Serialize(LinuxFailureJournal.Project(report, includeNames: false));
        Assert.That(redacted, Does.Not.Contain("editor").And.Contain("accessRestricted").And.Contain("\"Signal\":11"));
    }
}
