/* Ported from WinMon.
MIT License

Copyright (c) 2026 Galen Blakeman

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
*/

using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text.Json;

namespace MonCore.Linux.PerformanceTests;

public enum SpeedTestPhase
{
    FindingServer,
    Download,
    Upload,
    Latency
}

public readonly record struct SpeedTestPoint(double Seconds, double Mbps, SpeedTestPhase Phase);

public sealed record SpeedTestUpdate(
    SpeedTestPhase Phase,
    string? Server = null,
    SpeedTestPoint? Point = null,
    double? Mbps = null);

public sealed record SpeedTestResult(
    double? DownloadMbps,
    double? UploadMbps,
    double? LatencyMs,
    long Bytes,
    bool Interrupted = false);

public static class Ndt7Client
{
    private const string LocateUrl = "https://locate.measurementlab.net/v2/nearest/ndt/ndt7";
    private const string DownloadPath = "/ndt/v7/download";
    private const string UploadPath = "/ndt/v7/upload";
    private const string Subprotocol = "net.measurementlab.ndt.v7";
    private static readonly TimeSpan ConnectionTimeout = TimeSpan.FromSeconds(10);
    private const int TransferTimeoutSeconds = 13;
    private const int ReceiveBufferSize = 64 * 1024;
    private static string UserAgent => $"LnxMon/{typeof(Ndt7Client).Assembly.GetName().Version}";

    public static Task<SpeedTestResult> RunAsync(IProgress<SpeedTestUpdate> progress,
        CancellationToken cancellationToken)
    {
        return RunAsync(progress, LocateAsync, TransferAsync, cancellationToken);
    }

    internal static async Task<SpeedTestResult> RunAsync(
        IProgress<SpeedTestUpdate> progress,
        Func<CancellationToken, Task<(Uri Download, Uri Upload)>> locate,
        Func<Uri, SpeedTestPhase, IProgress<SpeedTestUpdate>, CancellationToken, Task<TransferResult>> transfer,
        CancellationToken cancellationToken)
    {
        progress.Report(new(SpeedTestPhase.FindingServer));
        var server = await locate(cancellationToken).ConfigureAwait(false);
        progress.Report(new(SpeedTestPhase.Download, server.Download.Host));

        var down = await transfer(server.Download, SpeedTestPhase.Download, progress, cancellationToken)
            .ConfigureAwait(false);
        if (down.Counter.Bytes > 0)
            progress.Report(new(SpeedTestPhase.Download, Mbps: down.Counter.Mbps));
        progress.Report(new(SpeedTestPhase.Upload));
        TransferResult up;
        try
        {
            up = await transfer(server.Upload, SpeedTestPhase.Upload, progress, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (down.Counter.Bytes > 0 && !cancellationToken.IsCancellationRequested &&
            error is WebSocketException or HttpRequestException or IOException or InvalidDataException or OperationCanceledException)
        {
            up = new(default, null, Interrupted: true);
        }
        var latency = Math.Min(down.MinRttUs ?? long.MaxValue, up.MinRttUs ?? long.MaxValue);
        var bytes = down.Counter.Bytes + up.Counter.Bytes;
        if (bytes == 0) throw new InvalidDataException();
        var interrupted = down.Interrupted || up.Interrupted;
        if (interrupted)
            Trace.TraceWarning("NDT7 ended early (download: {0}, upload: {1}).", down.Interrupted, up.Interrupted);
        return new SpeedTestResult(down.Counter.Bytes > 0 ? down.Counter.Mbps : null,
            up.Counter.Bytes > 0 ? up.Counter.Mbps : null, latency == long.MaxValue ? null : latency / 1000d,
            bytes, interrupted);
    }

    private static async Task<(Uri Download, Uri Upload)> LocateAsync(CancellationToken cancellationToken)
    {
        using var http = new HttpClient { Timeout = ConnectionTimeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
        using var response = await http.GetAsync(LocateUrl, cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NoContent)
            throw new SpeedTestUnavailableException();
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(
            await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false));
        return ReadEndpoints(document.RootElement);
    }

    internal static (Uri Download, Uri Upload) ReadEndpoints(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("results", out var results) &&
            results.ValueKind == JsonValueKind.Array)
            foreach (var result in results.EnumerateArray())
                if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("urls", out var urls) &&
                    urls.ValueKind == JsonValueKind.Object &&
                    ReadEndpoint(urls, DownloadPath) is { } download && ReadEndpoint(urls, UploadPath) is { } upload &&
                    string.Equals(download.IdnHost, upload.IdnHost, StringComparison.OrdinalIgnoreCase) &&
                    download.Port == upload.Port)
                    return (download, upload);

        throw new SpeedTestUnavailableException();
    }

    private static Uri? ReadEndpoint(JsonElement urls, string path)
    {
        if (urls.TryGetProperty("wss://" + path, out var value) && value.ValueKind == JsonValueKind.String &&
            Uri.TryCreate(value.GetString(), UriKind.Absolute, out var uri) && uri.Scheme == "wss" &&
            uri.AbsolutePath == path && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0)
            return uri;
        return null;
    }

    private static async Task<TransferResult> TransferAsync(Uri endpoint, SpeedTestPhase phase,
        IProgress<SpeedTestUpdate> progress, CancellationToken cancellationToken)
    {
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("User-Agent", UserAgent);
        socket.Options.AddSubProtocol(Subprotocol);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ConnectionTimeout);
        await socket.ConnectAsync(endpoint, deadline.Token).ConfigureAwait(false);
        if (socket.SubProtocol != Subprotocol) throw new InvalidDataException();
        return await ExchangeAsync(socket, phase, progress, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<TransferResult> ExchangeAsync(WebSocket socket, SpeedTestPhase phase,
        IProgress<SpeedTestUpdate> progress, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(TransferTimeoutSeconds));
        var clock = Stopwatch.StartNew();
        var reading = ReceiveAsync(socket, phase, clock, progress, deadline.Token);
        var writing = phase == SpeedTestPhase.Upload ? SendAsync(socket, clock, deadline.Token) : Task.CompletedTask;
        var first = await Task.WhenAny(reading, writing).ConfigureAwait(false);
        if (first.IsFaulted || first.IsCanceled || (reading.IsCompletedSuccessfully && reading.Result.Interrupted))
            socket.Abort();
        var interrupted = false;
        try
        {
            await Task.WhenAll(reading, writing).ConfigureAwait(false);
            if (phase == SpeedTestPhase.Download && socket.State == WebSocketState.CloseReceived)
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, deadline.Token)
                    .ConfigureAwait(false);
        }
        catch (Exception ex) when (reading.IsCompletedSuccessfully && IsTransportInterruption(ex))
        {
            interrupted = true;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var result = await reading.ConfigureAwait(false);
        interrupted |= result.Interrupted;
        if (!interrupted && (socket.CloseStatus != WebSocketCloseStatus.NormalClosure || result.Counter.Bytes <= 0))
            throw new InvalidDataException();
        return result with { Interrupted = interrupted };
    }

    private static async Task SendAsync(WebSocket socket, Stopwatch clock, CancellationToken token)
    {
        var payload = new byte[256 * 1024];
        Random.Shared.NextBytes(payload);
        try
        {
            var length = 8192;
            while (socket.State == WebSocketState.Open && clock.Elapsed.TotalSeconds < 10)
            {
                await socket.SendAsync(payload.AsMemory(0, length), WebSocketMessageType.Binary, true, token)
                    .ConfigureAwait(false);
                if (length < payload.Length) length *= 2;
            }
        }
        catch (Exception ex) when (socket.CloseStatus == WebSocketCloseStatus.NormalClosure &&
                                   ex is WebSocketException or InvalidOperationException)
        {
            // The server can close between the state check and the next send.
        }

        if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, token).ConfigureAwait(false);
    }

    private static async Task<TransferResult> ReceiveAsync(WebSocket socket, SpeedTestPhase phase,
        Stopwatch clock, IProgress<SpeedTestUpdate> progress, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(ReceiveBufferSize);
        try
        {
            return await ReceiveFramesAsync(socket, phase, clock, progress, buffer, token).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, true);
        }
    }

    private static async ValueTask<TransferResult> ReceiveFramesAsync(WebSocket socket, SpeedTestPhase phase,
        Stopwatch clock, IProgress<SpeedTestUpdate> progress, byte[] buffer, CancellationToken token)
    {
        using var text = new MemoryStream();
        var counter = default(TransferCounter);
        var lastSample = counter;
        long bytes = 0;
        long? minRttUs = null;
        bool? useTcpCounters = null;
        var oversized = false;
        var interrupted = false;
        while (true)
        {
            ValueWebSocketReceiveResult message;
            try
            {
                message = await socket.ReceiveAsync(buffer.AsMemory(0, ReceiveBufferSize), token).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsTransportInterruption(ex))
            {
                interrupted = true;
                break;
            }

            if (message.MessageType == WebSocketMessageType.Close) break;
            if (message.MessageType == WebSocketMessageType.Binary)
            {
                if (phase == SpeedTestPhase.Upload) throw new InvalidDataException();
                bytes += message.Count;
                counter = new(bytes, clock.Elapsed.TotalSeconds);
            }
            else
            {
                oversized |= text.Length + message.Count > ReceiveBufferSize;
                if (!oversized) text.Write(buffer, 0, message.Count);
                if (message.EndOfMessage)
                {
                    if (!oversized && text.Length > 0)
                        ApplyMeasurement(text.GetBuffer().AsMemory(0, (int)text.Length), phase,
                            ref minRttUs, ref useTcpCounters, ref counter);
                    oversized = false;
                    text.SetLength(0);
                }
            }

            if (counter.Seconds - lastSample.Seconds >= 0.25)
                ReportSample();
        }

        if (counter.Seconds - lastSample.Seconds >= 0.05 || (lastSample.Seconds == 0 && counter.Seconds > 0))
            ReportSample();
        return new TransferResult(counter, minRttUs, interrupted);

        void ReportSample()
        {
            var interval = new TransferCounter(counter.Bytes - lastSample.Bytes, counter.Seconds - lastSample.Seconds);
            var point = new SpeedTestPoint(counter.Seconds, interval.Mbps, phase);
            progress.Report(new(phase, Point: point, Mbps: counter.Mbps));
            lastSample = counter;
        }
    }

    private static void ApplyMeasurement(ReadOnlyMemory<byte> json, SpeedTestPhase phase,
        ref long? minRttUs, ref bool? useTcpCounters, ref TransferCounter counter)
    {
        var measurement = ReadMeasurement(json);
        if (measurement.MinRttUs is { } rtt) minRttUs = Math.Min(minRttUs ?? rtt, rtt);
        if (phase != SpeedTestPhase.Upload) return;

        // Prefer application bytes when the first usable report offers both, then keep the same counter.
        useTcpCounters ??= measurement.AppCounter.HasValue ? false : measurement.TcpCounter.HasValue ? true : null;
        var upload = useTcpCounters == true ? measurement.TcpCounter : measurement.AppCounter;
        if (upload is { } sample && sample.Seconds > counter.Seconds && sample.Bytes >= counter.Bytes)
            counter = sample;
    }

    private static bool IsTransportInterruption(Exception error)
    {
        return error is IOException or OperationCanceledException ||
               error is WebSocketException
               {
                   WebSocketErrorCode: WebSocketError.ConnectionClosedPrematurely or WebSocketError.NativeError
               };
    }

    private static (TransferCounter? AppCounter, TransferCounter? TcpCounter, long? MinRttUs)
        ReadMeasurement(ReadOnlyMemory<byte> json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var latency = ReadCounter(root, "TCPInfo", "MinRTT");
            return (ReadTransferCounter(root, "AppInfo", "NumBytes"),
                ReadTransferCounter(root, "TCPInfo", "BytesReceived"),
                latency > 0 ? latency : null);
        }
        catch (JsonException)
        {
            return default;
        }
    }

    private static TransferCounter? ReadTransferCounter(JsonElement root, string section, string bytesField)
    {
        var elapsed = ReadCounter(root, section, "ElapsedTime");
        var bytes = ReadCounter(root, section, bytesField);
        return elapsed is > 0 and <= TransferTimeoutSeconds * 1_000_000 && bytes is > 0
            ? new TransferCounter(bytes.Value, elapsed.Value / 1_000_000d)
            : null;
    }

    private static long? ReadCounter(JsonElement root, string section, string name)
    {
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty(section, out var group) &&
               group.ValueKind == JsonValueKind.Object && group.TryGetProperty(name, out var value) &&
               value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : null;
    }

    internal readonly record struct TransferCounter(long Bytes, double Seconds)
    {
        internal double Mbps => Seconds > 0 ? Bytes * 8d / 1_000_000 / Seconds : 0;
    }

    internal readonly record struct TransferResult(TransferCounter Counter, long? MinRttUs, bool Interrupted);
}

internal sealed class SpeedTestUnavailableException : Exception;
