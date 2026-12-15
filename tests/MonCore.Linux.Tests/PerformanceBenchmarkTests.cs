using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using MonCore.Linux.PerformanceTests;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

[TestFixture]
public sealed class PerformanceBenchmarkTests
{
    [Test]
    public void MemoryHonorsCancellationBeforeAllocation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        Assert.That(() => MemoryBenchmark.Run(new Progress<MemoryBandwidth>(), cancellation.Token),
            Throws.InstanceOf<OperationCanceledException>());
    }

    [Test]
    public async Task CloudflareRetainsDownloadWhenUploadFails()
    {
        using var http = new HttpClient(new FailedUpload());
        var result = await CloudflareSpeedTestClient.RunAsync(http, new Progress<SpeedTestUpdate>(), CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Interrupted, Is.True);
            Assert.That(result.DownloadMbps, Is.GreaterThan(0));
            Assert.That(result.UploadMbps, Is.Null);
            Assert.That(result.LatencyMs, Is.Not.Null);
            Assert.That(result.Bytes, Is.GreaterThan(0));
        });
    }

    [Test]
    public async Task Ndt7RetainsDownloadWhenUploadCannotConnect()
    {
        var host = new Uri("wss://measurement.example/");
        var download = new Uri(host, "ndt/v7/download");
        var upload = new Uri(host, "ndt/v7/upload");

        var result = await Ndt7Client.RunAsync(new Progress<SpeedTestUpdate>(),
            _ => Task.FromResult((download, upload)),
            (_, phase, _, _) => phase == SpeedTestPhase.Download
                ? Task.FromResult(new Ndt7Client.TransferResult(new(1_000_000, 2), 15_000, false))
                : Task.FromException<Ndt7Client.TransferResult>(new WebSocketException()),
            CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(result.Interrupted, Is.True);
            Assert.That(result.DownloadMbps, Is.EqualTo(4));
            Assert.That(result.UploadMbps, Is.Null);
            Assert.That(result.LatencyMs, Is.EqualTo(15));
            Assert.That(result.Bytes, Is.EqualTo(1_000_000));
        });
    }

    [Test]
    public void NvidiaSensorIdMatchesVulkanDeviceUuid()
    {
        var adapter = new VulkanAdapter("0123456789abcdef1020304050607080", "", "GPU");
        Assert.That(adapter.NvidiaId, Is.EqualTo("GPU-01234567-89ab-cdef-1020-304050607080"));
    }

    private sealed class FailedUpload : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

            var size = int.Parse(request.RequestUri!.Query["?bytes=".Length..], System.Globalization.CultureInfo.InvariantCulture);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(new byte[size])
            });
        }
    }
}
