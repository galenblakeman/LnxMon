using System.Text.Json;
using MonCore.Linux;
using MonCore.Monitoring;

internal static class LiveTools
{
    private static readonly ToolParameter Pid = Integer("pid", 1, int.MaxValue);
    private static readonly ToolParameter Token = new("expectedStartToken", "integer", 0, long.MaxValue, DecimalString: true);
    private static readonly ToolParameter Domain = new("expectedDomain", "string", Choices: ["UnixMicroseconds"]);
    private static readonly ToolParameter Limit = Integer("limit", 1, 200);

    internal static readonly ToolParameter UsageSort =
        new("sort", "string", Choices: ["cpu-time", "io", "gpu-time", "processes", "last-active"]);

    public static Tool[] Catalog(RecentSamples recent) =>
    [
        new("get_system_snapshot", "Sample Linux CPU, memory, selected disks, network and GPU.", [],
            async (_, ct) =>
            {
                var window = await recent.SampleAsync(1, ct);
                var sample = window.Latest;
                return new
                {
                    TimestampUtc = sample.Timestamp, sample.IntervalSeconds, sample.IsGap,
                    Status = sample.IsGap ? "unavailable" : "ok",
                    System = LinuxLiveReports.Resources(sample), Error = window.Error?.ToString()
                };
            }),
        new("get_hardware_info", "Inspect the processor, memory and monitored devices. Include hardware identifiers only on request.",
            [new("includeIdentifiers", "boolean")],
            async (a, ct) => LinuxLiveReports.Hardware((await LinuxLiveReports.SampleAsync(0, ct)).Latest,
                a.Bool("includeIdentifiers"))),
        new("get_monitored_devices", "List available disk, network interface and GPU identifiers.", [],
            async (_, ct) => LinuxLiveReports.Devices(await LinuxLiveReports.SampleAsync(0, ct))),
        new("get_live_resource_health", "Read Linux disk latency and available CPU, disk and GPU thermal sensors.",
            [new("disk", "string", MaxLength: 128)],
            async (a, ct) =>
            {
                var disk = a.String("disk");
                if (disk is not null && !LinuxHardwareInventory.Disks().Contains(disk, StringComparer.Ordinal))
                    throw new ArgumentException("Select a disk ID returned by get_monitored_devices.");
                var sample = (await LinuxLiveReports.SampleAsync(1, ct,
                    devices: new SamplingOptions(PrimaryDrive: disk))).Latest;
                return ResourceHealth(sample, disk);
            }),
        new("list_processes", "Rank observed Linux processes. CPU is percent of the whole machine.",
            [new("sort", "string", Choices: ["cpu", "memory", "io", "gpu", "threads", "handles"]),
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
                var status = process is not null ? "available" :
                    token is not null && sample.Processes.Any(item => item.ProcessId == pid) ? "identityMismatch" : "notObserved";
                return new { sample.Timestamp, sample.UnavailableProcesses, Status = status, Found = process is not null, Process = process };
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
                return PerformanceBuckets.Report(window, duration, interval, pid, token, domain);
            }),
        new("get_performance_history", "Read up to 120 seconds of retained samples from this MCP connection. " +
            "If truncated, pass nextBeforeUtc as beforeUtc and reuse endUtc and seconds.",
            [Integer("seconds", 1, 120), Integer("top", 1, 20),
                new("endUtc", "string", MaxLength: 40), new("beforeUtc", "string", MaxLength: 40),
                new("sort", "string", Choices: ["cpu", "memory", "io", "gpu", "threads", "handles"]),
                Pid, Token, Domain],
            (a, _) =>
            {
                var (pid, token, domain) = Identity(a);
                if (pid is not null && token is null)
                    throw new ArgumentException("For retained history, provide pid with its expectedStartToken and expectedDomain.");
                var end = a.String("endUtc") is { } text ? LinuxSavedReports.ParseInstant(text) : DateTimeOffset.UtcNow;
                DateTimeOffset? before = a.String("beforeUtc") is { } cursor ? LinuxSavedReports.ParseInstant(cursor) : null;
                return Task.FromResult(recent.Report(a.Int("seconds") ?? 120, end, before, a.String("sort") ?? "cpu",
                    a.Int("top") ?? 5, pid, token, domain));
            }),
        new("list_services", "List observed systemd services from the system or current-user manager.",
            [new("user", "boolean"), new("filter", "string", MaxLength: 256), Limit,
                new("sort", "string", Choices: ["cpu", "memory", "io", "name"]), new("includeWorkers", "boolean")],
            (a, ct) => ListServices(a, ct, LinuxServiceInventory.ReadAsync,
                (seconds, token) => recent.SampleAsync(seconds, token), LinuxServiceInventory.ReadUnifiedProcessGroup)),
        new("get_usage", "Collect app usage over a fresh 1–60 second window or read observed MCP session totals.",
            [Integer("durationSeconds", 1, 60), Limit, new("filter", "string", MaxLength: 256),
                UsageSort, new("scope", "string", Choices: ["window", "session"])],
            async (a, ct) =>
            {
                var limit = a.Int("limit") ?? 20;
                var filter = a.String("filter");
                var sort = a.String("sort") ?? "cpu-time";
                var duration = a.Int("durationSeconds");
                if (a.String("scope") == "session")
                {
                    if (duration is not null) throw new ArgumentException("durationSeconds requires window scope.");
                    return recent.Usage(limit, filter, sort);
                }
                return LinuxLiveReports.Usage(await recent.SampleAsync(duration ?? 5, ct), limit, filter, sort);
            }),
        new("get_process_network_traffic", "Sample attributable Linux TCP bytes and rates. Coverage and rates can be unavailable.",
            [Pid, Token, Domain, Limit, new("sort", "string", Choices: ["receive", "send", "received", "sent"]),
                Integer("durationSeconds", 1, 60)],
            async (a, ct) =>
            {
                var (pid, token, domain) = Identity(a);
                var window = await recent.SampleAsync(a.Int("durationSeconds") ?? 5, ct, processTraffic: true);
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

    internal static object ResourceHealth(MonitorSample sample, string? disk)
    {
        var resources = sample.Resources;
        var gpu = sample.IsGap ? null : resources.GpuThermals.FirstOrDefault();
        var latency = sample.IsGap ? null : resources.DiskResponseSeconds * 1000;
        var diskTemperature = sample.IsGap ? null : resources.DiskTemperatureCelsius;
        var cpuTemperature = sample.IsGap ? null : resources.CpuTemperature?.Celsius;
        return new
        {
            TimestampUtc = sample.Timestamp,
            Status = latency is null && diskTemperature is null && cpuTemperature is null &&
                gpu?.TemperatureCelsius is null ? "unavailable" : "ok",
            Disk = new { Id = disk ?? resources.DiskName, LatencyMilliseconds = latency,
                TemperatureCelsius = diskTemperature },
            Cpu = new { TemperatureCelsius = cpuTemperature, resources.CpuPerformanceLimitPercent },
            Gpu = gpu is null ? null : new { gpu.AdapterId, gpu.Name, gpu.TemperatureCelsius, gpu.WarningCelsius,
                WarningReached = gpu.TemperatureCelsius is { } temperature && gpu.WarningCelsius is { } warning
                    ? temperature >= warning : (bool?)null }
        };
    }

    internal static async Task<object> ListServices(ToolArguments a, CancellationToken ct,
        Func<bool, CancellationToken, Task<LinuxServiceInventoryResult>> readInventory,
        Func<int, CancellationToken, Task<LinuxLiveWindow>> sampleResources,
        Func<ProcessLifetimeIdentity, string?> readGroup)
    {
        var user = a.Bool("user");
        var result = await readInventory(user, ct);
        var filter = a.String("filter") ?? "";
        var sort = a.String("sort");
        var matches = result.Services.Where(service => service.Unit.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            service.Description.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        var workers = a.OptionalBool("includeWorkers");
        var sample = sort is "cpu" or "memory" or "io" || workers is not null;
        var window = sample && matches.Any(service => service.MainProcess is not null)
            ? await sampleResources(sort is "cpu" or "io" ? 5 : 1, ct) : null;
        var latest = window?.Latest.Processes.ToDictionary(process => process.Identity) ?? [];
        var groups = workers != false
            ? latest.Keys.ToDictionary(identity => identity, readGroup) : [];
        var membersByGroup = groups.Where(row => row.Value is not null)
            .SelectMany(row => GroupAndAncestors(row.Value!).Select(path => (Path: path, Identity: row.Key)))
            .ToLookup(row => row.Path, row => row.Identity, StringComparer.Ordinal);
        var intervals = window?.Samples.Skip(1).Where(reading => !reading.IsGap && reading.IntervalSeconds > 0)
            .Select(reading => (reading.IntervalSeconds, Processes: reading.Processes.ToDictionary(process => process.Identity)))
            .ToArray() ?? [];
        var rows = matches.Select(service =>
        {
            var main = service.MainProcess is { } identity ? latest.GetValueOrDefault(identity) : null;
            var root = main is not null ? groups.GetValueOrDefault(main.Identity) : null;
            // Match the manager's verified main-process cgroup and all descendants of this unit.
            var unitRoot = root is null ? null : ServiceGroupRoot(root, service.Unit);
            var members = unitRoot is not null ? membersByGroup[unitRoot].ToArray() :
                main is null ? [] : new[] { main.Identity };
            var current = members.Select(member => latest[member]).ToArray();
            var observations = intervals.Select(reading => (reading.IntervalSeconds,
                Processes: members.Select(member => reading.Processes.GetValueOrDefault(member)).OfType<ProcessUsage>().ToArray()))
                .ToArray();
            var metrics = current.Length == 0 ? null : new
            {
                Cpu = ObservedAverage(observations, process => process.ObservedCpuPercent),
                ResidentBytes = current.All(process => process.WorkingSetBytes is not null)
                    ? current.Sum(process => (double)process.WorkingSetBytes!.Value) : (double?)null,
                Io = ObservedAverage(observations, process => process.IoBytesPerSecond)
            };
            return new { Service = service, Current = current, WorkersAvailable = unitRoot is not null, Metrics = metrics };
        }).ToArray();
        var ordered = sort switch
        {
            "cpu" => rows.OrderByDescending(row => row.Metrics?.Cpu),
            "memory" => rows.OrderByDescending(row => row.Metrics?.ResidentBytes),
            "io" => rows.OrderByDescending(row => row.Metrics?.Io),
            "name" => rows.OrderBy(row => row.Service.Unit, StringComparer.OrdinalIgnoreCase),
            _ => rows.AsEnumerable()
        };
        return new
        {
            Scope = user ? "user" : "system", result.Available, result.Error, result.Warning,
            IncludeWorkers = workers ?? true, WorkersAvailable = rows.Any(row => row.WorkersAvailable),
            Matched = matches.Length, Services = ordered.Take(a.Int("limit") ?? 50).Select(row => new
            {
                row.Service.Unit, row.Service.Load, row.Service.Active, row.Service.Sub, row.Service.Description,
                row.Service.Enablement, row.Service.MainProcess,
                MetricsScope = row.WorkersAvailable ? "observedCgroupProcesses" : "mainProcess",
                row.WorkersAvailable,
                MetadataTruncated = row.Current.Length > 200,
                Workers = row.WorkersAvailable ? row.Current.Where(process => process.Identity != row.Service.MainProcess)
                    .Take(200).Select(LinuxLiveReports.Process).ToArray() : null,
                row.Metrics
            }).ToArray()
        };
    }

    private static IEnumerable<string> GroupAndAncestors(string path)
    {
        while (path.Length > 0)
        {
            yield return path;
            var separator = path.LastIndexOf('/');
            if (separator <= 0) yield break;
            path = path[..separator];
        }
    }

    private static string? ServiceGroupRoot(string path, string unit)
    {
        var parts = path.Split('/');
        var unitIndex = Array.LastIndexOf(parts, unit);
        return unitIndex > 0 ? string.Join('/', parts, 0, unitIndex + 1) : null;
    }

    private static double? ObservedAverage(
        IEnumerable<(double IntervalSeconds, ProcessUsage[] Processes)> observations,
        Func<ProcessUsage, double?> read)
    {
        var seconds = 0d;
        var total = 0d;
        foreach (var (interval, processes) in observations)
        {
            if (processes.Length == 0) continue;
            var values = processes.Select(read).ToArray();
            if (values.Any(value => value is null)) continue;
            seconds += interval;
            total += values.Sum()!.Value * interval;
        }
        return seconds > 0 ? total / seconds : null;
    }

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
    int? MaxLength = null, string[]? Choices = null, bool Required = false, int? MaxItems = null, bool DecimalString = false)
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
        return DecimalString
            ? new() { ["anyOf"] = new object[] { schema, new { type = "string", pattern = "^[0-9]{1,19}$" } } }
            : schema;
    }

    internal static bool TryInteger(JsonElement value, bool decimalString, out long number)
    {
        number = 0;
        return value.ValueKind == JsonValueKind.Number ? value.TryGetInt64(out number) :
            decimalString && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: >= 1 and <= 19 } text &&
            long.TryParse(text, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out number);
    }

    public bool Accepts(JsonElement value) => Type switch
    {
        "integer" => TryInteger(value, DecimalString, out var number) &&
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
    public long? Long(string name) => _values.TryGetValue(name, out var value) &&
        ToolParameter.TryInteger(value, decimalString: true, out var number) ? number : null;
    public string? String(string name) => _values.TryGetValue(name, out var value) ? value.GetString() : null;
    public bool Bool(string name) => OptionalBool(name) ?? false;
    public bool? OptionalBool(string name) => _values.TryGetValue(name, out var value) ? value.GetBoolean() : null;
}
