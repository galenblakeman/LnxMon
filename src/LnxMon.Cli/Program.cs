using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using MonCore.Linux;
using MonCore.Monitoring;

internal static class CliProgram
{
    private const string help = """
        Usage: lnxmon-cli [command] [options]
        Run with no arguments in a terminal to open the dashboard.

          collect      Record background resource trends until stopped
          watch        Open the terminal dashboard [--no-color] [--ascii]
                       --tab VIEW --sort SORT --top N --filter TEXT --group --pinned-only --apps-only
                       --settings PATH --no-save --no-settings --include-endpoints --traffic --sensors
                       --tab traffic opens Connections sorted by TCP receive rate and enables accounting.
                       --record-directory PATH --record-retention N --checkpoint-interval N
          snapshot     System readings and ranked processes
          processes    Ranked processes
          hardware     System and monitored device inventory
          devices      Available disk, interface and GPU identifiers
          services     Systemd service inventory (--user for the current user manager)
          connections  Observed TCP/UDP endpoints and coverage
          usage        App totals over the command's sampling window
          traffic      Observed TCP bytes and rates by process
          usage-history  Saved desktop Usage
          trends         Saved desktop resource trend summary
          history        Saved desktop checkpoint observations
          incident       Inspect a saved .lnxincident
          compare        Compare two saved incidents
          record         Sample and save a new incident
          export         Export resource or process rows from a saved incident
          incident watch  Save new incidents while a threshold holds
          diagnose       Summarize slowdown evidence

        All commands: --format table|json|csv
        snapshot:     --duration 1..60 --sort cpu|memory|io|gpu|threads --top 0..1000
                      --disk ID --secondary-disk ID --interface ID --gpu ID
        connections:  --top 0..1000 [--include-endpoints]
        usage:        --duration 1..60 --top 0..1000
        traffic:      --duration 1..60 --sort receive|send|received|sent --top 0..1000
        usage-history: --start YYYY-MM-DD --end YYYY-MM-DD --top 0..1000 [--file PATH]
        trends:       --start TIMESTAMP --end TIMESTAMP --metrics NAME[,NAME] [--file PATH]
                      Alternatively --hours 1..168 [--end TIMESTAMP]
        trends/history/export: --cli [--record-directory PATH] to read a CLI recording
        history:      --start TIMESTAMP --end TIMESTAMP [--offset N] [--file PATH]
        incident:     --file PATH [--offset N | --peak | --index N | --at TIMESTAMP]
        compare:      --file PATH --second-file PATH
        record:       --output PATH [--duration 1..60]
                      [--metric METRIC --threshold VALUE --for N --duration 1..3600]
        export:       --file PATH --output PATH [--kind resources|processes]
        incident watch PATH --metric METRIC --threshold VALUE
                      [--hold-seconds N] [--maximum-seconds N] [--max-captures N]
                      Metrics: cpu, memory, primary-disk, secondary-disk, network (Mbps), gpu
        diagnose:     [--symptom slow] [--at TIMESTAMP] [--file PATH] [--hide-names]
        """;

    private static readonly HashSet<string> Flags = new(StringComparer.Ordinal)
    {
        "--include-endpoints", "--user", "--group", "--grouped", "--pinned-only", "--traffic", "--sensors",
        "--no-save", "--no-settings", "--hide-names", "--cli", "--peak", "--apps-only"
    };

    private static readonly Dictionary<string, string> OptionAliases = new(StringComparer.Ordinal)
    {
        ["--disk2"] = "--secondary-disk",
        ["--start-date"] = "--start",
        ["--end-date"] = "--end",
        ["--start-utc"] = "--start",
        ["--end-utc"] = "--end",
        ["--for"] = "--hold-seconds"
    };

    private static int Main(string[] args) =>
        TryWriteStartupOutput(args) ? 0 : RunWithCancellationAsync(args).GetAwaiter().GetResult();

    private static async Task<int> RunWithCancellationAsync(string[] args)
    {
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };
        Console.CancelKeyPress += cancel;
        try { return await RunCommandAsync(args, stop.Token); }
        finally { Console.CancelKeyPress -= cancel; }
    }

    internal static Task<int> RunAsync(string[] args, CancellationToken token) =>
        TryWriteStartupOutput(args) ? Task.FromResult(0) : RunCommandAsync(args, token);

    private static bool TryWriteStartupOutput(string[] args)
    {
        if ((args.Length == 0 && (Console.IsInputRedirected || Console.IsOutputRedirected)) ||
            (args.Length > 0 && args[^1] is "--help" or "-h"))
        {
            Console.WriteLine(help);
            return true;
        }

        if (args is ["--version"])
        {
            Console.WriteLine(Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
            return true;
        }

        return false;
    }

    private static async Task<int> RunCommandAsync(string[] args, CancellationToken token)
    {
        try
        {
            await ExecuteAsync(args, token);
            return 0;
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return 130;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or TimeoutException or InvalidDataException or JsonException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    private static async Task ExecuteAsync(string[] args, CancellationToken token)
    {
        var noColor = args.Contains("--no-color") || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));
        var ascii = args.Contains("--ascii") || Console.OutputEncoding.CodePage != 65001;
        args = Normalize(args.Where(arg => arg is not ("--no-color" or "--ascii")).ToArray());
        if (args.Length == 0 || (args[0] == "watch" && !args.Contains("--folder")))
        {
            await RunWatchAsync(args, noColor, ascii, token);
            return;
        }
        if (args[0] == "collect")
        {
            if (args.Length != 1) throw new ArgumentException("collect takes no options.");
            if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Background collection requires Linux.");
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
            {
                context.Cancel = true;
                stop.Cancel();
            });
            await LinuxBackgroundCollection.RunAsync(stop.Token);
            return;
        }
        var command = args[0];
        var values = ParseOptions(command, args);
        var format = values.GetValueOrDefault("--format", "table");
        if (format is not ("table" or "json" or "csv")) throw new ArgumentException("--format must be table, json or csv.");
        var report = await CreateReportAsync(command, values, token);
        WriteReport(report, format);
    }

    private static async Task RunWatchAsync(string[] args, bool noColor, bool ascii, CancellationToken token)
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected ||
            string.Equals(Environment.GetEnvironmentVariable("TERM"), "dumb", StringComparison.Ordinal))
            throw new ArgumentException("Watch requires an interactive ANSI terminal.");
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("LnxMon CLI requires Linux.");
        await new TerminalDashboard(WatchOptions.Parse(args, !noColor, ascii)).RunAsync(token);
    }

    private static void WriteReport(object report, string format)
    {
        if (format == "json")
        {
            Console.WriteLine(JsonSerializer.Serialize(report, JsonSerializerOptions.Web));
            return;
        }

        var output = JsonSerializer.SerializeToElement(report, JsonSerializerOptions.Web);
        if (format == "csv") ConsoleCsv.Write(output, Console.Out);
        else ConsoleTable.Write(output);
    }

    private static Dictionary<string, string> ParseOptions(string command, string[] args)
    {
        string[] options = CommandOptions(command);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i++)
        {
            var key = args[i];
            if (key != "--format" && !options.Contains(key))
                throw new ArgumentException($"Unknown option '{key}' for {command}.");
            var value = Flags.Contains(key) ? "true" :
                ++i < args.Length && !args[i].StartsWith("--", StringComparison.Ordinal) && args[i].Length > 0
                    ? args[i] : throw new ArgumentException($"Missing value for {key}.");
            if (!values.TryAdd(key, value)) throw new ArgumentException($"Duplicate option '{key}'.");
        }

        return values;
    }

    private static string[] CommandOptions(string command) => command switch
    {
        "snapshot" => ["--duration", "--sort", "--top", "--disk", "--secondary-disk", "--interface", "--gpu", "--group", "--grouped", "--filter"],
        "services" => ["--user"],
        "connections" => ["--top", "--include-endpoints"],
        "usage" => ["--duration", "--top"],
        "traffic" => ["--duration", "--sort", "--top"],
        "hardware" or "devices" => [],
        "processes" => ["--duration", "--sort", "--top", "--filter", "--group", "--grouped"],
        "usage-history" => ["--start", "--end", "--top", "--file"],
        "trends" => ["--start", "--end", "--metrics", "--file", "--cli", "--record-directory", "--hours"],
        "history" => ["--start", "--end", "--offset", "--file", "--cli", "--record-directory"],
        "incident" => ["--offset", "--file", "--peak", "--index", "--at"],
        "compare" => ["--file", "--second-file"],
        "record" => ["--file", "--duration", "--threshold", "--metric", "--hold-seconds"],
        "export" => ["--file", "--output", "--kind", "--cli", "--record-directory", "--source"],
        "watch" => ["--folder", "--metric", "--threshold", "--hold-seconds", "--maximum-seconds", "--max-captures"],
        "diagnose" => ["--at", "--file", "--symptom", "--hide-names"],
        _ => throw new ArgumentException($"Unknown command '{command}'. See --help.")
    };

    private static async Task<object> CreateReportAsync(string command, Dictionary<string, string> values, CancellationToken token)
    {
        var sort = ReportSort(command, values);
        var requestedTop = Number(values, "--top", command == "connections" ? 50 : 20, 1000, 0);
        var limit = requestedTop == 0 ? int.MaxValue : requestedTop;
        var grouped = values.ContainsKey("--group") || values.ContainsKey("--grouped");
        var thresholdRecord = command == "record" && values.ContainsKey("--threshold");
        var duration = thresholdRecord ? Number(values, "--duration", 60, 3600) :
            Number(values, "--duration", command is "usage" or "record" or "traffic" ? 5 : 1, 60);
        if (values.GetValueOrDefault("--symptom", "slow") != "slow") throw new ArgumentException("Supported symptom: slow.");
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("LnxMon CLI requires Linux.");

        var path = ReportPath(command, values);
        string Require(string name) => Required(values, command, name);
        DateTimeOffset Instant(string name) => LinuxSavedReports.ParseInstant(Require(name));
        var offset = Number(values, "--offset", 0, 100_000, minimum: 0);

        if (command is "usage-history" or "trends" or "history" or "incident" or "compare")
            return await ReadSavedReportAsync(command, values, sort, limit, path, offset, token);

        if (command == "record")
            return await RecordIncidentAsync(values, path, thresholdRecord, duration, token);
        if (command == "export")
            return ExportReport(values, path);
        if (command == "diagnose")
            return await LinuxDiagnosis.SlowdownAsync(values.ContainsKey("--at") ? Instant("--at") : null, path,
                includeNames: !values.ContainsKey("--hide-names"), token);
        if (command == "watch")
            return await WatchIncidentsAsync(values, token);
        if (command == "services")
            return await ReadServicesAsync(values.ContainsKey("--user"), token);
        return await SampleReportAsync(command, values, sort, limit, grouped, duration, token);
    }

    private static Task<object> RecordIncidentAsync(Dictionary<string, string> values, string? path,
        bool thresholdRecord, int duration, CancellationToken token)
    {
        path ??= Required(values, "record", "--file");
        var metric = values.GetValueOrDefault("--metric", "cpu");
        return thresholdRecord
            ? LinuxHeadlessRecording.RecordAfterThresholdAsync(path, metric, Threshold(values, "record"),
                Number(values, "--hold-seconds", 3, 300), duration, token)
            : LinuxHeadlessRecording.RecordAsync(path, duration, token, metric);
    }

    private static async Task<object> WatchIncidentsAsync(Dictionary<string, string> values, CancellationToken token)
    {
        var folder = Path.GetFullPath(Required(values, "watch", "--folder"));
        var metric = Required(values, "watch", "--metric");
        var watch = LinuxWatchOptions.Create(folder, metric, Threshold(values, "watch"),
            Number(values, "--hold-seconds", 3, 300), Number(values, "--maximum-seconds", 300, 3600),
            Number(values, "--max-captures", 1, 20));
        return await LinuxIncidentWatch.RunAsync(watch, result => Console.Error.WriteLine($"Saved {result.LastFileName}"), token);
    }

    private static async Task<object> ReadServicesAsync(bool user, CancellationToken token)
    {
        var services = await LinuxServiceInventory.ReadAsync(user, token);
        return new { Scope = user ? "user" : "system", services.Available, services.Error,
            services.Warning, services.Services };
    }

    private static async Task<object> ReadSavedReportAsync(string command, Dictionary<string, string> values,
        string sort, int limit, string? path, int offset, CancellationToken token)
    {
        string Require(string name) => Required(values, command, name);
        DateTimeOffset Instant(string name) => LinuxSavedReports.ParseInstant(Require(name));
        var cliArchive = values.ContainsKey("--cli") || values.ContainsKey("--record-directory");

        if (command == "usage-history")
            return await LinuxSavedReports.UsageAsync(LinuxSavedReports.ParseDate(Require("--start")),
                LinuxSavedReports.ParseDate(Require("--end")), limit, token, path);
        if (command == "trends")
            return await ReadTrendsAsync(values, path, cliArchive, token);
        if (command == "history")
            return LinuxSavedReports.DetailedHistory(Instant("--start"), Instant("--end"), sort, offset, 20, 5, path,
                source: cliArchive ? "cliHistory" : "desktopHistory");
        if (command == "incident")
        {
            if (new[] { "--offset", "--peak", "--index", "--at" }.Count(values.ContainsKey) > 1)
                throw new ArgumentException("Choose one incident selector.");
            return LinuxSavedReports.Incident(path ?? Require("--file"), offset, 20, 5,
                values.ContainsKey("--index") ? Number(values, "--index", 0, 100_000, 0) : null,
                values.ContainsKey("--at") ? Instant("--at") : null, values.ContainsKey("--peak"));
        }
        return LinuxSavedReports.CompareIncidents(path ?? Require("--file"), Path.GetFullPath(Require("--second-file")));
    }

    private static Task<object> ReadTrendsAsync(Dictionary<string, string> values, string? path,
        bool cliArchive, CancellationToken token)
    {
        string Require(string name) => Required(values, "trends", name);
        DateTimeOffset Instant(string name) => LinuxSavedReports.ParseInstant(Require(name));
        var hours = Number(values, "--hours", 0, 168);
        if (hours != 0 && values.ContainsKey("--start")) throw new ArgumentException("Choose --hours or --start.");
        var now = DateTimeOffset.UtcNow;
        var end = hours != 0 && !values.ContainsKey("--end")
            ? new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero) : Instant("--end");
        return LinuxSavedReports.TrendAsync(hours == 0 ? Instant("--start") : end.AddHours(-hours), end,
            LinuxSavedReports.ParseMetrics(Require("--metrics")), token, path,
            source: cliArchive ? "cliTrends" : "desktopTrends");
    }

    private static async Task<object> SampleReportAsync(string command, Dictionary<string, string> values,
        string sort, int limit, bool grouped, int duration, CancellationToken token)
    {
        var devices = new SamplingOptions(PrimaryDrive: values.GetValueOrDefault("--disk"),
            SecondaryDrive: values.GetValueOrDefault("--secondary-disk"),
            NetworkInterfaceId: values.GetValueOrDefault("--interface")) { GpuDeviceId = values.GetValueOrDefault("--gpu") };
        var window = await LinuxLiveReports.SampleAsync(command is "hardware" or "connections" or "devices" ? 0 : duration,
            token, command == "connections", devices, processTraffic: command == "traffic");
        var sample = window.Latest;
        return command switch
        {
            "hardware" => LinuxLiveReports.Hardware(sample),
            "devices" => LinuxLiveReports.Devices(window),
            "connections" => LinuxLiveReports.Connections(window, limit, values.ContainsKey("--include-endpoints")),
            "usage" => LinuxLiveReports.Usage(window, limit),
            "traffic" => LinuxLiveReports.Traffic(window, sort, limit),
            "processes" => new
            {
                sample.Timestamp, sample.UnavailableProcesses, ObservedProcesses = sample.Processes.Count,
                Processes = LinuxLiveReports.Processes(sample, sort, limit, values.GetValueOrDefault("--filter"), grouped)
            },
            _ => new
            {
                System = LinuxLiveReports.Resources(sample), Error = window.Error?.ToString(),
                Processes = LinuxLiveReports.Processes(sample, sort, limit, values.GetValueOrDefault("--filter"), grouped)
            }
        };
    }

    private static object ExportReport(Dictionary<string, string> values, string? path)
    {
        var source = values.GetValueOrDefault("--source", "incident");
        if (source is not ("incident" or "history")) throw new ArgumentException("--source must be incident or history.");
        return LinuxHeadlessRecording.ExportCsv(path ?? (source == "history" ? new LinuxLiveHistoryStore().Path : Required(values, "export", "--file")),
            Required(values, "export", "--output"), values.GetValueOrDefault("--kind", "resources"));
    }

    private static double Threshold(Dictionary<string, string> values, string command) =>
        double.TryParse(Required(values, command, "--threshold"), NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold)
            ? threshold : throw new ArgumentException("--threshold requires a number.");

    private static string Required(Dictionary<string, string> values, string command, string name) =>
        values.TryGetValue(name, out var value) ? value :
            throw new ArgumentException($"{name} is required for {command}.");

    private static string ReportSort(string command, Dictionary<string, string> values)
    {
        var sort = values.GetValueOrDefault("--sort", command == "traffic" ? "receive" : "cpu");
        if (command == "traffic" && sort is not ("receive" or "send" or "received" or "sent"))
            throw new ArgumentException("--sort must be receive, send, received or sent.");
        if (command != "traffic" && sort is not ("cpu" or "memory" or "io" or "gpu" or "threads"))
            throw new ArgumentException("--sort must be cpu, memory, io, gpu or threads.");
        return sort;
    }

    private static string? ReportPath(string command, Dictionary<string, string> values)
    {
        var path = values.TryGetValue("--file", out var file) ? Path.GetFullPath(file) : null;
        if (values.ContainsKey("--cli") || values.ContainsKey("--record-directory"))
        {
            if (path is not null) throw new ArgumentException("Choose --file or a CLI recording directory.");
            var directory = Path.GetFullPath(values.GetValueOrDefault("--record-directory") ??
                LinuxUsageArchiveStore.StatePath("cli/recordings"));
            path = Path.Combine(directory, command == "trends" ? "cli-trends.json.gz" :
                $"cli-history-{LinuxUsageArchiveStore.ReadBootId()}.lnxincident");
        }
        return path;
    }

    private static int Number(Dictionary<string, string> values, string name, int fallback, int maximum, int minimum = 1)
    {
        if (!values.TryGetValue(name, out var value)) return fallback;
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
            number >= minimum && number <= maximum) return number;
        throw new ArgumentException($"{name} must be an integer from {minimum} to {maximum}.");
    }

    private static string[] Normalize(string[] arguments)
    {
        string[] normalized = arguments switch
        {
            ["incident", "inspect", var file, .. var rest] => ["incident", "--file", file, .. rest],
            ["incident", "compare", var first, var second, .. var rest] =>
                ["compare", "--file", first, "--second-file", second, .. rest],
            ["incident", "watch", var folder, .. var rest] => ["watch", "--folder", folder, .. rest],
            ["incident", "record", .. var rest] => ["record", .. rest],
            ["history", "investigate", .. var rest] => ["history", .. rest],
            ["history", "trends", .. var rest] => ["trends", .. rest],
            _ => arguments
        };
        if (normalized.Length == 0) return normalized;
        for (var index = 1; index < normalized.Length; index += Flags.Contains(normalized[index]) ? 1 : 2)
        {
            var option = normalized[index];
            normalized[index] = (normalized[0], option) switch
            {
                ("record", "--output") => "--file",
                ("trends", "--metric") => "--metrics",
                ("diagnose", "--incident-utc") => "--at",
                ("diagnose", "--incident-file") => "--file",
                _ => OptionAliases.GetValueOrDefault(option, option)
            };
        }
        return normalized;
    }
}
