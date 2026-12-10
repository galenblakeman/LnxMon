using System.Text.Json;
using MonCore.Linux;

internal static class LiveTools
{
    private static readonly ToolParameter Pid = Integer("pid", 1, int.MaxValue);
    private static readonly ToolParameter Token = Integer("expectedStartToken", 0, long.MaxValue);
    private static readonly ToolParameter Domain = new("expectedDomain", "string", Choices: ["UnixMicroseconds"]);
    private static readonly ToolParameter Limit = Integer("limit", 1, 200);

    public static Tool[] Catalog(RecentSamples recent) =>
    [
        new("get_system_snapshot", "Sample Linux CPU, memory, selected disks, network and GPU.", [],
            async (_, ct) =>
            {
                var window = await recent.SampleAsync(1, ct);
                return new { System = LinuxLiveReports.Resources(window.Latest), Error = window.Error?.ToString() };
            }),
        new("get_hardware_info", "Inspect the processor, memory and monitored devices.", [],
            async (_, ct) => LinuxLiveReports.Hardware((await LinuxLiveReports.SampleAsync(0, ct)).Latest)),
        new("get_monitored_devices", "List available disk, network interface and GPU identifiers.", [],
            async (_, ct) => LinuxLiveReports.Devices(await LinuxLiveReports.SampleAsync(0, ct))),
        new("list_processes", "Rank observed Linux processes. CPU is percent of the whole machine.",
            [new("sort", "string", Choices: ["cpu", "memory", "io", "gpu", "threads"]),
                new("filter", "string", MaxLength: 256), Limit],
            async (a, ct) =>
            {
                var window = await recent.SampleAsync(1, ct);
                var sample = window.Latest;
                return new
                {
                    sample.Timestamp, sample.IsGap, sample.UnavailableProcesses, ObservedProcesses = sample.Processes.Count,
                    Processes = LinuxLiveReports.Processes(sample, a.String("sort") ?? "cpu", a.Int("limit") ?? 20,
                        a.String("filter"))
                };
            }),
        new("get_process_details", "Look up an observed PID, optionally requiring the matching start token and domain.",
            [Pid with { Required = true }, Token, Domain],
            async (a, ct) =>
            {
                var (pid, token, domain) = Identity(a);
                var window = await recent.SampleAsync(1, ct);
                var sample = window.Latest;
                var process = LinuxLiveReports.FindProcess(sample, pid!.Value, token, domain);
                return new { sample.Timestamp, sample.UnavailableProcesses, Found = process is not null, Process = process };
            }),
        new("sample_performance", "Collect a bounded 1–60 second performance window with optional exact process identity.",
            [Integer("durationSeconds", 1, 60), Integer("outputIntervalSeconds", 1, 10), Pid, Token, Domain],
            async (a, ct) =>
            {
                var (pid, token, domain) = Identity(a);
                var duration = a.Int("durationSeconds") ?? 10;
                var interval = a.Int("outputIntervalSeconds") ?? 1;
                if (duration % interval != 0) throw new ArgumentException("outputIntervalSeconds must divide durationSeconds.");

                var window = await recent.SampleAsync(duration, ct);
                var first = window.Samples[0];
                var baseline = pid is { } id ? LinuxLiveReports.FindProcess(first, id, token, domain) : null;
                return new
                {
                    StartedAt = first.Timestamp, EndedAt = window.Latest.Timestamp,
                    RequestedSeconds = duration, OutputIntervalSeconds = interval,
                    ObservedSeconds = window.Samples.Sum(sample => sample.IntervalSeconds),
                    Error = window.Error?.ToString(),
                    Samples = window.Samples.Skip(1).Where((_, index) => (index + 1) % interval == 0)
                        .Select(sample => new
                        {
                            System = LinuxLiveReports.Resources(sample),
                            Process = baseline is null ? null :
                                LinuxLiveReports.FindProcess(sample, baseline.Pid, baseline.StartToken, baseline.Domain)
                        }).ToArray()
                };
            }),
        new("get_performance_history", "Read up to 120 seconds of retained samples from this MCP connection.",
            [Integer("seconds", 1, 120), Integer("top", 1, 20),
                new("endUtc", "string", MaxLength: 40), new("sort", "string", Choices: ["cpu", "memory", "io", "gpu", "threads"]),
                Pid, Token, Domain],
            (a, _) =>
            {
                var (pid, token, domain) = Identity(a);
                if (pid is not null && token is null)
                    throw new ArgumentException("For retained history, provide pid with its expectedStartToken and expectedDomain.");
                var end = a.String("endUtc") is { } text ? LinuxSavedReports.ParseInstant(text) : DateTimeOffset.UtcNow;
                return Task.FromResult(recent.Report(a.Int("seconds") ?? 120, end, a.String("sort") ?? "cpu",
                    a.Int("top") ?? 5, pid, token, domain));
            }),
        new("list_services", "List observed systemd services from the system or current-user manager.",
            [new("user", "boolean"), new("filter", "string", MaxLength: 256), Limit],
            async (a, ct) =>
            {
                var user = a.Bool("user");
                var result = await LinuxServiceInventory.ReadAsync(user, ct);
                var filter = a.String("filter") ?? "";
                var matches = result.Services.Where(service => service.Unit.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                    service.Description.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
                return new
                {
                    Scope = user ? "user" : "system", result.Available, result.Error, result.Warning,
                    Matched = matches.Length, Services = matches.Take(a.Int("limit") ?? 50).ToArray()
                };
            }),
        new("get_usage", "Collect app CPU, I/O and GPU usage over a fresh 1–60 second window.",
            [Integer("durationSeconds", 1, 60), Limit, new("filter", "string", MaxLength: 256)],
            async (a, ct) => LinuxLiveReports.Usage(await recent.SampleAsync(a.Int("durationSeconds") ?? 5, ct),
                a.Int("limit") ?? 20, a.String("filter"))),
        new("get_process_network_traffic", "Sample attributable Linux TCP bytes and rates. Coverage and rates can be unavailable.",
            [Pid, Token, Domain, Limit, new("sort", "string", Choices: ["receive", "send", "received", "sent"]),
                Integer("durationSeconds", 1, 60)],
            async (a, ct) =>
            {
                var (pid, token, domain) = Identity(a);
                var window = await LinuxLiveReports.SampleAsync(a.Int("durationSeconds") ?? 5, ct, processTraffic: true);
                return LinuxLiveReports.Traffic(window, a.String("sort") ?? "receive", a.Int("limit") ?? 20,
                    pid, token, domain);
            }),
        new("get_network_connections", "Observe owned TCP and UDP sockets. Addresses and ports require includeEndpoints.",
            [Pid, Token, Domain, Limit, new("includeEndpoints", "boolean")],
            async (a, ct) =>
            {
                var (pid, token, domain) = Identity(a);
                var window = await LinuxLiveReports.SampleAsync(0, ct, connections: true);
                return LinuxLiveReports.Connections(window, a.Int("limit") ?? 50, a.Bool("includeEndpoints"),
                    pid, token, domain);
            })
    ];

    private static (int? Pid, long? Token, string? Domain) Identity(ToolArguments a)
    {
        var pid = a.Int("pid");
        var token = a.Long("expectedStartToken");
        var domain = a.String("expectedDomain");
        if ((token is null) != (domain is null) || (token is not null && pid is null))
            throw new ArgumentException("Provide expectedStartToken and expectedDomain together with pid.");
        return (pid, token, domain);
    }

    private static ToolParameter Integer(string name, long min, long max) => new(name, "integer", min, max);
}

internal sealed record Tool(string Name, string Description, ToolParameter[] Parameters,
    Func<ToolArguments, CancellationToken, Task<object>> Invoke, bool ReadOnly = true)
{
    public object Definition() => new
    {
        Name, Description,
        InputSchema = new
        {
            Type = "object",
            Properties = Parameters.ToDictionary(parameter => parameter.Name, parameter => parameter.Schema()),
            Required = Parameters.Where(parameter => parameter.Required).Select(parameter => parameter.Name).ToArray(),
            AdditionalProperties = false
        },
        Annotations = new { ReadOnlyHint = ReadOnly, DestructiveHint = false, OpenWorldHint = false }
    };
}

internal sealed record ToolParameter(string Name, string Type, long? Minimum = null, long? Maximum = null,
    int? MaxLength = null, string[]? Choices = null, bool Required = false, int? MaxItems = null)
{
    public Dictionary<string, object> Schema()
    {
        var schema = new Dictionary<string, object> { ["type"] = Type };
        if (Minimum is { } minimum) schema["minimum"] = minimum;
        if (Maximum is { } maximum) schema["maximum"] = maximum;
        if (MaxLength is { } maxLength) schema["maxLength"] = maxLength;
        if (MaxItems is { } maximumItems)
        {
            schema["minItems"] = 1;
            schema["maxItems"] = maximumItems;
            schema["uniqueItems"] = true;
            schema["items"] = new { type = "string", @enum = Choices };
        }
        else if (Choices is not null) schema["enum"] = Choices;
        return schema;
    }

    public bool Accepts(JsonElement value) => Type switch
    {
        "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) &&
            number >= Minimum && number <= Maximum,
        "string" => value.ValueKind == JsonValueKind.String && value.GetString() is { } text &&
            (MaxLength is null || text.Length <= MaxLength) && (Choices is null || Choices.Contains(text)),
        "array" => value.ValueKind == JsonValueKind.Array && value.GetArrayLength() >= 1 &&
            value.GetArrayLength() <= MaxItems && value.EnumerateArray().All(item =>
                item.ValueKind == JsonValueKind.String && (Choices is null || Choices.Contains(item.GetString()))),
        "number" => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var measurement) && double.IsFinite(measurement),
        "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        _ => false
    };
}

internal sealed class ToolArguments
{
    private readonly Dictionary<string, JsonElement> _values = new(StringComparer.Ordinal);

    public ToolArguments(JsonElement arguments, ToolParameter[] parameters)
    {
        if (arguments.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in arguments.EnumerateObject())
            {
                var parameter = parameters.FirstOrDefault(parameter => parameter.Name == property.Name);
                if (parameter is null || !parameter.Accepts(property.Value) || !_values.TryAdd(property.Name, property.Value))
                    throw new ArgumentException($"Invalid argument '{property.Name}'.");
            }
        }
        else if (arguments.ValueKind != JsonValueKind.Undefined)
            throw new ArgumentException("Tool arguments must be an object.");

        foreach (var parameter in parameters.Where(parameter => parameter.Required))
        {
            if (!_values.ContainsKey(parameter.Name)) throw new ArgumentException($"Missing argument '{parameter.Name}'.");
        }
    }

    public IEnumerable<string> Strings(string name) => _values[name].EnumerateArray().Select(value => value.GetString()!);
    public double Double(string name) => _values[name].GetDouble();
    public double? OptionalDouble(string name) => _values.TryGetValue(name, out var value) ? value.GetDouble() : null;
    public int? Int(string name) => (int?)Long(name);
    public long? Long(string name) => _values.TryGetValue(name, out var value) ? value.GetInt64() : null;
    public string? String(string name) => _values.TryGetValue(name, out var value) ? value.GetString() : null;
    public bool Bool(string name) => OptionalBool(name) ?? false;
    public bool? OptionalBool(string name) => _values.TryGetValue(name, out var value) ? value.GetBoolean() : null;
}
