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

    private static int ErrorCode(JsonElement response) => response.GetProperty("error").GetProperty("code").GetInt32();

    private static async Task ExerciseServer(Func<Func<string, Task<JsonElement>>, Task> test)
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
                using var response = JsonDocument.Parse(await responses.Reader.ReadAsync(timeout.Token));
                return response.RootElement.Clone();
            });
        }
        finally
        {
            requests.Writer.Complete();
            try { await server; }
            finally { Console.SetOut(original); }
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
