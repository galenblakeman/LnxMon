using System.Diagnostics;
using System.Text.Json;
using MonCore.Linux;
using MonCore.Monitoring;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

public sealed class LinuxSavedIncidentReportTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private DirectoryInfo _folder = null!;
    private string _path = "";

    [SetUp]
    public void SetUp()
    {
        _folder = Directory.CreateTempSubdirectory("lnxmon-incident-report-");
        _path = Path.Combine(_folder.FullName, "report.lnxincident");
        IncidentObservation[] rows = [Row(0, 15), Row(10, 90), Row(20, 40), Row(30, 50)];
        new IncidentRecording(IncidentRecording.CurrentVersion, Stopwatch.Frequency, rows, CaptureMetric.Cpu, 2)
            .Save(_path);
    }

    [TearDown]
    public void CleanUp() => _folder.Delete(recursive: true);

    [Test]
    public void IncidentListingSortsByModificationAndReportsFilteringAndTruncation()
    {
        var automatic = Path.Combine(_folder.FullName, "Auto-fixture.lnxincident");
        File.Copy(_path, automatic);
        File.SetLastWriteTimeUtc(_path, Start.UtcDateTime);
        File.SetLastWriteTimeUtc(automatic, Start.AddHours(1).UtcDateTime);

        var listing = JsonSerializer.SerializeToElement(LinuxSavedReports.ListIncidents(_folder.FullName, 1));
        Assert.That(listing.GetProperty("Candidates").GetInt32(), Is.EqualTo(2));
        Assert.That(listing.GetProperty("Truncated").GetBoolean(), Is.True);
        Assert.That(listing.GetProperty("Incidents")[0].GetProperty("FileName").GetString(), Is.EqualTo("Auto-fixture.lnxincident"));

        var automaticOnly = JsonSerializer.SerializeToElement(LinuxSavedReports.ListIncidents(_folder.FullName, 5, automaticOnly: true));
        Assert.That(automaticOnly.GetProperty("Candidates").GetInt32(), Is.EqualTo(1));
        Assert.That(automaticOnly.GetProperty("Status").GetString(), Is.EqualTo("ok"));
        Assert.That(automaticOnly.GetProperty("Truncated").GetBoolean(), Is.False);

        var missing = JsonSerializer.SerializeToElement(LinuxSavedReports.ListIncidents(Path.Combine(_folder.FullName, "missing"), 5));
        Assert.That(missing.GetProperty("Status").GetString(), Is.EqualTo("unavailable"));
        Assert.That(missing.GetProperty("Candidates").GetInt32(), Is.Zero);
    }

    [TestCase(0, null, false, 0)]
    [TestCase(null, null, true, 1)]
    [TestCase(0, 22, true, 2)]
    public void SelectionUsesTimestampThenPeakThenIndex(int? index, int? second, bool peak, int expected)
    {
        var report = JsonSerializer.SerializeToElement(LinuxSavedReports.Incident(_path, 0, 3, 5,
            index, second is { } offset ? Start.AddSeconds(offset) : null, peak));

        Assert.That(report.GetProperty("SelectedIndex").GetInt32(), Is.EqualTo(expected));
        Assert.That(report.GetProperty("Offset").GetInt32(), Is.EqualTo(expected));
        Assert.That(report.GetProperty("NextStartIndex").GetInt32(), Is.EqualTo(expected + 1));
        Assert.That(report.GetProperty("Samples").GetArrayLength(), Is.EqualTo(1));
        Assert.That(report.GetProperty("SelectedUtc").GetDateTimeOffset(), Is.EqualTo(Start.AddSeconds(expected * 10)));
    }

    [Test]
    public void CenteredPageRetainsSavedSelectionAndReportsEndOfPage()
    {
        var page = JsonSerializer.SerializeToElement(LinuxSavedReports.Incident(_path, 0, 2, 5, centerOnSelection: true));
        Assert.That(page.GetProperty("Offset").GetInt32(), Is.EqualTo(1));
        Assert.That(page.GetProperty("SelectedIndex").GetInt32(), Is.EqualTo(2));
        Assert.That(page.GetProperty("NextStartIndex").GetInt32(), Is.EqualTo(3));
        Assert.That(page.GetProperty("Samples").GetArrayLength(), Is.EqualTo(2));

        var last = JsonSerializer.SerializeToElement(LinuxSavedReports.Incident(_path, 3, 2, 5));
        Assert.That(last.GetProperty("HasMore").GetBoolean(), Is.False);
        Assert.That(last.GetProperty("NextStartIndex").ValueKind, Is.EqualTo(JsonValueKind.Null));
    }

    [Test]
    public void InvalidSelectionsAreRejected()
    {
        Assert.Throws<ArgumentException>(() => LinuxSavedReports.Incident(_path, 0, 2, 5, selectedIndex: -1));
        Assert.Throws<ArgumentException>(() => LinuxSavedReports.Incident(_path, 0, 2, 5, selectedIndex: 4));
        Assert.Throws<ArgumentException>(() => LinuxSavedReports.Incident(_path, 0, 2, 5, at: Start.AddSeconds(23)));
    }

    [TestCase(CaptureMetric.Cpu, null, true)]
    [TestCase(CaptureMetric.Memory, null, false)]
    [TestCase(CaptureMetric.Memory, CaptureMetric.Cpu, true)]
    public void ComparisonUsesSharedMetricOrExplicitOverride(CaptureMetric otherMetric, CaptureMetric? requested, bool comparable)
    {
        var otherPath = Path.Combine(_folder.FullName, "other.lnxincident");
        new IncidentRecording(IncidentRecording.CurrentVersion, Stopwatch.Frequency, [Row(0, 60), Row(10, 70)],
            otherMetric, 0).Save(otherPath);

        var comparison = JsonSerializer.SerializeToElement(LinuxSavedReports.CompareIncidents(_path, otherPath, requested));
        Assert.That(comparison.GetProperty("Delta").GetProperty("PeakCpuPercentagePoints").GetDouble(), Is.EqualTo(-20));
        if (comparable)
        {
            Assert.That(comparison.GetProperty("Metric").GetString(), Is.EqualTo("Cpu"));
            Assert.That(comparison.GetProperty("PeakChange").GetDouble(), Is.EqualTo(-20));
            Assert.That(comparison.GetProperty("FirstMetric").GetProperty("ObservedCount").GetInt32(), Is.EqualTo(4));
            Assert.That(comparison.GetProperty("SecondMetric").GetProperty("ObservedCount").GetInt32(), Is.EqualTo(2));
        }
        else
        {
            Assert.That(comparison.GetProperty("Metric").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(comparison.GetProperty("PeakChange").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(comparison.GetProperty("AverageChange").ValueKind, Is.EqualTo(JsonValueKind.Null));
        }
    }

    private static IncidentObservation Row(int second, double cpu) =>
        new(new MonitorSample(Start.AddSeconds(second), cpu, [], 0, MonotonicTimestamp: (second + 1) * Stopwatch.Frequency)
            { IntervalSeconds = 1 }, null, [], [], []);
}
