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

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace MonCore.Linux.PerformanceTests;

public static class CloudflareSpeedTestClient
{
    private static readonly Uri Origin = new("https://speed.cloudflare.com");
    private static readonly int[] PayloadSizes = [100_000, 1_000_000, 10_000_000, 25_000_000];
    private static readonly TimeSpan PhaseTimeout = TimeSpan.FromSeconds(13);
    private const int SamplesPerSize = 2;

    public static async Task<SpeedTestResult> RunAsync(IProgress<SpeedTestUpdate> progress,
        CancellationToken cancellationToken)
    {
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            DefaultRequestVersion = HttpVersion.Version20,
            Timeout = Timeout.InfiniteTimeSpan
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"LnxMon/{typeof(Ndt7Client).Assembly.GetName().Version}");
        return await RunAsync(http, progress, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<SpeedTestResult> RunAsync(HttpClient http, IProgress<SpeedTestUpdate> progress,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        progress.Report(new(SpeedTestPhase.Latency, Origin.Host));
        var latency = await MeasureLatencyAsync(http, buffer, cancellationToken).ConfigureAwait(false);
        var download = await MeasureTransferAsync(http, SpeedTestPhase.Download, buffer, progress, cancellationToken)
            .ConfigureAwait(false);
        try
        {
            var upload = await MeasureTransferAsync(http, SpeedTestPhase.Upload, buffer, progress, cancellationToken)
                .ConfigureAwait(false);
            return new(download.Mbps, upload.Mbps, latency, download.Bytes + upload.Bytes);
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
            error is HttpRequestException or IOException or OperationCanceledException)
        {
            return new(download.Mbps, null, latency, download.Bytes, Interrupted: true);
        }
    }

    private static async Task<double> MeasureLatencyAsync(HttpClient http, byte[] buffer, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(PhaseTimeout);
        // Warm up the connection so its initial TLS handshake is outside the latency readings.
        await MeasureRequestAsync(http, 0, null, buffer, deadline.Token).ConfigureAwait(false);
        var samples = new double[3];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = await MeasureRequestAsync(http, 0, null, buffer, deadline.Token).ConfigureAwait(false);
        Array.Sort(samples);
        return samples[1] * 1000;
    }

    private static async Task<(double Mbps, long Bytes)> MeasureTransferAsync(HttpClient http, SpeedTestPhase phase,
        byte[] buffer, IProgress<SpeedTestUpdate> progress, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(PhaseTimeout);
        progress.Report(new(phase));
        var clock = Stopwatch.StartNew();
        long totalBytes = 0;
        var rate = 0d;
        foreach (var size in PayloadSizes)
        {
            var upload = phase == SpeedTestPhase.Upload ? new byte[size] : null;
            var seconds = 0d;
            for (var i = 0; i < SamplesPerSize; i++)
            {
                var sample = await MeasureRequestAsync(http, size, upload, buffer, deadline.Token)
                    .ConfigureAwait(false);
                totalBytes += size;
                seconds += sample;
                rate = (i + 1) * size * 8d / seconds / 1_000_000;
                var point = new SpeedTestPoint(clock.Elapsed.TotalSeconds, size * 8d / sample / 1_000_000, phase);
                progress.Report(new(phase, Point: point, Mbps: rate));
                if (sample >= 0.75 || clock.Elapsed.TotalSeconds >= 8) return (rate, totalBytes);
            }
        }

        return (rate, totalBytes);
    }

    private static async Task<double> MeasureRequestAsync(HttpClient http, int bytes, byte[]? upload,
        byte[] buffer, CancellationToken token)
    {
        var path = upload is null ? "/__down" : "/__up";
        using var request = new HttpRequestMessage(upload is null ? HttpMethod.Get : HttpMethod.Post,
            new Uri(Origin, $"{path}?bytes={bytes.ToString(CultureInfo.InvariantCulture)}"))
        {
            Version = http.DefaultRequestVersion
        };
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        if (upload is not null)
        {
            request.Content = new ByteArrayContent(upload);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        }

        var started = Stopwatch.GetTimestamp();
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var maximum = upload is null ? bytes : 4 * 1024;
        using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var received = 0;
        while (true)
        {
            var count = await body.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, maximum - received + 1)), token)
                .ConfigureAwait(false);
            if (count == 0) break;
            received += count;
            if (received > maximum) throw new InvalidDataException();
        }

        if (upload is null && received != bytes) throw new InvalidDataException();
        return Math.Max(Stopwatch.GetElapsedTime(started).TotalSeconds, 1d / Stopwatch.Frequency);
    }
}
