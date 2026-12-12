using System.Text.Json;
using MonCore.Linux;
using MonCore.Monitoring;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

public sealed class LinuxHeadlessRecordingTests
{
    [Test]
    public void CsvExportUsesBothFormatsAndLeavesExistingFilesIntact()
    {
        var folder = Directory.CreateTempSubdirectory("lnxmon-export-test-");
        try
        {
            var incident = Path.Combine(folder.FullName, "fixture.lnxincident");
            var process = new ProcessUsage(42, 100, "fixture-worker", 10);
            var frame = new MonitorSample(DateTimeOffset.UnixEpoch.AddSeconds(1), 20, [process], 0, MonotonicTimestamp: 10)
                { IntervalSeconds = 1 };
            new IncidentRecording(IncidentRecording.CurrentVersion, TimeSpan.TicksPerSecond,
                [new(frame, null, [process], [], [])], CaptureMetric.Cpu, 0).Save(incident);
            var resources = Path.Combine(folder.FullName, "resources.csv");
            var processes = Path.Combine(folder.FullName, "processes.csv");

            var report = JsonSerializer.SerializeToElement(LinuxHeadlessRecording.ExportCsv(incident, resources, "resources"));
            Assert.That(report.GetProperty("Observations").GetInt32(), Is.EqualTo(1));
            Assert.That(report.GetProperty("FileName").GetString(), Is.EqualTo("resources.csv"));
            Assert.That(File.ReadLines(resources).First(), Does.Contain("cpu_percent"));
            LinuxHeadlessRecording.ExportCsv(incident, processes, "processes");
            Assert.That(File.ReadAllText(processes), Does.Contain("fixture-worker"));

            var previous = File.ReadAllBytes(resources);
            Assert.Throws<IOException>(() => LinuxHeadlessRecording.ExportCsv(incident, resources, "resources"));
            Assert.Throws<ArgumentException>(() => LinuxHeadlessRecording.ExportCsv(incident, Path.ChangeExtension(processes, ".txt"), "processes"));
            Assert.Throws<DirectoryNotFoundException>(() => LinuxHeadlessRecording.ExportCsv(incident,
                Path.Combine(folder.FullName, "missing", "output.csv"), "processes"));
            Assert.Throws<ArgumentException>(() => LinuxHeadlessRecording.ExportCsv(incident,
                Path.Combine(folder.FullName, "unsupported.csv"), "invalid"));
            Assert.That(File.ReadAllBytes(resources), Is.EqualTo(previous));
            Assert.That(folder.GetFiles().Select(file => file.Name),
                Is.EquivalentTo(new[] { "fixture.lnxincident", "resources.csv", "processes.csv" }));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Test]
    public async Task RecordWritesBaselineAndIntervalAndRefusesToReplaceTheIncident()
    {
        var folder = Directory.CreateTempSubdirectory("lnxmon-headless-");
        try
        {
            var path = Path.Combine(folder.FullName, "record.lnxincident");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var report = JsonSerializer.SerializeToElement(await LinuxHeadlessRecording.RecordAsync(path, 1, deadline.Token));
            var recording = IncidentRecording.Load(path);
            Assert.That(recording.Observations, Has.Length.EqualTo(2));
            Assert.That(recording.Metric, Is.EqualTo(CaptureMetric.Cpu));
            Assert.That(recording.SelectedIndex, Is.EqualTo(report.GetProperty("SelectedIndex").GetInt32()));
            Assert.That(report.GetProperty("Observations").GetInt32(), Is.EqualTo(2));
            Assert.That(report.GetProperty("FileName").GetString(), Is.EqualTo("record.lnxincident"));
            Assert.ThrowsAsync<IOException>(() => LinuxHeadlessRecording.RecordAsync(path, 1, deadline.Token));
            Assert.That(IncidentRecording.Load(path).Observations, Has.Length.EqualTo(2));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Test]
    public void InvalidOrCancelledRecordingDoesNotCreateOutput()
    {
        var folder = Directory.CreateTempSubdirectory("lnxmon-headless-invalid-");
        try
        {
            var path = Path.Combine(folder.FullName, "invalid.lnxincident");
            Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => LinuxHeadlessRecording.RecordAsync(path, 0, CancellationToken.None));
            Assert.CatchAsync<OperationCanceledException>(() => LinuxHeadlessRecording.RecordAsync(path, 1, new CancellationToken(true)));
            Assert.ThrowsAsync<DirectoryNotFoundException>(() => LinuxHeadlessRecording.RecordAsync(
                Path.Combine(folder.FullName, "missing", "out.lnxincident"), 1, CancellationToken.None));
            Assert.That(folder.GetFiles(), Is.Empty);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
