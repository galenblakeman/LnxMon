using MonCore.Linux;
using MonCore.Monitoring;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

[TestFixture]
public sealed class LinuxServiceInventoryTests
{
    [TestCase(LinuxServiceAction.Start, "start", null)]
    [TestCase(LinuxServiceAction.Stop, "stop", "denied")]
    [TestCase(LinuxServiceAction.Restart, "restart", null)]
    public async Task ServiceActionsQueueAnExactUnitAndPreserveRunnerErrors(LinuxServiceAction action, string command, string? error)
    {
        using var cancellation = new CancellationTokenSource();
        var result = await LinuxServiceInventory.QueueActionAsync(action, "worker@fixture.service", (args, token) =>
        {
            Assert.That(args, Is.EqualTo(new[] { command, "--no-block", "--", "worker@fixture.service" }));
            Assert.That(token, Is.EqualTo(cancellation.Token));
            return Task.FromResult(((string?)null, error));
        }, cancellation.Token);
        Assert.That(result, Is.EqualTo(error));
    }

    [Test]
    public async Task InvalidServiceActionsNeverReachTheCommandRunner()
    {
        static Task<(string? Output, string? Error)> UnexpectedCommand(string[] args, CancellationToken token) =>
            throw new InvalidOperationException("The runner must not be called.");
        var result = await LinuxServiceInventory.QueueActionAsync(LinuxServiceAction.Start, "worker@.service",
            UnexpectedCommand, CancellationToken.None);
        Assert.That(result, Is.EqualTo("Select an exact, instantiated service unit."));
        Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => LinuxServiceInventory.QueueActionAsync(
            (LinuxServiceAction)99, "worker.service", UnexpectedCommand, CancellationToken.None));
    }

    [TestCase("17 worker.service start waiting", null, 1)]
    [TestCase(null, "manager unavailable", 0)]
    [TestCase(null, null, 0)]
    public async Task JobsReadPassesScopeArgumentsAndPreservesTheRunnerResult(string? output, string? error, int count)
    {
        using var cancellation = new CancellationTokenSource();
        var result = await LinuxServiceInventory.ReadJobsAsync((args, token) =>
        {
            Assert.That(args, Is.EqualTo(new[] { "list-jobs", "--no-legend", "--plain" }));
            Assert.That(token, Is.EqualTo(cancellation.Token));
            return Task.FromResult((output, error));
        }, cancellation.Token);

        Assert.That(result.Error, Is.EqualTo(error));
        Assert.That(result.Jobs, Has.Count.EqualTo(count));
        if (count != 0) Assert.That(result.Jobs.Single(), Is.EqualTo(new LinuxServiceJob(17, "worker.service", "start", "waiting")));
    }

    [Test]
    public void UnifiedProcessGroupRequiresTheSameProcessStartToken()
    {
        var root = Directory.CreateTempSubdirectory("lnxmon-cgroup-");
        try
        {
            var process = root.CreateSubdirectory("42");
            var fields = Enumerable.Repeat("0", 22).ToArray();
            fields[0] = "S";
            fields[19] = "120";
            File.WriteAllText(Path.Combine(process.FullName, "stat"), $"42 (fixture) {string.Join(" ", fields)}");
            var cgroup = Path.Combine(process.FullName, "cgroup");
            File.WriteAllText(cgroup, "4:cpu:/legacy\n0::/system.slice/fixture.service\n");
            var identity = new ProcessLifetimeIdentity(42, 1_200_000, ProcessLifetimeDomain.UnixMicroseconds);
            Assert.That(LinuxServiceInventory.ReadUnifiedProcessGroup(identity, root.FullName, 100),
                Is.EqualTo("/system.slice/fixture.service"));
            var stale = new ProcessLifetimeIdentity(42, 1_200_001, ProcessLifetimeDomain.UnixMicroseconds);
            Assert.That(LinuxServiceInventory.ReadUnifiedProcessGroup(stale, root.FullName, 100), Is.Null);

            File.WriteAllText(cgroup, "4:cpu:/legacy\n");
            Assert.That(LinuxServiceInventory.ReadUnifiedProcessGroup(identity, root.FullName, 100), Is.Null);
            File.Delete(cgroup);
            Assert.That(LinuxServiceInventory.ReadUnifiedProcessGroup(identity, root.FullName, 100), Is.Null);
        }
        finally { root.Delete(recursive: true); }
    }

    [Platform(Include = "Linux")]
    [TestCase(false, "--system")]
    [TestCase(true, "--user")]
    public async Task CommandRunnerPreservesScopeLocaleAndArgumentBoundaries(bool user, string scope)
    {
        var result = await RunFixtureCommand("printf '%s\\n' \"$LC_ALL\" \"$@\"", user, ["argument with spaces"]);
        Assert.That(result.Error, Is.Null);
        Assert.That(result.Output!.Split('\n', StringSplitOptions.RemoveEmptyEntries),
            Is.EqualTo(new[] { "C", scope, "--no-pager", "--no-ask-password", "argument with spaces" }));
    }

    [Platform(Include = "Linux")]
    [TestCase("printf '  denied  ' >&2; exit 9", "denied")]
    [TestCase("exit 9", "systemctl failed")]
    [TestCase("head -c 2000001 /dev/zero", "systemctl output exceeds scan limit")]
    public async Task CommandRunnerReportsExitAndOutputErrors(string script, string expected)
    {
        var result = await RunFixtureCommand(script, user: false, []);
        Assert.That(result.Output, Is.Null);
        Assert.That(result.Error, Is.EqualTo(expected));
    }

    [Test]
    public async Task CommandRunnerReportsUnavailableExecutable()
    {
        var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing-executable");
        var result = await LinuxServiceInventory.RunAsync(missing, false, [], CancellationToken.None);
        Assert.That(result.Output, Is.Null);
        Assert.That(result.Error, Does.StartWith("systemctl unavailable:"));
    }

    [Test]
    [Platform(Include = "Linux")]
    public async Task CommandRunnerDistinguishesTimeoutFromCallerCancellation()
    {
        var timeout = await RunFixtureCommand("exec /bin/sleep 30", user: false, []);
        Assert.That(timeout.Output, Is.Null);
        Assert.That(timeout.Error, Is.EqualTo("systemctl timed out"));

        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        Assert.CatchAsync<OperationCanceledException>(async () =>
            await RunFixtureCommand("exec /bin/sleep 30", user: false, [], cancel.Token));
    }

    private static async Task<(string? Output, string? Error)> RunFixtureCommand(string command, bool user,
        string[] arguments, CancellationToken token = default)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var folder = Directory.CreateTempSubdirectory("lnxmon-service-command-");
        try
        {
            var script = Path.Combine(folder.FullName, "systemctl-fixture");
            File.WriteAllText(script, $"#!/bin/sh\n{command}\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            return await LinuxServiceInventory.RunAsync(script, user, arguments, token);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Test]
    public void WorkerTotalsFollowTheObservedTreeAndStopAtOtherServiceHosts()
    {
        var host = new ProcessUsage(12, 100, "host", 2, 100, 10);
        var child = new ProcessUsage(13, 110, "worker", 3, 200, 20) { ParentProcessId = 12 };
        var grandchild = new ProcessUsage(14, 120, "worker-child", 0, null, null)
            { ParentProcessId = 13, CpuAvailable = false };
        var otherHost = new ProcessUsage(15, 110, "other-service", 50, 1000, 50) { ParentProcessId = 12 };
        var staleChild = new ProcessUsage(16, 90, "older", 50, 1000, 50) { ParentProcessId = 12 };
        var processes = new[] { host, child, grandchild, otherHost, staleChild }.ToLookup(process => process.ParentProcessId);

        var members = LinuxServiceProcesses.FindWorkers(host, processes, new HashSet<int> { 12, 15 });
        var totals = LinuxServiceProcesses.IncludeWorkers(host, members);

        Assert.Multiple(() =>
        {
            Assert.That(members.Select(process => process.ProcessId), Is.EqualTo(new[] { 12, 13, 14 }));
            Assert.That(totals.ObservedCpuPercent, Is.EqualTo(5));
            Assert.That(totals.WorkingSetBytes, Is.EqualTo(300));
            Assert.That(totals.IoBytesPerSecond, Is.EqualTo(30));
        });
    }

    [Test]
    public void StatusFiltersDistinguishRunningFailedAndUnknownUnits()
    {
        var running = new LinuxService("running.service", "loaded", "active", "running", "");
        var exited = new LinuxService("oneshot.service", "loaded", "active", "exited", "");
        var failed = new LinuxService("failed.service", "loaded", "failed", "failed", "");
        var unknown = new LinuxService("unknown.service", "unknown", "unknown", "unknown", "");
        var services = new[] { running, exited, failed, unknown };

        LinuxService[] Match(LinuxServiceStatus status) =>
            services.Where(service => LinuxServiceProcesses.MatchesStatus(service, status)).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(Match(LinuxServiceStatus.All), Is.EqualTo(services));
            Assert.That(Match(LinuxServiceStatus.Running), Is.EqualTo(new[] { running }));
            Assert.That(Match(LinuxServiceStatus.NotRunning), Is.EqualTo(new[] { exited, failed }));
            Assert.That(Match(LinuxServiceStatus.Failed), Is.EqualTo(new[] { failed }));
        });
    }

    [Test]
    public void ParsesPendingJobsAndReportsPartialOutput()
    {
        var result = LinuxServiceInventory.ParseJobs("17 worker.service start running\n18 default.target start waiting\nunexpected");
        Assert.Multiple(() =>
        {
            Assert.That(result.Jobs, Is.EqualTo(new LinuxServiceJob[]
            {
                new(17, "worker.service", "start", "running"),
                new(18, "default.target", "start", "waiting")
            }));
            Assert.That(result.Error, Is.Not.Null);
            Assert.That(LinuxServiceInventory.ParseJobs("").Jobs, Is.Empty);
        });
    }

    [Test]
    public void PendingJobsPreserveTheBoundedPrefixWhenOutputExceedsTheLimit()
    {
        var output = string.Join('\n', Enumerable.Range(1, 4097).Select(id => $"{id} worker.service start waiting"));
        var result = LinuxServiceInventory.ParseJobs(output);

        Assert.That(result.Error, Is.EqualTo("Too many queued jobs"));
        Assert.That(result.Jobs, Has.Count.EqualTo(4096));
        Assert.That(result.Jobs[0], Is.EqualTo(new LinuxServiceJob(1, "worker.service", "start", "waiting")));
        Assert.That(result.Jobs[^1].Id, Is.EqualTo(4096));
    }

    [Test]
    public void StartupUnitFilesRetainActivationTypesAndReportedEnablement()
    {
        const string json = """
            [{"unit_file":"worker.socket","state":"enabled"},
             {"unit_file":"worker.timer","state":"disabled"},
             {"unit_file":"worker.service","state":"static"}]
            """;
        var startup = LinuxServiceInventory.ParseUnitFiles(json);
        var services = LinuxServiceInventory.Merge(new LinuxServiceInventoryResult([], null), json);
        Assert.Multiple(() =>
        {
            Assert.That(startup.Error, Is.Null);
            Assert.That(startup.Units, Is.EqualTo(new LinuxStartupUnit[]
            {
                new("worker.service", "static"), new("worker.socket", "enabled"), new("worker.timer", "disabled")
            }));
            Assert.That(services.Services.Select(service => service.Unit), Is.EqualTo(new[] { "worker.service" }));
        });
    }

    [Test]
    public void AttachesMainProcessOnlyToItsVerifiedUnitAndLifetime()
    {
        var proc = Directory.CreateTempSubdirectory();
        try
        {
            var pid = proc.CreateSubdirectory("42").FullName;
            var fields = Enumerable.Repeat("0", 22).ToArray();
            fields[0] = "S";
            fields[19] = "154";
            File.WriteAllText(Path.Combine(pid, "stat"), $"42 (worker with spaces) {string.Join(" ", fields)}");
            File.WriteAllText(Path.Combine(pid, "cgroup"), "0::/system.slice/worker.service/child\n");
            var result = LinuxServiceInventory.ParseMainProcesses("""
                Id=worker.service
                MainPID=42
                ControlGroup=/system.slice/worker.service

                Id=unrelated.service
                MainPID=42
                ControlGroup=/system.slice/work

                Id=dead.service
                MainPID=43
                ControlGroup=/system.slice/dead.service
                """, proc.FullName, ticksPerSecond: 100);
            Assert.That(result.Keys, Is.EqualTo(new[] { "worker.service" }));
            Assert.That(result["worker.service"],
                Is.EqualTo(new ProcessLifetimeIdentity(42, 1_540_000, ProcessLifetimeDomain.UnixMicroseconds)));
        }
        finally { proc.Delete(recursive: true); }
    }

    [Test]
    public async Task InventoryBatchesActiveUnitsAndKeepsVerifiedIdentityWhenALaterBatchFails()
    {
        var proc = Directory.CreateTempSubdirectory("lnxmon-service-inventory-");
        try
        {
            var directory = proc.CreateSubdirectory("42").FullName;
            var fields = Enumerable.Repeat("0", 22).ToArray();
            fields[0] = "S";
            fields[19] = "154";
            File.WriteAllText(Path.Combine(directory, "stat"), $"42 (fixture) {string.Join(" ", fields)}");
            File.WriteAllText(Path.Combine(directory, "cgroup"), "0::/system.slice/unit-00.service");

            var live = System.Text.Json.JsonSerializer.Serialize(Enumerable.Range(0, 65).Select(index =>
                new { unit = $"unit-{index:00}.service", load = "loaded", active = "active", sub = "running" })
                .Append(new { unit = "idle.service", load = "loaded", active = "inactive", sub = "dead" }));
            var batches = new List<string[]>();
            var result = await LinuxServiceInventory.ReadInventoryAsync((arguments, _) =>
            {
                if (arguments[0] == "list-units") return Task.FromResult<(string?, string?)>((live, null));
                if (arguments[0] == "list-unit-files") return Task.FromResult<(string?, string?)>((
                    """
                    [{"unit_file":"unit-00.service","state":"enabled"},{"unit_file":"installed.service","state":"disabled"}]
                    """, null));
                batches.Add(arguments.Skip(3).ToArray());
                return batches.Count == 1
                    ? Task.FromResult<(string?, string?)>(("Id=unit-00.service\nMainPID=42\nControlGroup=/system.slice/unit-00.service", null))
                    : Task.FromResult<(string?, string?)>((null, "fixture lookup failed"));
            }, CancellationToken.None, proc.FullName, ticksPerSecond: 100);

            Assert.That(batches.Select(batch => batch.Length), Is.EqualTo(new[] { 64, 1 }));
            Assert.That(batches.SelectMany(batch => batch), Does.Not.Contain("idle.service"));
            Assert.That(result.Services.Select(service => service.Unit), Does.Contain("installed.service"));
            var verified = result.Services.Single(service => service.Unit == "unit-00.service");
            Assert.That(verified.Enablement, Is.EqualTo("enabled"));
            Assert.That(verified.MainProcess,
                Is.EqualTo(new ProcessLifetimeIdentity(42, 1_540_000, ProcessLifetimeDomain.UnixMicroseconds)));
            Assert.That(result.Services.Count(service => service.MainProcess is not null), Is.EqualTo(1));
        }
        finally
        {
            proc.Delete(recursive: true);
        }
    }

    [TestCase("worker.service", true)]
    [TestCase("worker@instance.service", true)]
    [TestCase("worker@.service", false)]
    [TestCase("worker*.service", false)]
    [TestCase("worker.timer", false)]
    public void AllowsOnlyExactInstantiatedServiceNames(string unit, bool allowed) =>
        Assert.That(LinuxServiceInventory.IsControllableUnit(unit), Is.EqualTo(allowed));

    [Test]
    public void ParsesSystemd249ServiceRowsAndPrioritizesFailures()
    {
        const string json = """
            [
              {"unit":"idle.service","load":"loaded","active":"inactive","sub":"dead","description":"Idle"},
              {"unit":"work.service","load":"loaded","active":"active","sub":"running","description":"Work"},
              {"unit":"bad.service","load":"loaded","active":"failed","sub":"failed","description":"Failed service"},
              {"unit":"timer.timer","load":"loaded","active":"active","sub":"waiting","description":"Timer"}
            ]
            """;
        var result = LinuxServiceInventory.Parse(json);
        Assert.Multiple(() =>
        {
            Assert.That(result.Available, Is.True);
            Assert.That(result.Services.Select(service => service.Unit), Is.EqualTo(new[]
                { "bad.service", "work.service", "idle.service" }));
            Assert.That(result.Services[1].Sub, Is.EqualTo("running"));
        });
    }

    [Test]
    public void InvalidResponseIsReportedUnavailable()
    {
        Assert.Multiple(() =>
        {
            Assert.That(LinuxServiceInventory.Parse("not json").Available, Is.False);
            Assert.That(LinuxServiceInventory.Parse("{}").Available, Is.False);
        });
    }

    [Test]
    public void InstalledUnitsMergeWithRuntimeStatesAndIncludeTemplates()
    {
        var live = LinuxServiceInventory.Parse("""
            [{"unit":"work.service","load":"loaded","active":"active","sub":"running","description":"Worker"}]
            """);
        const string files = """
            [{"unit_file":"work.service","state":"enabled","vendor_preset":"enabled"},
             {"unit_file":"idle.service","state":"disabled","vendor_preset":"disabled"},
             {"unit_file":"worker@.service","state":"static","vendor_preset":null}]
            """;
        var result = LinuxServiceInventory.Merge(live, files);
        Assert.Multiple(() =>
        {
            Assert.That(result.Available, Is.True);
            Assert.That(result.Warning, Is.Null);
            Assert.That(result.Services, Has.Count.EqualTo(3));
            Assert.That(result.Services.Single(service => service.Unit == "work.service").Enablement, Is.EqualTo("enabled"));
            Assert.That(result.Services.Single(service => service.Unit == "idle.service").Active, Is.EqualTo("not loaded"));
            Assert.That(result.Services.Single(service => service.Unit == "worker@.service").Enablement, Is.EqualTo("static"));
        });
    }

    [Test]
    public void MissingInstalledListPreservesLiveUnitsWithPartialStatus()
    {
        var live = LinuxServiceInventory.Parse("""
            [{"unit":"work.service","load":"loaded","active":"active","sub":"running","description":"Worker"}]
            """);
        var result = LinuxServiceInventory.Merge(live, null, "unit-file query failed");
        Assert.Multiple(() =>
        {
            Assert.That(result.Available, Is.True);
            Assert.That(result.Warning, Is.EqualTo("unit-file query failed"));
            Assert.That(result.Services, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void MissingRuntimeListPreservesInstalledUnitsWithUnknownState()
    {
        var live = new LinuxServiceInventoryResult([], "runtime query failed");
        var result = LinuxServiceInventory.Merge(live, """
            [{"unit_file":"work.service","state":"enabled","vendor_preset":null}]
            """);
        Assert.Multiple(() =>
        {
            Assert.That(result.Available, Is.True);
            Assert.That(result.Warning, Is.EqualTo("runtime query failed"));
            Assert.That(result.Services.Single().Active, Is.EqualTo("unknown"));
        });
    }
}
