using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MonCore.Linux;
using MonCore.Monitoring;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

public sealed class McpReportTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [TestCase(null, null, 0, "z.service", false, 3)]
    [TestCase("name", null, 0, "a.service", false, 3)]
    [TestCase("cpu", null, 5, "a.service", true, 3)]
    [TestCase("cpu", null, 5, "a.service", true, 1)]
    [TestCase("io", null, 5, "z.service", true, 3)]
    [TestCase("memory", false, 1, "z.service", false, 3)]
    [TestCase(null, true, 1, "z.service", true, 3)]
    public async Task ServicesRankObservedLifetimesAndIncludeOnlyWorkersInTheUnit(
        string? sort, bool? includeWorkers, int seconds, string first, bool grouped, int limit)
    {
        var main = Process(41, "main", 5, 80, 30);
        var other = Process(42, "other", 10, 20, 4);
        var worker = Process(43, "worker", 20, 10, 2);
        var reused = Process(44, "reused", 100, 1000, 1000);
        LinuxServiceInventoryResult inventory = new(
        [
            Service("z.service", main.Identity), Service("a.service", other.Identity),
            Service("stale.service", new ProcessLifetimeIdentity(reused.ProcessId, 99, ProcessLifetimeDomain.UnixMicroseconds)),
            new("unmatched.service", "loaded", "inactive", "dead", "Different description")
        ], null);
        var sample = Sample(1, "disk", 30, main, other, worker, reused);
        var sampling = new List<int>();
        var options = new Dictionary<string, object> { ["filter"] = "fixture", ["user"] = true, ["limit"] = limit };
        if (sort is not null) options["sort"] = sort;
        if (includeWorkers is not null) options["includeWorkers"] = includeWorkers;
        var tool = LiveTools.Catalog(new()).Single(tool => tool.Name == "list_services");
        var args = new ToolArguments(JsonSerializer.SerializeToElement(options), tool.Parameters);
        var result = await LiveTools.ListServices(args, CancellationToken.None,
            (user, _) =>
            {
                Assert.That(user, Is.True);
                return Task.FromResult(inventory);
            },
            (duration, _) =>
            {
                sampling.Add(duration);
                return Task.FromResult(Window(Sample(0, "disk", 0), sample));
            },
            identity => identity.ProcessId switch
            {
                41 => "/user.slice/z.service",
                42 => "/user.slice/a.service",
                43 => "/user.slice/a.service/child",
                _ => "/user.slice/a.service-other"
            });

        var report = JsonSerializer.SerializeToElement(result, Json);
        Assert.That(sampling, Is.EqualTo(seconds == 0 ? Array.Empty<int>() : new[] { seconds }));
        Assert.That(report.GetProperty("scope").GetString(), Is.EqualTo("user"));
        var rows = report.GetProperty("services");
        Assert.That(report.GetProperty("matched").GetInt32(), Is.EqualTo(3));
        Assert.That(rows.GetArrayLength(), Is.EqualTo(limit));
        Assert.That(rows[0].GetProperty("unit").GetString(), Is.EqualTo(first));
        var row = rows.EnumerateArray().Single(row => row.GetProperty("unit").GetString() == "a.service");
        Assert.That(row.GetProperty("workersAvailable").GetBoolean(), Is.EqualTo(grouped));
        if (grouped)
        {
            Assert.That(row.GetProperty("workers").GetArrayLength(), Is.EqualTo(1));
            Assert.That(row.GetProperty("workers")[0].GetProperty("pid").GetInt32(), Is.EqualTo(43));
            Assert.That(row.GetProperty("metrics").GetProperty("cpu").GetDouble(), Is.EqualTo(30));
        }

        if (limit == 3)
        {
            var stale = rows.EnumerateArray().Single(row => row.GetProperty("unit").GetString() == "stale.service");
            Assert.That(stale.GetProperty("metrics").ValueKind, Is.EqualTo(JsonValueKind.Null));
        }
    }

    [TestCase(true, null, "unavailable", null)]
    [TestCase(false, null, "ok", null)]
    [TestCase(false, 80, "ok", true)]
    [TestCase(false, 100, "ok", false)]
    public void HealthSuppressesStaleReadingsAndReportsGpuWarning(bool gap, double? warning, string status, bool? reached)
    {
        var sample = new MonitorSample(Start, 0, [], 0, IsGap: gap)
        {
            Resources = new ResourceSample
            {
                DiskName = "fixture", DiskResponseSeconds = 0.012,
                GpuThermals = [new("gpu", "GPU", 90, null, null, null, null) { WarningCelsius = warning }]
            }
        };
        var report = JsonSerializer.SerializeToElement(LiveTools.ResourceHealth(sample, null), Json);
        Assert.That(report.GetProperty("status").GetString(), Is.EqualTo(status));
        var disk = report.GetProperty("disk");
        Assert.That(disk.GetProperty("id").GetString(), Is.EqualTo("fixture"));
        Assert.That(disk.GetProperty("latencyMilliseconds").Deserialize<double?>(), Is.EqualTo(gap ? (double?)null : 12));
        var gpu = report.GetProperty("gpu");
        if (gap) Assert.That(gpu.ValueKind, Is.EqualTo(JsonValueKind.Null));
        else Assert.That(gpu.GetProperty("warningReached").Deserialize<bool?>(), Is.EqualTo(reached));
    }

    [TestCase("read_incident_bundle", "nextStartIndex")]
    [TestCase("get_detailed_history", "nextOffset")]
    public void OversizePagesRetainEarliestRowsAndAdvanceByTheReturnedCount(string tool, string cursor)
    {
        var samples = Enumerable.Range(10, 8).Select(index => new { index, text = new string('x', 40_000) }).ToArray();
        var result = Format(new { offset = 10, samples }, tool);
        var content = result.GetProperty("structuredContent");
        var rows = content.GetProperty("samples");
        Assert.That(rows.GetArrayLength(), Is.InRange(1, samples.Length - 1));
        Assert.That(rows[0].GetProperty("index").GetInt32(), Is.EqualTo(10));
        Assert.That(content.GetProperty(cursor).GetInt32(), Is.EqualTo(10 + rows.GetArrayLength()));
        Assert.That(content.GetProperty("hasMore").GetBoolean(), Is.True);
        Assert.That(content.GetProperty("status").GetString(), Is.EqualTo("partial"));
        Assert.That(content.GetProperty("truncated").GetBoolean(), Is.True);
    }

    [Test]
    public void OversizeTrendPagesRetainNewestRowsAndMoveTheCursorToTheFirstReturnedMinute()
    {
        var points = Enumerable.Range(0, 8).Select(index => new { minuteUtc = Start.AddMinutes(index), text = new string('x', 40_000) }).ToArray();
        var result = Format(new { points }, "get_resource_trends");
        var content = result.GetProperty("structuredContent");
        var rows = content.GetProperty("points");
        Assert.That(rows.GetArrayLength(), Is.InRange(1, points.Length - 1));
        Assert.That(rows[rows.GetArrayLength() - 1].GetProperty("minuteUtc").GetDateTimeOffset(), Is.EqualTo(points[^1].minuteUtc));
        Assert.That(content.GetProperty("nextBeforeUtc").GetDateTimeOffset(), Is.EqualTo(rows[0].GetProperty("minuteUtc").GetDateTimeOffset()));
    }

    [Test]
    public void OversizeResultWithASingleRowReturnsTheSizeError()
    {
        var result = Format(new { samples = new[] { new string('x', 150_000) } }, "get_performance_history");
        Assert.That(result.GetProperty("isError").GetBoolean(), Is.True);
        Assert.That(result.GetProperty("content")[0].GetProperty("text").GetString(), Does.Contain("response size limit"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task OversizePerformanceHistoryCanPageBackToAnOlderPidMatch(bool duplicateTimestamps)
    {
        var recent = new RecentSamples();
        var disk = new string('d', 24_000);
        var process = Process(41, "worker", 1, 10, 0);
        var samples = Enumerable.Range(0, 8)
            .Select(index => Sample(index, disk, 0, index == 0 ? [process] : []) with
            {
                Timestamp = Start.AddSeconds(duplicateTimestamps && index < 3 ? 0 : index)
            }).ToArray();
        recent.Retain(samples);
        var tool = LiveTools.Catalog(recent).Single(tool => tool.Name == "get_performance_history");
        var values = new Dictionary<string, object>
        {
            ["pid"] = process.ProcessId, ["expectedStartToken"] = process.Identity.StartToken,
            ["expectedDomain"] = "UnixMicroseconds", ["endUtc"] = Start.AddSeconds(7)
        };

        var timestamps = new List<DateTimeOffset>();
        var found = false;
        var pages = 0;
        while (true)
        {
            var args = new ToolArguments(JsonSerializer.SerializeToElement(values), tool.Parameters);
            var report = await tool.Invoke(args, CancellationToken.None);
            var content = Format(report, tool.Name).GetProperty("structuredContent");
            var rows = content.GetProperty("samples").EnumerateArray().ToArray();
            var page = rows.Select(row => row.GetProperty("system").GetProperty("timestamp").GetDateTimeOffset()).ToArray();
            Assert.That(page, Is.Not.Empty);
            Assert.That(timestamps.Intersect(page), Is.Empty);
            timestamps.AddRange(page);
            found |= rows.Any(row => row.GetProperty("processes").GetArrayLength() == 1);
            pages++;
            if (pages == 1)
            {
                Assert.That(found, Is.False);
                Assert.That(content.GetProperty("truncated").GetBoolean(), Is.True);
            }
            if (!content.TryGetProperty("nextBeforeUtc", out var cursor)) break;
            Assert.That(content.GetProperty("status").GetString(), Is.EqualTo("partial"));
            Assert.That(cursor.GetDateTimeOffset(), Is.EqualTo(page[0]));
            values["beforeUtc"] = cursor.GetString()!;
        }

        Assert.That(timestamps, Is.EquivalentTo(samples.Select(sample => sample.Timestamp)));
        Assert.That(found, Is.True);
    }

    [Test]
    public void PerformanceHistoryEvictsOldSamplesAndExcludesGapsFromUsageTime()
    {
        var recent = new RecentSamples();
        var samples = Enumerable.Range(0, 121).Select(second => Sample(second, "disk", 0)).ToArray();
        samples[60] = samples[60] with { IsGap = true };
        recent.Retain(samples);

        var history = JsonSerializer.SerializeToElement(
            recent.Report(121, Start.AddSeconds(120), null, "cpu", 1, pid: null, token: null, domain: null), Json);
        var usage = JsonSerializer.SerializeToElement(recent.Usage(1, null, "cpu-time"), Json);
        Assert.Multiple(() =>
        {
            Assert.That(history.GetProperty("observations").GetInt32(), Is.EqualTo(120));
            Assert.That(history.GetProperty("retainedFromUtc").GetDateTimeOffset(), Is.EqualTo(Start.AddSeconds(1)));
            Assert.That(usage.GetProperty("observedSeconds").GetDouble(), Is.EqualTo(119));
        });
    }

    [TestCase("cpu", null, "available")]
    [TestCase("memory", null, "partial")]
    [TestCase("cpu", 1001, "partial")]
    [TestCase("cpu", 1, "available")]
    public void PerformanceHistoryReportsLimitsOfCpuCompaction(string sort, int? pid, string status)
    {
        var recent = new RecentSamples();
        var processes = Enumerable.Range(1, 1001).Select(id => Process(id, "worker", 1002 - id, (ulong)id, 0));
        recent.Retain([Sample(0, "disk", 0, processes.ToArray())]);
        var report = recent.Report(120, Start, null, sort, 1, pid, 100, "UnixMicroseconds");
        var content = JsonSerializer.SerializeToElement(report, Json);
        Assert.That(content.GetProperty("status").GetString(), Is.EqualTo(status));
        Assert.That(content.GetProperty("samples")[0].GetProperty("compactedProcesses").GetInt32(), Is.EqualTo(1));
    }

    [TestCase(null, null, "ok")]
    [TestCase(1, 100, "ok")]
    [TestCase(1, 101, "identityMismatch")]
    [TestCase(2, 100, "notObserved")]
    public void PerformanceBucketsTrackDeviceChangesGapsAndProcessLifetimes(int? pid, long? token, string status)
    {
        var process = Process(1, "worker", 1, 50, 0);
        var baseline = Sample(0, "first", 0, process);
        var first = Sample(1, "first", 20, process);
        var gap = Sample(2, "first", 100, process) with { IsGap = true };
        var last = Sample(3, "second", 80, Process(1, "reused", 90, 100, 20, token: 101));
        var report = JsonSerializer.SerializeToElement(PerformanceBuckets.Report(
            Window(baseline, first, gap, last), 3, 2, pid, token, "UnixMicroseconds"), Json);

        Assert.That(report.GetProperty("status").GetString(), Is.EqualTo(status));
        Assert.That(report.GetProperty("observedSeconds").GetDouble(), Is.EqualTo(2));
        Assert.That(report.GetProperty("targetsChanged").GetBoolean(), Is.True);
        var summary = report.GetProperty("summary");
        var disk = summary.GetProperty("diskActivePercent");
        Assert.That(disk.GetProperty("minimum").GetDouble(), Is.EqualTo(20));
        Assert.That(disk.GetProperty("maximum").GetDouble(), Is.EqualTo(80));
        Assert.That(disk.GetProperty("average").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(disk.GetProperty("coverage").GetDouble(), Is.EqualTo(2d / 3));
        Assert.That(summary.GetProperty("processResidentBytes").GetProperty("validCount").GetInt32(),
            Is.EqualTo(pid == 1 && token == 100 ? 1 : 0));
        Assert.That(report.GetProperty("samples").GetArrayLength(), Is.EqualTo(2));
    }

    [Test]
    public async Task SavedTrendToolPagesWithoutChangingWindowCoverage()
    {
        var directory = Directory.CreateTempSubdirectory("lnxmon-mcp-trends-");
        try
        {
            var path = Path.Combine(directory.FullName, "trends.json.gz");
            var buckets = Enumerable.Range(0, 2).Select(minute => new ResourceTrendBucket(
                Start.AddMinutes(minute), new Dictionary<ResourceTrendMetric, ResourceTrendValue>
                {
                    [ResourceTrendMetric.Cpu] = new(1800, 60, 20, 45, "", ResourceTrendBreak.None)
                })).ToArray();
            var end = Start.AddMinutes(2);
            await ResourceTrendArchive.SaveAsync(path, new(3, end, buckets), CancellationToken.None);
            var arguments = new Dictionary<string, object>
            {
                ["metric"] = "Cpu", ["hours"] = 1, ["endUtc"] = end.ToString("O"), ["limit"] = 1, ["filePath"] = path
            };

            var newest = await InvokeSaved("get_resource_trends", arguments);
            Assert.That(newest.GetProperty("points")[0].GetProperty("minuteUtc").GetDateTimeOffset(), Is.EqualTo(Start.AddMinutes(1)));
            arguments["beforeUtc"] = newest.GetProperty("nextBeforeUtc").GetString()!;
            var older = await InvokeSaved("get_resource_trends", arguments);
            Assert.Multiple(() =>
            {
                Assert.That(older.GetProperty("points")[0].GetProperty("minuteUtc").GetDateTimeOffset(), Is.EqualTo(Start));
                Assert.That(older.GetProperty("nextBeforeUtc").ValueKind, Is.EqualTo(JsonValueKind.Null));
                Assert.That(newest.GetProperty("observedSeconds").GetDouble(), Is.EqualTo(120));
                Assert.That(older.GetProperty("observedSeconds").GetDouble(), Is.EqualTo(120));
            });
        }
        finally { directory.Delete(recursive: true); }
    }

    [TestCase(null, null, "cpu")]
    [TestCase("Memory", "Memory", "memory")]
    [TestCase("primary-disk", "PrimaryDisk", "io")]
    [TestCase("gpuThermalLimited", "GpuThermalLimited", "gpu")]
    public async Task DetailedHistorySelectsTheDefaultSortForItsMetric(string? input, string? metric, string sort)
    {
        var file = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".lnxincident");
        var values = new Dictionary<string, object>
        {
            ["filePath"] = file, ["startUtc"] = Start.ToString("O"), ["endUtc"] = Start.AddMinutes(1).ToString("O")
        };
        if (input is not null) values["metric"] = input;
        var report = await InvokeSaved("get_detailed_history", values);
        Assert.That(report.GetProperty("metric").GetString(), Is.EqualTo(metric));
        Assert.That(report.GetProperty("processSort").GetString(), Is.EqualTo(sort));
    }

    [Test]
    public void IncidentPagingRejectsConflictingSelectionOptions()
    {
        var values = new Dictionary<string, object> { ["filePath"] = "/unused", ["offset"] = 1, ["startIndex"] = 2 };
        Assert.That(Assert.ThrowsAsync<ArgumentException>(async () => await InvokeSaved("read_incident_bundle", values))!.Message,
            Does.Contain("one of offset and startIndex"));
        values.Remove("offset");
        values["centerOnSelection"] = true;
        Assert.That(Assert.ThrowsAsync<ArgumentException>(async () => await InvokeSaved("read_incident_bundle", values))!.Message,
            Does.Contain("without offset or startIndex"));
    }

    [TestCase("slow", true, true)]
    [TestCase("crash", false, false)]
    public async Task SavedIncidentToolsHonorPagingAndPortableEvidence(string symptom, bool specifyTime, bool center)
    {
        var folder = Directory.CreateTempSubdirectory("lnxmon-mcp-incident-");
        try
        {
            var path = Path.Combine(folder.FullName, "fixture.lnxincident");
            new IncidentRecording(IncidentRecording.CurrentVersion, Stopwatch.Frequency,
                [new(Sample(0, "disk", 20), null, [], [], []), new(Sample(1, "disk", 40), null, [], [], [])], CaptureMetric.Cpu, 1).Save(path);
            var page = await InvokeSaved("read_incident_bundle", new()
            {
                ["filePath"] = path, ["limit"] = 1, ["centerOnSelection"] = center
            });
            Assert.That(page.GetProperty("offset").GetInt32(), Is.EqualTo(center ? 1 : 0));
            Assert.That(page.GetProperty("samples").GetArrayLength(), Is.EqualTo(1));

            var values = new Dictionary<string, object>
            {
                ["incidentPath"] = path, ["symptom"] = symptom, ["includeNames"] = false
            };
            if (specifyTime) values["incidentUtc"] = Start.ToString("O");
            var diagnosis = await InvokeSaved("diagnose_system", values);
            if (symptom == "slow")
                Assert.That(diagnosis.GetProperty("source").GetString(), Is.EqualTo("incident"));
            else
                Assert.That(diagnosis.GetProperty("journalCoverage").GetProperty("reason").GetString(),
                    Is.EqualTo("incidentHasNoJournalEvidence"));
        }
        finally { folder.Delete(recursive: true); }
    }

    [Test]
    public void RecordIncidentValidatesFixedAndThresholdOptionsBeforeSampling()
    {
        var folder = Directory.CreateTempSubdirectory("lnxmon-mcp-recording-");
        try
        {
            var path = Path.Combine(folder.FullName, "output.lnxincident");
            var values = new Dictionary<string, object>
            {
                ["filePath"] = path, ["durationSeconds"] = 1, ["target"] = "worker"
            };
            Assert.That(Assert.ThrowsAsync<ArgumentException>(async () => await InvokeSaved("record_incident", values))!.Message,
                Does.Contain("require a threshold"));
            values.Remove("target");
            values["holdSeconds"] = 3;
            Assert.That(Assert.ThrowsAsync<ArgumentException>(async () => await InvokeSaved("record_incident", values))!.Message,
                Does.Contain("holdSeconds"));
            values.Remove("holdSeconds");
            values["threshold"] = -1;
            Assert.That(Assert.ThrowsAsync<ArgumentException>(async () => await InvokeSaved("record_incident", values))!.Message,
                Does.Contain("Threshold must be positive"));
            values.Remove("threshold");
            values["durationSeconds"] = 301;
            Assert.CatchAsync<ArgumentException>(async () => await InvokeSaved("record_incident", values));
            Assert.That(File.Exists(path), Is.False);
        }
        finally { folder.Delete(recursive: true); }
    }

    [TestCase("true", "boolean", true)]
    [TestCase("false", "boolean", true)]
    [TestCase("0", "boolean", false)]
    [TestCase("1.5", "number", true)]
    [TestCase("1e999", "number", false)]
    [TestCase("\"Cpu\"", "string", true)]
    [TestCase("\"cpu\"", "string", false)]
    [TestCase("\"Too long\"", "string", false)]
    [TestCase("[\"Cpu\"]", "array", true)]
    [TestCase("[\"Gpu\"]", "array", false)]
    [TestCase("[1]", "array", false)]
    [TestCase("[]", "array", false)]
    [TestCase("[\"Cpu\",\"Cpu\"]", "array", false)]
    public void ToolParameterChecksTheDeclaredTypeAndLimits(string json, string type, bool accepted)
    {
        using var document = JsonDocument.Parse(json);
        var parameter = new ToolParameter("value", type, MaxLength: 4, Choices: ["Cpu"], MaxItems: 1);
        Assert.That(parameter.Accepts(document.RootElement), Is.EqualTo(accepted));
    }

    private static async Task<JsonElement> InvokeSaved(string name, Dictionary<string, object> values)
    {
        var tool = SavedTools.Catalog(new()).Single(tool => tool.Name == name);
        var args = new ToolArguments(JsonSerializer.SerializeToElement(values), tool.Parameters);
        return JsonSerializer.SerializeToElement(await tool.Invoke(args, CancellationToken.None), Json);
    }

    private static JsonElement Format(object report, string tool)
    {
        var response = StdioServer.FormatToolResult(JsonSerializer.SerializeToElement(7), report, tool);
        Assert.That(Encoding.UTF8.GetByteCount(response), Is.LessThanOrEqualTo(256 * 1024));
        using var document = JsonDocument.Parse(response);
        Assert.That(document.RootElement.GetProperty("id").GetInt32(), Is.EqualTo(7));
        return document.RootElement.GetProperty("result").Clone();
    }

    private static LinuxService Service(string unit, ProcessLifetimeIdentity identity) =>
        new(unit, "loaded", "active", "running", "Fixture") { MainProcess = identity };

    private static ProcessUsage Process(int pid, string name, double cpu, ulong memory, double io, long token = 100) =>
        new(pid, token, name, cpu, memory, io) { LifetimeDomain = ProcessLifetimeDomain.UnixMicroseconds };

    private static MonitorSample Sample(int second, string disk, double activity, params ProcessUsage[] processes) =>
        new(Start.AddSeconds(second), activity, processes, 0, MonotonicTimestamp: (second + 1) * Stopwatch.Frequency)
        {
            IntervalSeconds = 1,
            Resources = new ResourceSample { DiskName = disk, DiskActivePercent = activity }
        };

    private static LinuxLiveWindow Window(params MonitorSample[] samples) =>
        new(samples, null, new UsageLedger(Start, ProcessIdentityPolicy.ExactPaths), null, null);
}
