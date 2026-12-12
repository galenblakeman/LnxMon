using System.Diagnostics;
using System.Text.Json;
using MonCore.Linux;
using MonCore.Monitoring;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

public sealed class LinuxDiagnosisTests
{
    [TestCase(null, 2, 70)]
    [TestCase(31, 1, 95)]
    public async Task IncidentDiagnosisUsesTheSelectedOrExplicitWindow(int? second, int count, int peak)
    {
        var folder = Directory.CreateTempSubdirectory("lnxmon-diagnosis-");
        try
        {
            var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
            var path = Path.Combine(folder.FullName, "report.lnxincident");
            Save(path, [Sample(start, 20), Sample(start.AddSeconds(15), 70), Sample(start.AddSeconds(31), 95)], 0);
            var report = JsonSerializer.SerializeToElement(await LinuxDiagnosis.SlowdownAsync(
                second is { } offset ? start.AddSeconds(offset) : null, path, false, CancellationToken.None));

            Assert.That(report.GetProperty("Source").GetString(), Is.EqualTo("incident"));
            var detail = report.GetProperty("Detail");
            Assert.That(detail.GetProperty("Observations").GetInt32(), Is.EqualTo(count));
            Assert.That(detail.GetProperty("Metrics")[0].GetProperty("Peak").GetDouble(), Is.EqualTo(peak));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Test]
    [NonParallelizable]
    public async Task TimestampDiagnosisSeparatesSavedCaptureAndSessionContext()
    {
        var folder = Directory.CreateTempSubdirectory("lnxmon-diagnosis-state-");
        var oldStateHome = Environment.GetEnvironmentVariable("XDG_STATE_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_STATE_HOME", folder.FullName);
            var state = folder.CreateSubdirectory("lnxmon");
            var captures = state.CreateSubdirectory("captures");
            var center = DateTimeOffset.UtcNow;
            var path = Path.Combine(captures.FullName, "Auto-fixture.lnxincident");
            Save(path, [Sample(center.AddSeconds(-1), 80), Sample(center.AddSeconds(30), 100)], 0);

            var report = JsonSerializer.SerializeToElement(await LinuxDiagnosis.SlowdownAsync(center, null,
                false, CancellationToken.None, captures.FullName, [Sample(center, 50)]));
            Assert.That(report.GetProperty("Source").GetString(), Is.EqualTo("desktopHistory"));
            Assert.That(report.GetProperty("Detail").GetProperty("Observations").GetInt32(), Is.Zero);
            Assert.That(report.GetProperty("CaptureContext").GetProperty("Observations").GetInt32(), Is.EqualTo(1));
            Assert.That(report.GetProperty("CaptureContext").GetProperty("Metrics")[0].GetProperty("Peak").GetDouble(),
                Is.EqualTo(80));
            Assert.That(report.GetProperty("SessionContext").GetProperty("Metrics")[0].GetProperty("Peak").GetDouble(),
                Is.EqualTo(50));
            Assert.That(report.TryGetProperty("MinuteContext", out _), Is.True);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_STATE_HOME", oldStateHome);
            folder.Delete(recursive: true);
        }
    }

    [Test]
    public void InvalidDiagnosisInputsFailBeforeReadingAnyEvidence()
    {
        Assert.ThrowsAsync<ArgumentException>(() =>
            LinuxDiagnosis.SlowdownAsync(null, null, false, CancellationToken.None, Path.GetTempPath()));
        Assert.ThrowsAsync<ArgumentException>(() =>
            LinuxDiagnosis.SlowdownAsync(DateTimeOffset.UnixEpoch, null, false, CancellationToken.None));
    }

    [Test]
    public async Task PortableFailureDiagnosisIncludesResourcesButHasNoJournalCoverage()
    {
        var folder = Directory.CreateTempSubdirectory("lnxmon-portable-failure-");
        try
        {
            var time = DateTimeOffset.UtcNow;
            var path = Path.Combine(folder.FullName, "fixture.lnxincident");
            Save(path, [Sample(time, 66)], 0);

            var report = JsonSerializer.SerializeToElement(await LinuxDiagnosis.FailureAsync(
                "crash", null, path, null, false, CancellationToken.None));
            Assert.That(report.GetProperty("Status").GetString(), Is.EqualTo("unavailable"));
            Assert.That(report.GetProperty("Finding").GetString(), Is.EqualTo("undetermined"));
            Assert.That(report.GetProperty("JournalCoverage").GetProperty("Reason").GetString(),
                Is.EqualTo("incidentHasNoJournalEvidence"));
            Assert.That(report.GetProperty("ResourceContext").GetProperty("Detail").GetProperty("Observations").GetInt32(),
                Is.EqualTo(1));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [TestCase("freeze", "watchdogTimeoutObserved")]
    [TestCase("crash", "coredumpRecorded")]
    public async Task JournalFindingSurvivesUnavailableResourceContext(string symptom, string finding)
    {
        var time = DateTimeOffset.UtcNow;
        var evidence = new LinuxFailureJournal.FailureSearch("ok", time.AddMinutes(-5), time, 1, 1, false,
            [new(symptom, "fixture", "private application", "private.service", null, 1, time, time)], [], "fixture");
        DateTimeOffset? requestedContext = null;
        var report = JsonSerializer.SerializeToElement(await LinuxDiagnosis.DescribeJournalFailureAsync(
            symptom, null, false, CancellationToken.None, null, captureTime =>
            {
                requestedContext = captureTime;
                throw new IOException("fixture state unreadable");
            }, evidence));

        Assert.That(requestedContext, Is.EqualTo(time));
        Assert.That(report.GetProperty("Finding").GetString(), Is.EqualTo(finding));
        Assert.That(report.GetProperty("ResourceContext").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(report.GetProperty("ResourceContextError").GetString(), Is.EqualTo("savedResourceEvidenceUnavailable"));
        var group = report.GetProperty("Journal").GetProperty("Groups")[0];
        Assert.That(group.GetProperty("Application").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(group.GetProperty("Unit").ValueKind, Is.EqualTo(JsonValueKind.Null));
    }

    [Test]
    public async Task JournalWithoutGroupsOrTimestampDoesNotReadResourceHistory()
    {
        var time = DateTimeOffset.UtcNow;
        var evidence = new LinuxFailureJournal.FailureSearch(
            "notObserved", time.AddMinutes(-5), time, 0, 0, false, [], [], "fixture");
        var report = JsonSerializer.SerializeToElement(await LinuxDiagnosis.DescribeJournalFailureAsync(
            "freeze", null, false, CancellationToken.None, null,
            _ => throw new InvalidOperationException("Should not request a resource window"), evidence));

        Assert.That(report.GetProperty("Finding").GetString(), Is.EqualTo("undetermined"));
        Assert.That(report.GetProperty("ResourceContextError").ValueKind, Is.EqualTo(JsonValueKind.Null));
    }

    private static MonitorSample Sample(DateTimeOffset time, double cpu) =>
        new(time, cpu, [], 0, MonotonicTimestamp: Stopwatch.GetTimestamp()) { IntervalSeconds = 1 };

    private static void Save(string path, IEnumerable<MonitorSample> samples, int selection)
    {
        var rows = samples.Select(sample => new IncidentObservation(sample, null, [], [], [])).ToArray();
        new IncidentRecording(IncidentRecording.CurrentVersion, Stopwatch.Frequency, rows, CaptureMetric.Cpu, selection)
            .Save(path);
    }
}
