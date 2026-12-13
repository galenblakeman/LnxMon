using System.Diagnostics;
using System.Text.Json;
using MonCore.Monitoring;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

[NonParallelizable]
[Platform(Include = "Linux")]
public sealed class CliCommandTests
{
    [TestCase("--help", 0, "Usage: lnxmon-cli")]
    [TestCase("--version", 0, ".")]
    [TestCase("watch", 2, "Watch requires an interactive ANSI terminal.")]
    [TestCase("unknown", 2, "Unknown command")]
    [TestCase("devices --top 1", 2, "Unknown option")]
    [TestCase("processes --top --group", 2, "Missing value")]
    [TestCase("processes --top 2 --top 3", 2, "Duplicate option")]
    [TestCase("processes --top 1001", 2, "--top must be an integer")]
    [TestCase("devices --format xml", 2, "--format must be table, json or csv")]
    [TestCase("traffic --sort cpu", 2, "--sort must be receive")]
    [TestCase("processes --sort send", 2, "--sort must be cpu")]
    [TestCase("diagnose --symptom crash", 2, "Supported symptom: slow")]
    [TestCase("incident inspect example --peak --index 0", 2, "Choose one incident selector")]
    [TestCase("history trends --hours 1 --start-utc 2026-01-01", 2, "Choose --hours or --start")]
    [TestCase("history investigate --cli --file example", 2, "Choose --file or a CLI recording directory")]
    [TestCase("compare --second-file first", 2, "--file is required for compare")]
    [TestCase("incident watch captures --metric cpu --threshold bogus", 2, "--threshold requires a number")]
    [TestCase("incident record --output result --threshold bogus --for 5", 2, "--threshold requires a number")]
    [TestCase("export --source unknown", 2, "--source must be incident or history")]
    public async Task ReportsCommandResult(string command, int expectedExit, string message)
    {
        var (exit, output, error) = await RunAsync(command.Split(' '));
        Assert.That(exit, Is.EqualTo(expectedExit), error);
        Assert.That(expectedExit == 0 ? output : error, Does.Contain(message));
    }

    [Test]
    public async Task LiveReportsWriteRequestedFormats()
    {
        var (exit, output, error) = await RunAsync(["connections", "--top", "0", "--include-endpoints", "--format", "json"]);
        Assert.That(exit, Is.Zero, error);
        using var json = JsonDocument.Parse(output);
        Assert.That(json.RootElement.GetProperty("connections").ValueKind, Is.EqualTo(JsonValueKind.Array));

        (exit, output, error) = await RunAsync(["devices", "--format", "csv"]);
        Assert.That(exit, Is.Zero, error);
        Assert.That(output, Does.Contain(","));

        (exit, output, error) = await RunAsync(["devices"]);
        Assert.That(exit, Is.Zero, error);
        Assert.That(output, Is.Not.Empty);
    }

    [Test]
    public async Task ProcessesReportFiltersRowsWithoutChangingObservedCount()
    {
        var unmatched = Guid.NewGuid().ToString("N");
        var (exit, output, error) = await RunAsync(
            ["processes", "--duration", "1", "--sort", "memory", "--filter", unmatched, "--grouped", "--format", "json"]);

        Assert.That(exit, Is.Zero, error);
        using var report = JsonDocument.Parse(output);
        Assert.Multiple(() =>
        {
            Assert.That(report.RootElement.GetProperty("observedProcesses").GetInt32(), Is.Positive);
            Assert.That(report.RootElement.GetProperty("processes").GetArrayLength(), Is.Zero);
        });
    }

    [Test]
    public async Task IncidentAliasesSelectAndCompareSavedObservations()
    {
        var directory = Directory.CreateTempSubdirectory("lnxmon-cli-incidents-");
        try
        {
            var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
            IncidentObservation Point(int second, double cpu) =>
                new(new MonitorSample(start.AddSeconds(second), cpu, [], 0,
                    MonotonicTimestamp: (second + 1) * Stopwatch.Frequency) { IntervalSeconds = 1 },
                    null, [], [], []);
            var first = Path.Combine(directory.FullName, "first.lnxincident");
            var second = Path.Combine(directory.FullName, "second.lnxincident");
            new IncidentRecording(IncidentRecording.CurrentVersion, Stopwatch.Frequency,
                [Point(0, 10), Point(1, 30)], CaptureMetric.Cpu, 0).Save(first);
            new IncidentRecording(IncidentRecording.CurrentVersion, Stopwatch.Frequency,
                [Point(0, 10), Point(1, 50)], CaptureMetric.Cpu, 0).Save(second);

            var (exit, output, error) = await RunAsync(["incident", "inspect", first, "--peak", "--format", "json"]);
            Assert.That(exit, Is.Zero, error);
            using var incident = JsonDocument.Parse(output);
            Assert.That(incident.RootElement.GetProperty("selectedIndex").GetInt32(), Is.EqualTo(1));

            foreach (var (selector, value) in new[] { ("--index", "0"), ("--at", start.ToString("O")) })
            {
                (exit, output, error) = await RunAsync(["incident", "inspect", first, selector, value, "--format", "json"]);
                Assert.That(exit, Is.Zero, error);
                using var selected = JsonDocument.Parse(output);
                Assert.That(selected.RootElement.GetProperty("selectedIndex").GetInt32(), Is.Zero);
            }

            (exit, output, error) = await RunAsync(["incident", "compare", first, second, "--format", "json"]);
            Assert.That(exit, Is.Zero, error);
            using var comparison = JsonDocument.Parse(output);
            Assert.That(comparison.RootElement.GetProperty("peakChange").GetDouble(), Is.EqualTo(20));

            (exit, output, error) = await RunAsync(["history", "investigate", "--file", first,
                "--start-utc", start.ToString("O"), "--end-utc", start.AddSeconds(2).ToString("O"), "--format", "json"]);
            Assert.That(exit, Is.Zero, error);
            using var history = JsonDocument.Parse(output);
            Assert.That(history.RootElement.GetProperty("matched").GetInt32(), Is.EqualTo(2));

            (exit, output, error) = await RunAsync(["diagnose", "--incident-file", first,
                "--incident-utc", start.ToString("O"), "--hide-names", "--format", "json"]);
            Assert.That(exit, Is.Zero, error);
            using var diagnosis = JsonDocument.Parse(output);
            Assert.That(diagnosis.RootElement.GetProperty("source").GetString(), Is.EqualTo("incident"));

            var csv = Path.Combine(directory.FullName, "resources.csv");
            string[] export = ["export", "--file", first, "--output", csv, "--format", "json"];
            (exit, output, error) = await RunAsync(export);
            Assert.That(exit, Is.Zero, error);
            Assert.That(File.ReadAllLines(csv), Has.Length.EqualTo(3));

            (exit, _, error) = await RunAsync(export);
            Assert.That(exit, Is.EqualTo(1));
            Assert.That(error, Does.Contain("already exists"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Test]
    public async Task LiveReportReturnsCancellationExitCode()
    {
        var (exit, output, error) = await RunAsync(["snapshot"], new CancellationToken(canceled: true));
        Assert.That(exit, Is.EqualTo(130));
        Assert.That(output, Is.Empty);
        Assert.That(error, Is.Empty);
    }

    [Test]
    public async Task ServicesReportIdentifiesRequestedManager()
    {
        var (exit, output, error) = await RunAsync(["services", "--user", "--format", "json"]);
        Assert.That(exit, Is.Zero, error);
        using var report = JsonDocument.Parse(output);
        Assert.That(report.RootElement.GetProperty("scope").GetString(), Is.EqualTo("user"));
    }

    [Test]
    public async Task TrendAliasUsesTheRequestedCliArchiveAndHourWindow()
    {
        var directory = Directory.CreateTempSubdirectory("lnxmon-cli-trends-");
        try
        {
            var start = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
            var end = start.AddHours(1);
            var bucket = new ResourceTrendBucket(start, new Dictionary<ResourceTrendMetric, ResourceTrendValue>
            {
                [ResourceTrendMetric.Cpu] = new(1800, 60, 20, 45, "", ResourceTrendBreak.None)
            });
            await ResourceTrendArchive.SaveAsync(Path.Combine(directory.FullName, "cli-trends.json.gz"),
                new(3, end, [bucket]), CancellationToken.None);

            var (exit, output, error) = await RunAsync(["history", "trends", "--hours", "1",
                "--end-utc", end.ToString("O"), "--metric", "cpu",
                "--record-directory", directory.FullName, "--format", "json"]);
            Assert.That(exit, Is.Zero, error);
            using var report = JsonDocument.Parse(output);
            Assert.That(report.RootElement.GetProperty("source").GetString(), Is.EqualTo("cliTrends"));
            Assert.That(report.RootElement.GetProperty("startUtc").GetDateTimeOffset(), Is.EqualTo(start));
            Assert.That(report.RootElement.GetProperty("observedMinutes").GetInt32(), Is.EqualTo(1));
            Assert.That(report.RootElement.GetProperty("metrics")[0].GetProperty("average").GetDouble(), Is.EqualTo(30));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Test]
    public async Task RecordAliasWritesAnInspectableIncident()
    {
        var directory = Directory.CreateTempSubdirectory("lnxmon-cli-record-");
        try
        {
            var path = Path.Combine(directory.FullName, "recorded.lnxincident");
            var (exit, output, error) = await RunAsync(["incident", "record", "--output", path,
                "--duration", "1", "--format", "json"]);
            Assert.That(exit, Is.Zero, error);
            using var report = JsonDocument.Parse(output);
            Assert.That(report.RootElement.GetProperty("observations").GetInt32(), Is.EqualTo(2));
            Assert.That(IncidentRecording.Load(path).Observations, Has.Length.EqualTo(2));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task<(int Exit, string Output, string Error)> RunAsync(
        string[] args, CancellationToken token = default)
    {
        var previousOutput = Console.Out;
        var previousError = Console.Error;
        using var output = new StringWriter();
        using var error = new StringWriter();
        try
        {
            Console.SetOut(output);
            Console.SetError(error);
            var exit = await CliProgram.RunAsync(args, token);
            return (exit, output.ToString(), error.ToString());
        }
        finally
        {
            Console.SetOut(previousOutput);
            Console.SetError(previousError);
        }
    }
}
