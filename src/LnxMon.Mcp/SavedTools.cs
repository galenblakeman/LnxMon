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

    public static readonly Tool[] Catalog =
    [
        new("get_usage_history", "Summarize up to 35 inclusive calendar days of desktop Usage.",
            [new("startDate", "string", MaxLength: 10, Required: true),
                new("endDate", "string", MaxLength: 10, Required: true), Path, new("limit", "integer", 1, 200)],
            (a, ct) => LinuxSavedReports.UsageAsync(LinuxSavedReports.ParseDate(a.String("startDate")!),
                LinuxSavedReports.ParseDate(a.String("endDate")!), a.Int("limit") ?? 20, ct, OptionalPath(a))),
        new("get_recorder_status", "Report saved desktop trend coverage and recency.", [Path],
            (a, ct) => LinuxSavedReports.RecorderStatusAsync(OptionalPath(a), ct)),
        new("get_resource_trend_summary", "Summarize up to seven days of saved desktop resource trend minutes.",
            [Start, End, Path, new("metrics", "array", Choices: Enum.GetNames<ResourceTrendMetric>(), Required: true, MaxItems: 16)],
            (a, ct) => LinuxSavedReports.TrendAsync(Instant(a, "startUtc"), Instant(a, "endUtc"),
                LinuxSavedReports.ParseMetrics(string.Join(',', a.Strings("metrics"))), ct, OptionalPath(a))),
        new("get_detailed_history", "Read a page of resource and process samples from the desktop checkpoint.",
            [Start, End, Path, Offset, Limit, Top, new("sort", "string", Choices: ["cpu", "memory", "io", "gpu", "threads"])],
            (a, _) => Task.FromResult(LinuxSavedReports.DetailedHistory(Instant(a, "startUtc"), Instant(a, "endUtc"),
                a.String("sort") ?? "cpu", a.Int("offset") ?? 0, a.Int("limit") ?? 20, a.Int("top") ?? 5, OptionalPath(a)))),
        new("list_incident_bundles", "List saved incidents in the desktop capture folder or an explicit directory.",
            [new("folder", "string", MaxLength: 4096), new("limit", "integer", 1, 200)],
            (a, _) => Task.FromResult(LinuxSavedReports.ListIncidents(a.String("folder"), a.Int("limit") ?? 20))),
        new("read_incident_bundle", "Read a page of resource and process samples from a saved .lnxincident file.",
            [Path with { Required = true }, Offset, Limit, Top],
            (a, _) => Task.FromResult(LinuxSavedReports.Incident(a.String("filePath")!, a.Int("offset") ?? 0,
                a.Int("limit") ?? 20, a.Int("top") ?? 5))),
        new("compare_incident_bundles", "Compare coverage, selected readings and peaks in two saved incidents.",
            [Path with { Name = "firstPath", Required = true }, Path with { Name = "secondPath", Required = true }],
            (a, _) => Task.FromResult(LinuxSavedReports.CompareIncidents(a.String("firstPath")!, a.String("secondPath")!))),
        new("diagnose_system", "Summarize evidence for a live slowdown, a past timestamp, or a saved incident.",
            [new("symptom", "string", Choices: ["slow"]), new("incidentUtc", "string", MaxLength: 40),
                new("incidentPath", "string", MaxLength: 4096), new("includeNames", "boolean")],
            (a, ct) => LinuxDiagnosis.SlowdownAsync(a.String("incidentUtc") is { } time ? LinuxSavedReports.ParseInstant(time) : null,
                a.String("incidentPath"), a.OptionalBool("includeNames") ?? true, ct)),
        new("record_incident", "Save one incident at an explicit new absolute path. A threshold enables a bounded wait and follow-up. " +
            "Confirm the requested recording with the user first. The file can contain process names and paths.",
            [Path with { Required = true }, new("durationSeconds", "integer", 1, 3600),
                new("metric", "string", MaxLength: 32), new("threshold", "number"), new("holdSeconds", "integer", 1, 300)],
            (a, ct) => a.OptionalDouble("threshold") is { } threshold
                ? LinuxHeadlessRecording.RecordAfterThresholdAsync(a.String("filePath")!, a.String("metric") ?? "cpu", threshold,
                    a.Int("holdSeconds") ?? 3, a.Int("durationSeconds") ?? 60, ct)
                : LinuxHeadlessRecording.RecordAsync(a.String("filePath")!, a.Int("durationSeconds") ?? 10, ct, a.String("metric") ?? "cpu"),
            ReadOnly: false)
    ];

    private static DateTimeOffset Instant(ToolArguments args, string key) => LinuxSavedReports.ParseInstant(args.String(key)!);

    private static string? OptionalPath(ToolArguments args)
    {
        var path = args.String("filePath");
        if (path is not null && !System.IO.Path.IsPathFullyQualified(path))
            throw new ArgumentException("Provide an absolute local file path.");
        return path;
    }
}
