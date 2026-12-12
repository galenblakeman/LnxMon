using System.Diagnostics;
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

    [TestCase(0, 10)]
    [TestCase(91, 10)]
    [TestCase(7, 0)]
    [TestCase(7, 101)]
    public void ListRejectsDaysAndGroupLimitsOutsideAllowedRanges(int days, int limit)
    {
        Assert.ThrowsAsync<ArgumentException>(() => LinuxFailureJournal.ListAsync(days, null, limit, CancellationToken.None));
    }

    [Test]
    public async Task ListProjectsDeduplicatedGroupsAndTheirVisibleNames()
    {
        var timestamp = DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds();
        var line = Crash.Replace("1796659200000000", $"{timestamp}000000")
            .Replace("1796659202000000", $"{timestamp + 2}000000").ReplaceLineEndings(" ").Trim();
        var listed = await LinuxFailureJournal.ListAsync(7, "editor", 1, CancellationToken.None,
            (_, args, _) => Task.FromResult(args.SequenceEqual(["--list-boots"])
                ? new LinuxFailureJournal.CommandResult("", null)
                : new LinuxFailureJournal.CommandResult(line, null)), () => "fixture");
        var report = JsonSerializer.SerializeToElement(listed);
        Assert.That(report.GetProperty("Status").GetString(), Is.EqualTo("ok"));
        Assert.That(report.GetProperty("MatchedEvents").GetInt32(), Is.EqualTo(1));
        Assert.That(report.GetProperty("Groups")[0].GetProperty("Application").GetString(), Is.EqualTo("editor"));
        Assert.That(report.GetProperty("Coverage").GetProperty("CoreDumpHandler").GetString(), Is.EqualTo("fixture"));
    }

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
    public void CoredumpUnitCanVerifyTheReporterAndMissingDumpTimeUsesJournalTime()
    {
        var unitReport = Crash.Replace(
            "\"_EXE\": \"/usr/lib/systemd/systemd-coredump\"",
            "\"_SYSTEMD_UNIT\": \"systemd-coredump@42.service\"")
            .Replace("\"1796659200000000\"", "\"invalid\"");
        Assert.That(LinuxFailureJournal.Parse(unitReport)?.At, Is.EqualTo(DateTimeOffset.FromUnixTimeSeconds(1796659202)));
        Assert.That(LinuxFailureJournal.Parse(unitReport.Replace("42.service", "42.socket")), Is.Null);
        Assert.That(LinuxFailureJournal.Parse(unitReport.Replace("\"11\"", "\"65\"")), Is.Null);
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

    [Test]
    public async Task ScopeKeepsDelayedCrashAndReportsSkippedRecords()
    {
        var start = DateTimeOffset.FromUnixTimeSeconds(1796659199);
        var end = start.AddSeconds(2);
        using var crash = JsonDocument.Parse(Crash);
        string[]? scanArguments = null;
        var result = await LinuxFailureJournal.ReadScopeAsync("user", start, end,
            LinuxFailureJournal.FailureKind.Crash, CancellationToken.None, (scope, arguments, _) =>
            {
                Assert.That(scope, Is.EqualTo("user"));
                if (arguments.SequenceEqual(["--list-boots"]))
                    return Task.FromResult(new LinuxFailureJournal.CommandResult(
                        "2026-12-07 00:00:00 UTC—2026-12-08 00:00:00 UTC", null));
                scanArguments = arguments;
                return Task.FromResult(new LinuxFailureJournal.CommandResult(
                    JsonSerializer.Serialize(crash.RootElement) + "\ninvalid", null));
            });

        Assert.That(scanArguments, Does.Contain("--until=2026-12-07 16:05:01.000000 UTC"));
        Assert.That(result.Events.Single().At, Is.EqualTo(start.AddSeconds(1)));
        Assert.That(result.Coverage.Status, Is.EqualTo("partial"));
        Assert.That(result.Coverage.WindowOverlapsVisibleBounds, Is.True);
        Assert.That(result.Coverage.CandidateRecords, Is.EqualTo(2));
        Assert.That(result.Coverage.SkippedRecords, Is.EqualTo(1));
    }

    [TestCase(null, null, null, "unavailable", "noVisibleJournalBounds")]
    [TestCase(null, "accessRestricted", null, "unavailable", "accessRestricted")]
    [TestCase("", null, "2026-12-07 00:00:00 UTC—2026-12-07 03:00:00 UTC", "visible", null)]
    [TestCase("", null, "2026-12-08 00:00:00 UTC—2026-12-08 03:00:00 UTC", "partial", "retentionStartsAfterWindow")]
    [TestCase("", null, "2026-12-06 00:00:00 UTC—2026-12-06 03:00:00 UTC", "partial", "visibleJournalEndsBeforeWindow")]
    [TestCase("", null, "2026-12-07 01:30:00 UTC—2026-12-07 03:00:00 UTC", "partial", "retentionStartsWithinWindow")]
    public async Task ScopeReportsCoverageFromScanAndVisibleBounds(string? scan, string? error, string? bounds,
        string status, string? reason)
    {
        var start = new DateTimeOffset(2026, 12, 7, 1, 0, 0, TimeSpan.Zero);
        var end = start.AddHours(1);
        var result = await LinuxFailureJournal.ReadScopeAsync("system", start, end,
            LinuxFailureJournal.FailureKind.Freeze, CancellationToken.None, (_, arguments, _) =>
                Task.FromResult(arguments.SequenceEqual(["--list-boots"])
                    ? new LinuxFailureJournal.CommandResult(bounds, null)
                    : new LinuxFailureJournal.CommandResult(scan, error)));

        Assert.That(result.Coverage.Status, Is.EqualTo(status));
        Assert.That(result.Coverage.Reason, Is.EqualTo(reason));
        Assert.That(result.Events, Is.Empty);
    }

    [TestCase(0, "", "fixture", null)]
    [TestCase(1, "", null, "journalReadFailed")]
    [TestCase(0, "Permission denied", "fixture", "accessRestricted")]
    [TestCase(1, "Insufficient privileges", null, "accessRestricted")]
    [TestCase(0, "not seeing messages from other users", "fixture", "accessRestricted")]
    [TestCase(1, "No journal files were found.", null, "noJournalFiles")]
    public void CommandResultsPreserveOutputOnlyWhenReadable(int code, string error, string? expected, string? reason)
    {
        var result = LinuxFailureJournal.CommandOutcome(code, "fixture", error);
        Assert.That(result.Output, Is.EqualTo(expected));
        Assert.That(result.Error, Is.EqualTo(reason));
    }

    [Test]
    public async Task CommandReaderReturnsOutputAndReportsMissingExecutable()
    {
        var result = await LinuxFailureJournal.ReadCommandAsync(Command("/usr/bin/printf", "%s", "fixture"),
            TimeSpan.FromSeconds(2), CancellationToken.None);
        Assert.That(result.Output, Is.EqualTo("fixture"));
        Assert.That(result.Error, Is.Null);

        var missing = Path.Combine(Path.GetTempPath(), $"missing-journal-command-{Guid.NewGuid():N}");
        result = await LinuxFailureJournal.ReadCommandAsync(Command(missing), TimeSpan.FromSeconds(2), CancellationToken.None);
        Assert.That(result.Output, Is.Null);
        Assert.That(result.Error, Is.EqualTo("journalctlUnavailable"));
    }

    [Test]
    public async Task CommandReaderDistinguishesTimeoutFromCallerCancellation()
    {
        var result = await LinuxFailureJournal.ReadCommandAsync(Command("/bin/sleep", "30"),
            TimeSpan.FromMilliseconds(100), CancellationToken.None);
        Assert.That(result.Error, Is.EqualTo("journalTimedOut"));

        using var cancel = new CancellationTokenSource();
        var read = LinuxFailureJournal.ReadCommandAsync(Command("/bin/sleep", "30"), TimeSpan.FromSeconds(5), cancel.Token);
        cancel.Cancel();
        Assert.CatchAsync<OperationCanceledException>(async () => await read);
    }

    [Test]
    public async Task SearchDeduplicatesAcrossScopesBeforeGroupingAndTruncation()
    {
        var start = DateTimeOffset.FromUnixTimeSeconds(1796659190);
        var end = start.AddSeconds(20);
        using var crash = JsonDocument.Parse(Crash);
        using var watchdog = JsonDocument.Parse(Watchdog);
        var crashLine = JsonSerializer.Serialize(crash.RootElement);
        var watchdogLine = JsonSerializer.Serialize(watchdog.RootElement);
        var queries = new List<string>();

        var result = await LinuxFailureJournal.ReadAsync(start, end, "editor", null, 1, CancellationToken.None,
            (scope, arguments, _) =>
            {
                if (arguments.SequenceEqual(["--list-boots"]))
                    return Task.FromResult(new LinuxFailureJournal.CommandResult(
                        "2026-12-07 00:00:00 UTC—2026-12-08 00:00:00 UTC", null));
                queries.Add(scope);
                return Task.FromResult(new LinuxFailureJournal.CommandResult(
                    scope == "system" ? crashLine : crashLine + "\n" + watchdogLine, null));
            }, () => "systemdCoredump");

        Assert.That(queries, Is.EquivalentTo(new[] { "system", "user" }));
        Assert.That(result.Status, Is.EqualTo("ok"));
        Assert.That(result.MatchedEvents, Is.EqualTo(2));
        Assert.That(result.MatchedGroups, Is.EqualTo(2));
        Assert.That(result.Groups, Has.Length.EqualTo(1));
        Assert.That(result.Truncated, Is.True);
        Assert.That(result.Scopes.Select(scope => scope.Scope), Is.EqualTo(new[] { "system", "user" }));
    }

    [TestCase("other", true, "unavailable")]
    [TestCase("systemdCoredump", true, "notObserved")]
    [TestCase("systemdCoredump", false, "unavailable")]
    public async Task EmptyCrashSearchNeedsReadableBoundsAndRetainedCoredumpEvidence(string handler, bool bounds, string status)
    {
        var start = DateTimeOffset.FromUnixTimeSeconds(1796659190);
        var result = await LinuxFailureJournal.ReadAsync(start, start.AddSeconds(20), null,
            LinuxFailureJournal.FailureKind.Crash, 10, CancellationToken.None, (_, arguments, _) =>
                Task.FromResult(new LinuxFailureJournal.CommandResult(
                    bounds && arguments.SequenceEqual(["--list-boots"])
                        ? "2026-12-07 00:00:00 UTC—2026-12-08 00:00:00 UTC" : "", null)),
            () => handler);

        Assert.That(result.Status, Is.EqualTo(status));
        Assert.That(result.MatchedEvents, Is.Zero);
        Assert.That(result.Truncated, Is.False);
    }

    [TestCase("freeze", 0, "UNIT_RESULT=watchdog")]
    [TestCase("crash", null, "MESSAGE_ID=fc2e22bc6ee647b6b90729ab34a250b1")]
    public async Task DiagnosisUsesTheSymptomFilterAndExpectedTimeWindow(string symptom, int? offset, string match)
    {
        var now = DateTimeOffset.UtcNow;
        var center = offset is { } seconds ? now.AddSeconds(seconds) : (DateTimeOffset?)null;
        var scans = new List<string[]>();
        var result = await LinuxFailureJournal.DiagnoseAsync(symptom, center, null, CancellationToken.None,
            (_, arguments, _) =>
            {
                if (arguments[0] != "--list-boots") scans.Add(arguments);
                return Task.FromResult(new LinuxFailureJournal.CommandResult("", null));
            }, () => "systemdCoredump");

        Assert.That(scans, Has.Count.EqualTo(2));
        Assert.That(scans.All(scan => scan.Contains(match)), Is.True);
        if (center is { } at)
        {
            Assert.That(result.StartUtc, Is.EqualTo(at.AddSeconds(-15)));
            Assert.That(result.EndUtc, Is.EqualTo(at.AddSeconds(15)));
        }
        else
        {
            Assert.That(result.EndUtc - result.StartUtc, Is.EqualTo(TimeSpan.FromDays(30)));
            Assert.That(result.EndUtc, Is.GreaterThanOrEqualTo(now));
        }
        Assert.ThrowsAsync<ArgumentException>(() => LinuxFailureJournal.DiagnoseAsync(
            symptom, now.AddDays(-91), null, CancellationToken.None));
        Assert.ThrowsAsync<ArgumentException>(() => LinuxFailureJournal.DiagnoseAsync(
            symptom, now.AddMinutes(1), null, CancellationToken.None));
    }

    private static ProcessStartInfo Command(string executable, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }
}
