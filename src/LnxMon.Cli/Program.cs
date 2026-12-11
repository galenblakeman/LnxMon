using System.Globalization;
using System.Reflection;
using System.Text.Json;
using MonCore.Linux;
using MonCore.Monitoring;

const string help = """
    Usage: lnxmon-cli [command] [options]
    Run with no arguments in a terminal to open the dashboard.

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

if ((args.Length == 0 && (Console.IsInputRedirected || Console.IsOutputRedirected)) ||
    (args.Length > 0 && args[^1] is "--help" or "-h"))
{
    Console.WriteLine(help);
    return 0;
}

if (args is ["--version"])
{
    Console.WriteLine(Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
    return 0;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stop.Cancel();
};

try
{
    var noColor = args.Contains("--no-color") || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));
    var ascii = args.Contains("--ascii") || Console.OutputEncoding.CodePage != 65001;
    args = Normalize(args.Where(arg => arg is not ("--no-color" or "--ascii")).ToArray());
    if (args.Length == 0 || (args[0] == "watch" && !args.Contains("--folder")))
    {
        if (Console.IsInputRedirected || Console.IsOutputRedirected ||
            string.Equals(Environment.GetEnvironmentVariable("TERM"), "dumb", StringComparison.Ordinal))
            throw new ArgumentException("Watch requires an interactive ANSI terminal.");
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("LnxMon CLI requires Linux.");
        await new TerminalDashboard(WatchOptions.Parse(args, !noColor, ascii)).RunAsync(stop.Token);
        return 0;
    }
    var command = args[0];
    string[] options = command switch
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
    var values = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var i = 1; i < args.Length; i++)
    {
        var key = args[i];
        if (key != "--format" && !options.Contains(key))
            throw new ArgumentException($"Unknown option '{key}' for {command}.");
        var value = key is "--user" or "--include-endpoints" or "--group" or "--grouped" or "--hide-names" or "--cli" or "--peak" ? "true" :
            ++i < args.Length && !args[i].StartsWith("--", StringComparison.Ordinal) && args[i].Length > 0
                ? args[i] : throw new ArgumentException($"Missing value for {key}.");
        if (!values.TryAdd(key, value)) throw new ArgumentException($"Duplicate option '{key}'.");
    }

    var format = values.GetValueOrDefault("--format", "table");
    if (format is not ("table" or "json" or "csv")) throw new ArgumentException("--format must be table, json or csv.");
    var sort = values.GetValueOrDefault("--sort", command == "traffic" ? "receive" : "cpu");
    if (command == "traffic" && sort is not ("receive" or "send" or "received" or "sent"))
        throw new ArgumentException("--sort must be receive, send, received or sent.");
    if (command != "traffic" && sort is not ("cpu" or "memory" or "io" or "gpu" or "threads"))
        throw new ArgumentException("--sort must be cpu, memory, io, gpu or threads.");
    var requestedTop = Number(values, "--top", command == "connections" ? 50 : 20, 1000, 0);
    var limit = requestedTop == 0 ? int.MaxValue : requestedTop;
    var grouped = values.ContainsKey("--group") || values.ContainsKey("--grouped");
    var thresholdRecord = command == "record" && values.ContainsKey("--threshold");
    var duration = thresholdRecord ? Number(values, "--duration", 60, 3600) :
        Number(values, "--duration", command is "usage" or "record" or "traffic" ? 5 : 1, 60);
    if (values.GetValueOrDefault("--symptom", "slow") != "slow") throw new ArgumentException("Supported symptom: slow.");
    if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("LnxMon CLI requires Linux.");

    var path = values.TryGetValue("--file", out var file) ? Path.GetFullPath(file) : null;
    if (values.ContainsKey("--cli") || values.ContainsKey("--record-directory"))
    {
        if (path is not null) throw new ArgumentException("Choose --file or a CLI recording directory.");
        var directory = Path.GetFullPath(values.GetValueOrDefault("--record-directory") ??
            LinuxUsageArchiveStore.StatePath("cli/recordings"));
        path = Path.Combine(directory, command == "trends" ? "cli-trends.json.gz" :
            $"cli-history-{LinuxUsageArchiveStore.ReadBootId()}.lnxincident");
    }
    string Required(string name) => values.TryGetValue(name, out var value) ? value :
        throw new ArgumentException($"{name} is required for {command}.");
    double Threshold() => double.TryParse(Required("--threshold"), NumberStyles.Float, CultureInfo.InvariantCulture, out var threshold)
        ? threshold : throw new ArgumentException("--threshold requires a number.");
    DateTimeOffset Instant(string name) => LinuxSavedReports.ParseInstant(Required(name));
    var offset = Number(values, "--offset", 0, 100_000, minimum: 0);

    object report;
    if (command == "usage-history")
        report = await LinuxSavedReports.UsageAsync(LinuxSavedReports.ParseDate(Required("--start")),
            LinuxSavedReports.ParseDate(Required("--end")), limit, stop.Token, path);
    else if (command == "trends")
    {
        var hours = Number(values, "--hours", 0, 168);
        if (hours != 0 && values.ContainsKey("--start")) throw new ArgumentException("Choose --hours or --start.");
        var now = DateTimeOffset.UtcNow;
        var end = hours != 0 && !values.ContainsKey("--end")
            ? new DateTimeOffset(now.UtcTicks - now.UtcTicks % TimeSpan.TicksPerMinute, TimeSpan.Zero) : Instant("--end");
        report = await LinuxSavedReports.TrendAsync(hours == 0 ? Instant("--start") : end.AddHours(-hours), end,
            LinuxSavedReports.ParseMetrics(Required("--metrics")), stop.Token, path,
            source: values.ContainsKey("--cli") || values.ContainsKey("--record-directory") ? "cliTrends" : "desktopTrends");
    }
    else if (command == "history")
        report = LinuxSavedReports.DetailedHistory(Instant("--start"), Instant("--end"), sort, offset, 20, 5, path,
            source: values.ContainsKey("--cli") || values.ContainsKey("--record-directory") ? "cliHistory" : "desktopHistory");
    else if (command == "incident")
    {
        if (new[] { "--offset", "--peak", "--index", "--at" }.Count(values.ContainsKey) > 1)
            throw new ArgumentException("Choose one incident selector.");
        report = LinuxSavedReports.Incident(path ?? Required("--file"), offset, 20, 5,
            values.ContainsKey("--index") ? Number(values, "--index", 0, 100_000, 0) : null,
            values.ContainsKey("--at") ? Instant("--at") : null, values.ContainsKey("--peak"));
    }
    else if (command == "compare")
        report = LinuxSavedReports.CompareIncidents(path ?? Required("--file"), Path.GetFullPath(Required("--second-file")));
    else if (thresholdRecord)
        report = await LinuxHeadlessRecording.RecordAfterThresholdAsync(path ?? Required("--file"),
            values.GetValueOrDefault("--metric", "cpu"), Threshold(), Number(values, "--hold-seconds", 3, 300), duration, stop.Token);
    else if (command == "record")
        report = await LinuxHeadlessRecording.RecordAsync(path ?? Required("--file"), duration, stop.Token,
            values.GetValueOrDefault("--metric", "cpu"));
    else if (command == "export")
    {
        var source = values.GetValueOrDefault("--source", "incident");
        if (source is not ("incident" or "history")) throw new ArgumentException("--source must be incident or history.");
        report = LinuxHeadlessRecording.ExportCsv(path ?? (source == "history" ? new LinuxLiveHistoryStore().Path : Required("--file")),
            Required("--output"), values.GetValueOrDefault("--kind", "resources"));
    }
    else if (command == "diagnose")
        report = await LinuxDiagnosis.SlowdownAsync(values.ContainsKey("--at") ? Instant("--at") : null, path,
            includeNames: !values.ContainsKey("--hide-names"), stop.Token);
    else if (command == "watch")
    {
        var watch = LinuxWatchOptions.Create(Path.GetFullPath(Required("--folder")), Required("--metric"), Threshold(),
            Number(values, "--hold-seconds", 3, 300), Number(values, "--maximum-seconds", 300, 3600),
            Number(values, "--max-captures", 1, 20));
        report = await LinuxIncidentWatch.RunAsync(watch, result => Console.Error.WriteLine($"Saved {result.LastFileName}"), stop.Token);
    }
    else if (command == "services")
    {
        var user = values.ContainsKey("--user");
        var services = await LinuxServiceInventory.ReadAsync(user, stop.Token);
        report = new { Scope = user ? "user" : "system", services.Available, services.Error,
            services.Warning, services.Services };
    }
    else
    {
        var devices = new SamplingOptions(PrimaryDrive: values.GetValueOrDefault("--disk"),
            SecondaryDrive: values.GetValueOrDefault("--secondary-disk"),
            NetworkInterfaceId: values.GetValueOrDefault("--interface")) { GpuDeviceId = values.GetValueOrDefault("--gpu") };
        var window = await LinuxLiveReports.SampleAsync(command is "hardware" or "connections" or "devices" ? 0 : duration,
            stop.Token, command == "connections", devices, processTraffic: command == "traffic");
        var sample = window.Latest;
        report = command switch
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

    var output = JsonSerializer.SerializeToElement(report, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    if (format == "json") Console.WriteLine(output.GetRawText());
    else if (format == "csv") ConsoleCsv.Write(output, Console.Out);
    else ConsoleTable.Write(output);
    return 0;
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    return 130;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException or TimeoutException or InvalidDataException or JsonException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

static int Number(Dictionary<string, string> values, string name, int fallback, int maximum, int minimum = 1)
{
    if (!values.TryGetValue(name, out var value)) return fallback;
    if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
        number >= minimum && number <= maximum) return number;
    throw new ArgumentException($"{name} must be an integer from {minimum} to {maximum}.");
}

static string[] Normalize(string[] arguments)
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
    for (var index = 1; index < normalized.Length; index += normalized[index] is "--include-endpoints" or "--user" or "--group" or "--grouped" or
        "--pinned-only" or "--traffic" or "--sensors" or "--no-save" or "--no-settings" or "--hide-names" or "--cli" or "--peak" ? 1 : 2)
    {
        normalized[index] = normalized[index] switch
        {
            "--output" when normalized[0] == "record" => "--file",
            "--disk2" => "--secondary-disk",
            "--start-date" => "--start",
            "--end-date" => "--end",
            "--start-utc" => "--start",
            "--end-utc" => "--end",
            "--metric" when normalized[0] == "trends" => "--metrics",
            "--incident-utc" when normalized[0] == "diagnose" => "--at",
            "--incident-file" when normalized[0] == "diagnose" => "--file",
            "--for" => "--hold-seconds",
            _ => normalized[index]
        };
    }
    return normalized;
}
