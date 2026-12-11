using MonCore.Linux;
using MonCore.Monitoring;

internal static class SavedTools
{
    private static readonly ToolParameter Start = new("startUtc", "string", MaxLength: 40, Required: true);
    private static readonly ToolParameter End = Start with { Name = "endUtc" };
    private static readonly ToolParameter Path = new("filePath", "string", MaxLength: 4096);
    private static readonly ToolParameter Offset = new("offset", "integer", 0, 100_000);
    private static readonly ToolParameter Limit = new("limit", "integer", 1, 30);
    private static readonly ToolParameter Top = new("top", "integer", 1, 5);

    public static Tool[] Catalog(RecentSamples recent) =>
    [
        new("get_usage_history", "Summarize up to 35 inclusive calendar days of desktop Usage.",
            [new("startDate", "string", MaxLength: 10, Required: true),
                new("endDate", "string", MaxLength: 10, Required: true), Path, new("limit", "integer", 1, 200),
                LiveTools.UsageSort, new("filter", "string", MaxLength: 256)],
            (a, ct) => LinuxSavedReports.UsageAsync(LinuxSavedReports.ParseDate(a.String("startDate")!),
                LinuxSavedReports.ParseDate(a.String("endDate")!), a.Int("limit") ?? 20, ct, OptionalPath(a),
                a.String("filter"), a.String("sort") ?? "cpu-time")),
        new("get_recorder_status", "Report saved desktop trend coverage and recency.", [Path],
            (a, ct) => LinuxSavedReports.RecorderStatusAsync(OptionalPath(a), ct)),
        new("get_resource_trend_summary", "Summarize up to seven days of saved desktop resource trend minutes.",
            [Start, End, Path, new("metrics", "array", Choices: Enum.GetNames<ResourceTrendMetric>(), Required: true, MaxItems: 16)],
            (a, ct) => LinuxSavedReports.TrendAsync(Instant(a, "startUtc"), Instant(a, "endUtc"),
                LinuxSavedReports.ParseMetrics(string.Join(',', a.Strings("metrics"))), ct, OptionalPath(a))),
        new("get_resource_trends", "Read one saved resource metric with whole-window coverage and paged minute points.",
            [new("metric", "string", Choices: Enum.GetNames<ResourceTrendMetric>(), Required: true),
                new("hours", "integer", 1, 168), End with { Required = false },
                End with { Name = "beforeUtc", Required = false }, Limit with { Maximum = 240 }, Path],
            (a, ct) => LinuxSavedReports.TrendPageAsync(Enum.Parse<ResourceTrendMetric>(a.String("metric")!, true),
                a.Int("hours") ?? 24, OptionalInstant(a, "endUtc"), OptionalInstant(a, "beforeUtc"),
                a.Int("limit") ?? 120, ct, OptionalPath(a))),
        new("get_detailed_history", "Read a page of resource and process samples from the desktop checkpoint.",
            [Start, End, Path, Offset, Limit, Top, new("sort", "string", Choices: ["cpu", "memory", "io", "gpu", "threads"]),
                new("metric", "string", MaxLength: 32)],
            (a, _) =>
            {
                var metric = HistoryMetric(a.String("metric"));
                return Task.FromResult(LinuxSavedReports.DetailedHistory(Instant(a, "startUtc"), Instant(a, "endUtc"),
                    a.String("sort") ?? HistorySort(metric), a.Int("offset") ?? 0, a.Int("limit") ?? 20,
                    a.Int("top") ?? 5, OptionalPath(a), metric: metric));
            }),
        new("list_incident_bundles", "List saved incidents in the desktop capture folder or an explicit directory.",
            [new("folder", "string", MaxLength: 4096), new("limit", "integer", 1, 200), new("automaticOnly", "boolean")],
            (a, _) => Task.FromResult(LinuxSavedReports.ListIncidents(a.String("folder"), a.Int("limit") ?? 20,
                a.Bool("automaticOnly")))),
        new("read_incident_bundle", "Read a page of resource and process samples from a saved .lnxincident file.",
            [Path with { Required = true }, Offset, Offset with { Name = "startIndex" },
                Limit with { Maximum = 120 }, Top with { Maximum = 10 },
                new("centerOnSelection", "boolean"), new("eventLimit", "integer", 1, 50),
                new("eventOffset", "integer", 0, int.MaxValue)],
            (a, _) =>
            {
                var offset = a.Int("offset");
                var start = a.Int("startIndex");
                if (offset is not null && start is not null)
                    throw new ArgumentException("Provide one of offset and startIndex.");
                var center = a.Bool("centerOnSelection");
                if (center && (offset is not null || start is not null))
                    throw new ArgumentException("Use centerOnSelection without offset or startIndex.");
                return Task.FromResult(LinuxSavedReports.Incident(a.String("filePath")!, start ?? offset ?? 0,
                    a.Int("limit") ?? (center ? 31 : 20), a.Int("top") ?? 5, centerOnSelection: center));
            }),
        new("compare_incident_bundles", "Compare coverage, selected readings and peaks in two saved incidents.",
            [Path with { Name = "firstPath", Required = true }, Path with { Name = "secondPath", Required = true },
                new("metric", "string", MaxLength: 32)],
            (a, _) => Task.FromResult(LinuxSavedReports.CompareIncidents(a.String("firstPath")!, a.String("secondPath")!,
                HistoryMetric(a.String("metric"))))),
        new("list_crashes", "Group retained Linux coredump and service watchdog records. Returns visible journal coverage.",
            [new("days", "integer", 1, 90), new("filter", "string", MaxLength: 256),
                new("limit", "integer", 1, 100)],
            (a, ct) => LinuxFailureJournal.ListAsync(a.Int("days") ?? 30, a.String("filter"), a.Int("limit") ?? 50, ct)),
        new("diagnose_system", "Summarize slowdown readings, structured crash or watchdog evidence, or a saved incident.",
            [new("symptom", "string", Choices: ["slow", "freeze", "crash"]), new("incidentUtc", "string", MaxLength: 40),
                new("incidentPath", "string", MaxLength: 4096), new("includeNames", "boolean"),
                new("captureFolder", "string", MaxLength: 4096), new("application", "string", MaxLength: 256)],
            (a, ct) =>
            {
                DateTimeOffset? time = a.String("incidentUtc") is { } instant ? LinuxSavedReports.ParseInstant(instant) : null;
                var symptom = a.String("symptom") ?? "slow";
                var incidentPath = a.String("incidentPath");
                var includeNames = a.OptionalBool("includeNames") ?? true;
                var captureFolder = a.String("captureFolder");
                var application = a.String("application");
                if (symptom != "slow")
                    return LinuxDiagnosis.FailureAsync(symptom, time, incidentPath, application, includeNames, ct,
                        captureFolder, recent.Near);
                if (!string.IsNullOrEmpty(application))
                    throw new ArgumentException("application applies to crash and freeze diagnosis.");
                return LinuxDiagnosis.SlowdownAsync(time, incidentPath, includeNames, ct, captureFolder,
                    time is { } center ? recent.Near(center) : null);
            }),
        new("record_incident", "Save one incident at an explicit new absolute path. A fixed recording takes 1–300 seconds; " +
            "A threshold enables a 1–3600 second deadline including follow-up and supports system, process, application, and systemd service metrics. " +
            "Confirm the requested recording with the user first. The file can contain process names and paths.",
            [Path with { Required = true }, new("durationSeconds", "integer", 1, 3600),
                new("metric", "string", MaxLength: 32), new("threshold", "number"), new("holdSeconds", "integer", 1, 300),
                new("target", "string", MaxLength: 512), new("user", "boolean")],
            (a, ct) =>
            {
                var path = a.String("filePath")!;
                var metric = a.String("metric") ?? "cpu";
                var duration = a.Int("durationSeconds");
                var target = a.String("target");
                var user = a.Bool("user");
                if (a.OptionalDouble("threshold") is { } threshold)
                    return LinuxHeadlessRecording.RecordAfterThresholdAsync(path, metric, threshold,
                        a.Int("holdSeconds") ?? 3, duration ?? 60, ct, target, user);
                if (target is not null || user)
                    throw new ArgumentException("target and user require a threshold rule.");
                return LinuxHeadlessRecording.RecordAsync(path, duration ?? 10, ct, metric);
            },
            ReadOnly: false)
    ];

    private static CaptureMetric? HistoryMetric(string? name)
    {
        if (name is null) return null;
        if (Enum.GetNames<CaptureMetric>().Contains(name, StringComparer.OrdinalIgnoreCase) &&
            Enum.Parse<CaptureMetric>(name, ignoreCase: true) is var metric &&
            (metric is CaptureMetric.Cpu or CaptureMetric.Memory or CaptureMetric.PrimaryDisk or CaptureMetric.SecondaryDisk
                or CaptureMetric.Network or CaptureMetric.Gpu or CaptureMetric.PrimaryDiskLatency or CaptureMetric.SecondaryDiskLatency
                || ThermalMetrics.IsThermal(metric)))
            return metric;
        return LinuxWatchOptions.ParseMetric(name);
    }

    private static string HistorySort(CaptureMetric? metric) => metric switch
    {
        CaptureMetric.Memory => "memory",
        CaptureMetric.PrimaryDisk or CaptureMetric.SecondaryDisk or CaptureMetric.PrimaryDiskLatency or
            CaptureMetric.SecondaryDiskLatency => "io",
        CaptureMetric.Gpu or CaptureMetric.GpuTemperature or CaptureMetric.GpuThermalLimited => "gpu",
        _ => "cpu"
    };

    private static DateTimeOffset? OptionalInstant(ToolArguments args, string key) =>
        args.String(key) is { } value ? LinuxSavedReports.ParseInstant(value) : null;

    private static DateTimeOffset Instant(ToolArguments args, string key) => LinuxSavedReports.ParseInstant(args.String(key)!);

    private static string? OptionalPath(ToolArguments args)
    {
        var path = args.String("filePath");
        if (path is not null && !System.IO.Path.IsPathFullyQualified(path))
            throw new ArgumentException("Provide an absolute local file path.");
        return path;
    }
}
