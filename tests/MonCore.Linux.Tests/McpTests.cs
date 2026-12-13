using System.Text.Json;
using System.Threading.Channels;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

[NonParallelizable]
public sealed class McpTests
{
    [Test]
    public async Task StdioNegotiatesProtocolAndPublishesToolSchemas()
    {
        await ExerciseServer(async send =>
        {
            var premature = await send("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""");
            Assert.That(ErrorCode(premature), Is.EqualTo(-32601));
            var malformed = await send("{");
            Assert.That(ErrorCode(malformed), Is.EqualTo(-32700));
            Assert.That(malformed.GetProperty("id").ValueKind, Is.EqualTo(JsonValueKind.Null));
            var invalidId = await send("""{"jsonrpc":"2.0","id":true,"method":"ping"}""");
            Assert.That(ErrorCode(invalidId), Is.EqualTo(-32600));
            var ping = await send("""{"jsonrpc":"2.0","id":"probe","method":"ping"}""");
            Assert.That(ping.GetProperty("id").GetString(), Is.EqualTo("probe"));
            Assert.That(ping.GetProperty("result").EnumerateObject(), Is.Empty);

            var missingVersion = await send("""{"jsonrpc":"2.0","id":2,"method":"initialize"}""");
            Assert.That(ErrorCode(missingVersion), Is.EqualTo(-32602));
            var initialize = await send("""
                {"jsonrpc":"2.0","id":3,"method":"initialize","params":{"protocolVersion":"unknown"}}
                """);
            Assert.That(initialize.GetProperty("result").GetProperty("protocolVersion").GetString(), Is.EqualTo("2025-11-25"));

            var listed = await send("""{"jsonrpc":"2.0","id":4,"method":"tools/list"}""");
            var tools = listed.GetProperty("result").GetProperty("tools").EnumerateArray().ToArray();
            Assert.That(tools.Select(tool => tool.GetProperty("name").GetString()), Is.Unique);
            var startWatch = tools.Single(tool => tool.GetProperty("name").GetString() == "start_incident_watch");
            var schema = startWatch.GetProperty("inputSchema");
            Assert.That(schema.GetProperty("required").EnumerateArray().Select(name => name.GetString()),
                Is.EquivalentTo(new[] { "folder", "metric", "threshold" }));
            Assert.That(schema.GetProperty("additionalProperties").GetBoolean(), Is.False);
            Assert.That(startWatch.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean(), Is.False);
        });
    }

    [Test]
    public async Task StdioReturnsStructuredToolResultsAndArgumentErrors()
    {
        await ExerciseServer(async send =>
        {
            var initialize = await send("""
                {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26"}}
                """);
            Assert.That(initialize.GetProperty("result").GetProperty("protocolVersion").GetString(), Is.EqualTo("2025-03-26"));

            var status = await send("""
                {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"get_incident_watch_status"}}
                """);
            var result = status.GetProperty("result");
            Assert.That(result.GetProperty("isError").GetBoolean(), Is.False);
            var content = result.GetProperty("structuredContent");
            Assert.That(content.GetProperty("schemaVersion").GetInt32(), Is.EqualTo(1));
            Assert.That(content.GetProperty("active").GetBoolean(), Is.False);
            Assert.That(content.GetProperty("status").GetString(), Is.EqualTo("idle"));
            using var text = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!);
            Assert.That(JsonElement.DeepEquals(content, text.RootElement), Is.True);

            var invalid = await send("""
                {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"get_incident_watch_status","arguments":{"extra":1}}}
                """);
            var invalidResult = invalid.GetProperty("result");
            Assert.That(invalidResult.GetProperty("isError").GetBoolean(), Is.True);
            Assert.That(invalidResult.GetProperty("content")[0].GetProperty("text").GetString(), Does.Contain("extra"));

            var unknown = await send("""
                {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"unknown"}}
                """);
            Assert.That(ErrorCode(unknown), Is.EqualTo(-32602));
        });
    }

    [TestCase("""{"startToken":9007199254740993}""")]
    [TestCase("""{"startToken":"9007199254740993"}""")]
    public void ToolArgumentsPreserveExactLifetimeTokens(string json)
    {
        using var input = JsonDocument.Parse(json);
        var arguments = new ToolArguments(input.RootElement,
            [new("startToken", "integer", 1, long.MaxValue, DecimalString: true)]);
        Assert.That(arguments.Long("startToken"), Is.EqualTo(9007199254740993L));
    }

    [TestCase("""{"startToken":0}""")]
    [TestCase("""{"startToken":1.5}""")]
    [TestCase("""{"startToken":"9223372036854775808"}""")]
    [TestCase("""{"startToken":1,"startToken":2}""")]
    [TestCase("{}")]
    [TestCase("[]")]
    public void ToolArgumentsRejectInvalidLifetimeTokens(string json)
    {
        using var input = JsonDocument.Parse(json);
        Assert.Throws<ArgumentException>(() => new ToolArguments(input.RootElement,
            [new("startToken", "integer", 1, long.MaxValue, Required: true, DecimalString: true)]));
    }

    [Test]
    [Platform(Include = "Linux")]
    public async Task StdioProcessDetailsRequireTheExactLifetimeWhenProvided()
    {
        await ExerciseServer(async send =>
        {
            await send("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}""");
            var pid = Environment.ProcessId;
            Task<JsonElement> Details(int id, object arguments) => send(JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0", id, method = "tools/call",
                @params = new { name = "get_process_details", arguments }
            }));

            var observed = Structured(await Details(2, new { pid }));
            Assert.That(observed.GetProperty("status").GetString(), Is.EqualTo("available"));
            var process = observed.GetProperty("process");
            Assert.That(process.GetProperty("pid").GetInt32(), Is.EqualTo(pid));
            var token = process.GetProperty("startToken").GetInt64();
            var expectedDomain = process.GetProperty("domain").GetString();

            var exact = Structured(await Details(3, new { pid, expectedStartToken = token, expectedDomain }));
            Assert.That(exact.GetProperty("found").GetBoolean(), Is.True);

            var mismatch = Structured(await Details(4, new { pid, expectedStartToken = token + 1, expectedDomain }));
            Assert.That(mismatch.GetProperty("status").GetString(), Is.EqualTo("identityMismatch"));
            Assert.That(mismatch.GetProperty("process").ValueKind, Is.EqualTo(JsonValueKind.Null));
        });
    }

    [Test]
    public async Task StdioSamplesAndReportsHistoryAndSessionUsage()
    {
        await ExerciseServer(async send =>
        {
            await send("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}""");
            var badIdentity = await send("""
                {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"get_performance_history","arguments":{"pid":1,"expectedStartToken":2}}}
                """);
            Assert.That(badIdentity.GetProperty("result").GetProperty("isError").GetBoolean(), Is.True);
            var missingToken = await send("""
                {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"get_performance_history","arguments":{"pid":1}}}
                """);
            Assert.That(missingToken.GetProperty("result").GetProperty("isError").GetBoolean(), Is.True);
            var before = await send("""
                {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"get_performance_history"}}
                """);
            Assert.That(Structured(before).GetProperty("status").GetString(), Is.EqualTo("notObserved"));
            var sampled = await send("""
                {"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"sample_performance","arguments":{"durationSeconds":1}}}
                """);
            Assert.That(Structured(sampled).GetProperty("samples").GetArrayLength(), Is.EqualTo(1));
            var retained = await send("""
                {"jsonrpc":"2.0","id":6,"method":"tools/call","params":{"name":"get_performance_history","arguments":{"top":1}}}
                """);
            Assert.That(Structured(retained).GetProperty("observations").GetInt32(), Is.GreaterThan(0));
            var absent = await send("""
                {"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"get_performance_history","arguments":{"pid":2147483647,"expectedStartToken":"2","expectedDomain":"UnixMicroseconds","endUtc":"2099-01-01T00:00:00Z"}}}
                """);
            Assert.That(Structured(absent).GetProperty("status").GetString(), Is.EqualTo("notObserved"));
            var usage = await send("""
                {"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"get_usage","arguments":{"scope":"session"}}}
                """);
            Assert.That(Structured(usage).GetProperty("source").GetString(), Is.EqualTo("mcpSession"));
        });
    }

    [Test]
    [Platform(Include = "Linux")]
    public async Task OverlappingSampleRequestsKeepBothWindowsInSessionUsage()
    {
        await ExerciseServer(async (send, write, read) =>
        {
            await send("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}""");
            await write("""
                {"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"sample_performance","arguments":{"durationSeconds":4}}}
                """);
            await Task.Delay(TimeSpan.FromSeconds(1.5));
            await write("""
                {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"sample_performance","arguments":{"durationSeconds":1}}}
                """);
            var replies = new[] { await read(), await read() }.ToDictionary(reply => reply.GetProperty("id").GetInt32());
            var longSample = Structured(replies[2]);
            var shortSample = Structured(replies[3]);
            Assert.That(shortSample.GetProperty("startedAt").GetDateTimeOffset(),
                Is.GreaterThanOrEqualTo(longSample.GetProperty("endedAt").GetDateTimeOffset()));

            var usage = Structured(await send("""
                {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"get_usage","arguments":{"scope":"session"}}}
                """));
            var expected = longSample.GetProperty("observedSeconds").GetDouble() +
                shortSample.GetProperty("observedSeconds").GetDouble();
            Assert.That(usage.GetProperty("observedSeconds").GetDouble(), Is.EqualTo(expected).Within(0.001));
            var history = Structured(await send("""
                {"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"get_performance_history","arguments":{"top":1}}}
                """));
            var first = history.GetProperty("samples")[0].GetProperty("system").GetProperty("timestamp").GetDateTimeOffset();
            Assert.That(first, Is.EqualTo(longSample.GetProperty("startedAt").GetDateTimeOffset()));
        });
    }

    [Test]
    public async Task EntryPointHandlesVersionUsageAndStdioEndOfFile()
    {
        var original = (Console.In, Console.Out, Console.Error);
        using var input = new StringReader("");
        using var output = new StringWriter();
        using var error = new StringWriter();
        try
        {
            Console.SetIn(input);
            Console.SetOut(output);
            Console.SetError(error);
            Assert.That(await McpProgram.Main(["--version"]), Is.Zero);
            Assert.That(output.ToString().Trim(), Is.Not.Empty);
            Assert.That(await McpProgram.Main(["--invalid"]), Is.EqualTo(2));
            Assert.That(error.ToString(), Does.Contain("Usage: lnxmon-mcp"));
            Assert.That(await McpProgram.Main([]), Is.EqualTo(OperatingSystem.IsLinux() ? 0 : 1));
        }
        finally
        {
            Console.SetIn(original.In);
            Console.SetOut(original.Out);
            Console.SetError(original.Error);
        }
    }

    [Test]
    public async Task StdioIgnoresNotificationsAndKeepsServingAfterCancellation()
    {
        await ExerciseServer(async (send, write, _) =>
        {
            Assert.That(ErrorCode(await send("[]")), Is.EqualTo(-32600));
            const string initialize = """
                {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}
                """;
            await send(initialize);
            Assert.That(ErrorCode(await send(initialize)), Is.EqualTo(-32601));
            await write("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
            await write("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":null}}""");
            await write("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":"missing"}}""");
            await write("""
                {"jsonrpc":"2.0","id":"sample","method":"tools/call","params":{"name":"sample_performance","arguments":{"durationSeconds":60}}}
                """);
            await write("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":"sample"}}""");
            var ping = await send("""{"jsonrpc":"2.0","id":2,"method":"ping"}""");
            Assert.That(ping.GetProperty("id").GetInt32(), Is.EqualTo(2));
            Assert.That(ping.GetProperty("result").EnumerateObject(), Is.Empty);
        });
    }

    [Test]
    [Platform(Include = "Linux")]
    public async Task StdioStartsAndStopsAnIncidentWatch()
    {
        var folder = Directory.CreateTempSubdirectory("lnxmon-mcp-watch-");
        try
        {
            await ExerciseServer(async send =>
            {
                await send("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}""");
                string Start(int id) => JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0", id, method = "tools/call",
                    @params = new
                    {
                        name = "start_incident_watch",
                        arguments = new { folder = folder.FullName, metric = "cpu", threshold = 100, holdSeconds = 30 }
                    }
                });
                Assert.That(Structured(await send(Start(2))).GetProperty("status").GetString(), Is.EqualTo("running"));
                var duplicate = await send(Start(3));
                Assert.That(duplicate.GetProperty("result").GetProperty("isError").GetBoolean(), Is.True);
                Assert.That(duplicate.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString(),
                    Does.Contain("already active"));

                var stop = await send("""
                    {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"stop_incident_watch"}}
                    """);
                Assert.That(Structured(stop).GetProperty("active").GetBoolean(), Is.False);
                Assert.That(Structured(stop).GetProperty("status").GetString(), Is.EqualTo("stopped"));
                Assert.That(Structured(stop).GetProperty("savedCount").GetInt32(), Is.Zero);
            });
            Assert.That(folder.EnumerateFileSystemInfos(), Is.Empty);
        }
        finally { folder.Delete(recursive: true); }
    }

    private static JsonElement Structured(JsonElement response) =>
        response.GetProperty("result").GetProperty("structuredContent");

    private static int ErrorCode(JsonElement response) => response.GetProperty("error").GetProperty("code").GetInt32();

    private static Task ExerciseServer(Func<Func<string, Task<JsonElement>>, Task> test) =>
        ExerciseServer((send, _, _) => test(send));

    private static async Task ExerciseServer(
        Func<Func<string, Task<JsonElement>>, Func<string, ValueTask>, Func<Task<JsonElement>>, Task> test)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var requests = Channel.CreateUnbounded<string>();
        var responses = Channel.CreateUnbounded<string>();
        using var input = new RequestReader(requests.Reader);
        using var output = new ResponseWriter(responses.Writer);
        var original = Console.Out;
        Console.SetOut(output);
        var server = new StdioServer("test").RunAsync(input, timeout.Token);
        try
        {
            await test(async request =>
            {
                await requests.Writer.WriteAsync(request, timeout.Token);
                return await Read();
            }, request => requests.Writer.WriteAsync(request, timeout.Token), Read);
        }
        finally
        {
            requests.Writer.Complete();
            try { await server; }
            finally { Console.SetOut(original); }
        }

        async Task<JsonElement> Read()
        {
            using var response = JsonDocument.Parse(await responses.Reader.ReadAsync(timeout.Token));
            return response.RootElement.Clone();
        }
    }

    private sealed class RequestReader(ChannelReader<string> requests) : TextReader
    {
        public override async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) =>
            await requests.WaitToReadAsync(cancellationToken) ? await requests.ReadAsync(cancellationToken) : null;
    }

    private sealed class ResponseWriter(ChannelWriter<string> responses) : StringWriter
    {
        public override void WriteLine(string? value) => responses.TryWrite(value!);
    }
}
