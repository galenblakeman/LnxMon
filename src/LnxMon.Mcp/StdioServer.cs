using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

internal sealed class StdioServer
{
    private const string LatestProtocol = "2025-11-25";
    private static readonly string[] Protocols = [LatestProtocol, "2025-06-18", "2025-03-26", "2024-11-05"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly WatchTools _watch = new();
    private readonly Tool[] _tools;
    private readonly string _version;

    public StdioServer(string version)
    {
        _version = version;
        var recent = new RecentSamples();
        _tools = [.. LiveTools.Catalog(recent), .. SavedTools.Catalog(recent), .. _watch.Catalog];
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, PendingCall> _calls = new(StringComparer.Ordinal);
    private bool _initialized;

    public async Task RunAsync(TextReader input, CancellationToken stopping)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        try
        {
            while (await input.ReadLineAsync(lifetime.Token) is { } line)
            {
                try
                {
                    using var document = JsonDocument.Parse(line);
                    Handle(document.RootElement, lifetime.Token);
                }
                catch (JsonException)
                {
                    Error(null, -32700, "Parse error.");
                }
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally
        {
            await lifetime.CancelAsync();
            Task[] pending;
            lock (_gate) pending = _calls.Values.Select(call => call.Task).ToArray();
            await Task.WhenAll(pending);
            await _watch.DisposeAsync();
        }
    }

    private void Handle(JsonElement message, CancellationToken stopping)
    {
        if (message.ValueKind != JsonValueKind.Object ||
            Field(message, "jsonrpc") is not { ValueKind: JsonValueKind.String } protocol || protocol.GetString() != "2.0" ||
            Field(message, "method") is not { ValueKind: JsonValueKind.String } method)
        {
            Error(null, -32600, "Invalid request.");
            return;
        }

        var id = Field(message, "id");
        var parameters = Field(message, "params");
        if (id.ValueKind == JsonValueKind.Undefined)
        {
            if (method.GetString() == "notifications/cancelled") CancelRequest(parameters);
            return;
        }

        if (id.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
        {
            Error(null, -32600, "Invalid request ID.");
            return;
        }

        switch (method.GetString())
        {
            case "initialize" when !_initialized:
                Initialize(id, parameters);
                break;
            case "ping":
                Result(id, new { });
                break;
            case "tools/list" when _initialized:
                Result(id, new { Tools = _tools.Select(tool => tool.Definition()).ToArray() });
                break;
            case "tools/call" when _initialized:
                StartCall(id.Clone(), parameters.Clone(), stopping);
                break;
            default:
                Error(id, -32601, "Method unavailable.");
                break;
        }
    }

    private void Initialize(JsonElement id, JsonElement parameters)
    {
        var requested = Field(parameters, "protocolVersion");
        if (requested.ValueKind != JsonValueKind.String)
        {
            Error(id, -32602, "protocolVersion is required.");
            return;
        }

        var version = requested.GetString();
        _initialized = true;
        Result(id, new
        {
            ProtocolVersion = Protocols.Contains(version) ? version : LatestProtocol,
            Capabilities = new { Tools = new { ListChanged = false } },
            ServerInfo = new { Name = "lnxmon", Version = _version }
        });
    }

    private void CancelRequest(JsonElement parameters)
    {
        var requestId = Field(parameters, "requestId");
        if (requestId.ValueKind is not (JsonValueKind.String or JsonValueKind.Number)) return;

        lock (_gate)
        {
            if (_calls.TryGetValue(requestId.GetRawText(), out var call)) call.Stop.Cancel();
        }
    }

    private void StartCall(JsonElement id, JsonElement parameters, CancellationToken stopping)
    {
        var name = Field(parameters, "name");
        var tool = name.ValueKind == JsonValueKind.String
            ? _tools.FirstOrDefault(candidate => candidate.Name == name.GetString()) : null;
        if (tool is null)
        {
            Error(id, -32602, "Unknown or missing tool name.");
            return;
        }

        var key = id.GetRawText();
        lock (_gate)
        {
            if (_calls.ContainsKey(key))
            {
                Error(id, -32600, "Request ID is already active.");
                return;
            }
            if (_calls.Count >= 4)
            {
                ToolResult(id, null, "Four requests are active. Retry when one completes.");
                return;
            }

            var stop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            var task = Task.Run(async () =>
            {
                try
                {
                    var arguments = new ToolArguments(Field(parameters, "arguments"), tool.Parameters);
                    var report = await tool.Invoke(arguments, stop.Token);
                    if (!stop.IsCancellationRequested) ToolResult(id, report, null, tool.Name);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or TimeoutException or InvalidDataException or JsonException)
                {
                    if (!stop.IsCancellationRequested) ToolResult(id, null, ex.Message);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine(ex);
                    if (!stop.IsCancellationRequested) ToolResult(id, null, "The Linux monitoring request failed.");
                }
                finally
                {
                    lock (_gate)
                    {
                        _calls.Remove(key);
                        stop.Dispose();
                    }
                }
            });
            _calls.Add(key, new(stop, task));
        }
    }

    private static JsonElement Field(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;

    private const int MaximumToolResponseBytes = 256 * 1024;

    private static void ToolResult(JsonElement id, object? report, string? error, string? tool = null)
    {
        if (error is not null)
        {
            Result(id, ToolError(error));
            return;
        }

        Console.WriteLine(FormatToolResult(id, report!, tool));
    }

    private static object ToolError(string message) =>
        new { Content = new[] { new { Type = "text", Text = message } }, IsError = true };

    internal static string FormatToolResult(JsonElement id, object report, string? tool)
    {
        var data = JsonSerializer.SerializeToNode(report, Json)!.AsObject();
        data["schemaVersion"] = 1;
        if (!data.ContainsKey("status"))
            data["status"] = data["available"]?.GetValue<bool>() == false ? "unavailable" :
                data["partial"]?.GetValue<bool>() == true ? "partial" : "ok";
        var rows = new[] { "samples", "processes", "services", "connections", "apps", "incidents", "groups", "points" }
            .Select(name => data[name]).OfType<JsonArray>().FirstOrDefault();
        while (true)
        {
            var content = new[] { new { Type = "text", Text = data.ToJsonString(Json) } };
            var message = JsonSerializer.Serialize(new
            {
                Jsonrpc = "2.0", Id = id,
                Result = new { Content = content, StructuredContent = data, IsError = false }
            }, Json);
            if (Encoding.UTF8.GetByteCount(message) <= MaximumToolResponseBytes) return message;

            if (rows is null || rows.Count <= 1 || !TrimRows(data, rows, tool))
            {
                var error = ToolError("The tool result exceeds the response size limit. Request fewer rows.");
                return JsonSerializer.Serialize(new { Jsonrpc = "2.0", Id = id, Result = error }, Json);
            }
        }
    }

    private static bool TrimRows(JsonObject data, JsonArray rows, string? tool)
    {
        var remove = Math.Max(1, rows.Count / 4);
        var performanceHistory = tool == "get_performance_history";
        var keepNewest = performanceHistory || tool == "get_resource_trends";
        if (performanceHistory)
        {
            // Keep observations with the same timestamp together across an exclusive cursor.
            var boundary = rows[remove]!["system"]!["timestamp"];
            while (remove > 0 && JsonNode.DeepEquals(rows[remove - 1]!["system"]!["timestamp"], boundary))
                remove--;
            if (remove == 0)
            {
                while (remove < rows.Count && JsonNode.DeepEquals(rows[remove]!["system"]!["timestamp"], boundary))
                    remove++;
                if (remove == rows.Count) return false;
            }
        }
        for (var index = 0; index < remove; index++)
            rows.RemoveAt(keepNewest ? 0 : rows.Count - 1);
        data["truncated"] = true;
        if (performanceHistory || data["status"]?.GetValue<string>() == "ok") data["status"] = "partial";
        if (tool == "get_resource_trends")
            data["nextBeforeUtc"] = rows[0]!["minuteUtc"]!.DeepClone();
        if (performanceHistory)
            data["nextBeforeUtc"] = rows[0]!["system"]!["timestamp"]!.DeepClone();
        if (data["offset"] is JsonValue offset)
        {
            var next = offset.GetValue<int>() + rows.Count;
            data["hasMore"] = true;
            data[tool == "read_incident_bundle" ? "nextStartIndex" : "nextOffset"] = next;
        }
        return true;
    }

    private static void Result(JsonElement id, object result) =>
        Write(new { Jsonrpc = "2.0", Id = id, Result = result });

    private static void Error(JsonElement? id, int code, string message) =>
        Write(new { Jsonrpc = "2.0", Id = id, Error = new { Code = code, Message = message } });

    private static void Write(object message) => Console.WriteLine(JsonSerializer.Serialize(message, Json));

    private sealed record PendingCall(CancellationTokenSource Stop, Task Task);
}
