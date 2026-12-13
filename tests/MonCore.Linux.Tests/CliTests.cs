using System.Diagnostics;
using System.Text.Json;
using MonCore.Monitoring;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

public sealed class CliTests
{
    [Test]
    public void LegacyTrafficPreferencesMigrateAndRoundTrip()
    {
        var directory = Directory.CreateTempSubdirectory("lnxmon-cli-settings-");
        try
        {
            var path = Path.Combine(directory.FullName, "settings.json");
            File.WriteAllText(path, """
                {"tab":5,"filters":["","","old connections","","","legacy"],
                 "appsOnly":[false,false,false,false,false,true],"tabSorts":[0,0,0,0,0,2],"trafficSeconds":300}
                """);
            var options = WatchOptions.Parse(["watch", "--settings", path], color: true, ascii: false);
            var tab = WatchOptions.ConnectionsTab;
            Assert.That(options.Preferences.Tab, Is.EqualTo(tab));
            Assert.That(options.Preferences.Filters![tab], Is.EqualTo("legacy"));
            Assert.That(options.Preferences.AppsOnly![tab], Is.True);
            Assert.That(options.Preferences.TabSorts![tab], Is.EqualTo(WatchOptions.ReceiveRateSort + 2));

            options.Save(options.Preferences with { Top = 17 });
            var reopened = WatchOptions.Parse(["watch", "--settings", path, "--no-save"], color: false, ascii: true);
            Assert.That(reopened.Preferences.Top, Is.EqualTo(17));
            Assert.That(reopened.Preferences.TrafficSeconds, Is.EqualTo(300));
            reopened.Save(reopened.Preferences with { Top = 20 });
            Assert.That(WatchOptions.Parse(["watch", "--settings", path], true, false).Preferences.Top, Is.EqualTo(17));
        }
        finally { directory.Delete(recursive: true); }
    }

    [TestCase("invalid")]
    [TestCase("oversized")]
    public void WatchCanBypassUnreadableSettings(string contents)
    {
        var directory = Directory.CreateTempSubdirectory("lnxmon-cli-settings-");
        try
        {
            var path = Path.Combine(directory.FullName, "settings.json");
            var oversized = contents == "oversized";
            File.WriteAllText(path, oversized ? new string(' ', 1_048_577) : "{");
            string[] arguments = ["watch", "--settings", path];

            var error = Assert.Throws<InvalidDataException>(() => WatchOptions.Parse(arguments, true, false));
            Assert.That(error!.Message, Does.Contain(oversized ? "exceed 1 MiB" : "Use --no-settings"));

            var defaults = WatchOptions.Parse([.. arguments, "--no-settings"], true, false);
            Assert.Multiple(() =>
            {
                Assert.That(defaults.SettingsPath, Is.Null);
                Assert.That(defaults.SaveSettings, Is.False);
                Assert.That(defaults.Preferences.Tab, Is.Zero);
            });
        }
        finally { directory.Delete(recursive: true); }
    }

    [TestCase("--record-retention 60", "require --record-directory")]
    [TestCase("--checkpoint-interval 4 --record-directory /tmp", "integer from 5 to 300")]
    [TestCase("--tab hardware --apps-only", "requires Processes")]
    [TestCase("--tab bogus", "accepts")]
    [TestCase("--top 1001", "integer from 0 to 1000")]
    [TestCase("--group --group", "Duplicate option")]
    [TestCase("--filter", "missing value")]
    public void WatchRejectsInvalidOptions(string arguments, string message)
    {
        var error = Assert.Throws<ArgumentException>(() =>
            WatchOptions.Parse(["watch", "--no-settings", .. arguments.Split(' ')], true, false));
        Assert.That(error!.Message, Does.Contain(message));
    }

    [Test]
    public void TrafficAliasEnablesAccountingAndKeepsExplicitFilters()
    {
        var options = WatchOptions.Parse(
            ["watch", "--no-settings", "--tab", "Traffic", "--filter", "worker", "--apps-only", "--include-endpoints"],
            color: false, ascii: true);
        Assert.That(options.Traffic, Is.True);
        Assert.That(options.IncludeEndpoints, Is.True);
        Assert.That(options.Preferences.Tab, Is.EqualTo(WatchOptions.ConnectionsTab));
        Assert.That(options.Preferences.TabSorts![options.Preferences.Tab], Is.EqualTo(WatchOptions.ReceiveRateSort));
        Assert.That(options.Preferences.Filters![options.Preferences.Tab], Is.EqualTo("worker"));
        Assert.That(options.Preferences.AppsOnly![options.Preferences.Tab], Is.True);
    }

    [Test]
    public void CsvFlattensMetadataAndEscapesHeterogeneousRows()
    {
        using var report = JsonDocument.Parse("""
            {"source":{"partial":true},"processes":[{"pid":1,"name":"=formula","cpu":null},{"pid":2,"name":"a,\"b\"","threads":4}]}
            """);
        using var output = new StringWriter { NewLine = "\n" };
        ConsoleCsv.Write(report.RootElement, output);
        Assert.That(output.ToString(), Is.EqualTo(
            "source.partial,processes.pid,processes.name,processes.cpu,processes.threads\n" +
            "true,1,'=formula,,\n" +
            "true,2,\"a,\"\"b\"\"\",,4\n"));
    }

    [Test]
    public void CsvPreservesMetadataWhenNoRowsMatch()
    {
        using var report = JsonDocument.Parse("""{"matched":0,"connections":[]}""");
        using var output = new StringWriter { NewLine = "\n" };
        ConsoleCsv.Write(report.RootElement, output);
        Assert.That(output.ToString(), Is.EqualTo("matched\n0\n"));
    }

    [Test]
    [NonParallelizable]
    public void TableRendersNestedReportsAndKeepsProcessNamesOnOneLine()
    {
        const string longName = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ";
        var report = JsonSerializer.SerializeToElement(new
        {
            system = new { cpuPercent = 12.5, unavailable = (string?)null },
            processes = new[] { new { pid = 1, name = "two\nlines" }, new { pid = 2, name = longName } },
            warnings = new[] { "partial" },
            empty = Array.Empty<int>()
        });
        using var output = new StringWriter { NewLine = "\n" };
        var original = Console.Out;
        try
        {
            Console.SetOut(output);
            ConsoleTable.Write(report);
        }
        finally { Console.SetOut(original); }

        var rendered = output.ToString();
        Assert.That(rendered, Does.Contain("12.5"));
        Assert.That(rendered, Does.Contain("—"));
        Assert.That(rendered, Does.Contain("two lines"));
        Assert.That(rendered, Does.Contain(longName[..47] + "…"));
        Assert.That(rendered, Does.Contain("warnings\n  partial\n"));
        Assert.That(rendered, Does.Contain("empty\n  (none observed)"));
    }

    [Test]
    [Platform(Include = "Linux")]
    public async Task WatchRecorderCheckpointsAndRecoversSameBootSamples()
    {
        var directory = Directory.CreateTempSubdirectory("lnxmon-cli-recording-");
        try
        {
            var sample = new MonitorSample(DateTimeOffset.UtcNow, 27, [], 0)
                { MonotonicTimestamp = Stopwatch.GetTimestamp(), IntervalSeconds = 1 };
            using (var writer = new WatchRecorder(directory.FullName, 60, 5))
            {
                Assert.That(await writer.RecoverAsync(CancellationToken.None), Is.Empty);
                writer.Record(sample);
                await writer.CheckpointAsync();
                Assert.That(File.Exists(Path.Combine(directory.FullName, "cli-trends.json.gz")), Is.True);
            }

            using var reopened = new WatchRecorder(directory.FullName, 60, 5);
            var recovered = await reopened.RecoverAsync(CancellationToken.None);
            Assert.That(recovered, Has.Length.EqualTo(1));
            Assert.That(recovered[0].TotalCpuPercent, Is.EqualTo(27));
            Assert.That(recovered[0].MonotonicTimestamp, Is.Positive);
        }
        finally { directory.Delete(recursive: true); }
    }

    [TestCase(true)]
    [TestCase(false)]
    [Platform(Include = "Linux")]
    public async Task WatchRecorderSavesAndRetriesArchivesIndependently(bool blockHistory)
    {
        var directory = Directory.CreateTempSubdirectory("lnxmon-cli-recording-");
        try
        {
            var history = Path.Combine(directory.FullName, $"cli-history-{LinuxUsageArchiveStore.ReadBootId()}.lnxincident");
            var trends = Path.Combine(directory.FullName, "cli-trends.json.gz");
            var blocked = blockHistory ? history : trends;
            var writable = blockHistory ? trends : history;
            using var writer = new WatchRecorder(directory.FullName, 60, 5);
            await writer.RecoverAsync(CancellationToken.None);
            Directory.CreateDirectory(blocked);
            writer.Record(new MonitorSample(DateTimeOffset.UtcNow, 27, [], 0)
                { MonotonicTimestamp = Stopwatch.GetTimestamp(), IntervalSeconds = 1 });

            Assert.CatchAsync<Exception>(async () => await writer.CheckpointAsync());
            Assert.That(File.Exists(writable), Is.True);

            Directory.Delete(blocked);
            File.Delete(writable);
            await writer.CheckpointAsync();
            Assert.That(File.Exists(blocked), Is.True);
            Assert.That(File.Exists(writable), Is.False);
        }
        finally { directory.Delete(recursive: true); }
    }
}
