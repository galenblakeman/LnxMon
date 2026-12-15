using System.Diagnostics;
using System.Globalization;

namespace MonCore.Linux.PerformanceTests;

public sealed record VulkanAdapter(string Id, string PciAddress, string Name)
{
    public override string ToString() => Name;

    internal string NvidiaId => $"GPU-{Id[..8]}-{Id[8..12]}-{Id[12..16]}-{Id[16..20]}-{Id[20..]}";
}

public readonly record struct GpuStressSample(double Seconds, int Phase, double FramesPerSecond,
    double? Temperature, double? Utilization)
{
    public static string PhaseName(int phase) => phase switch
    {
        0 => "Shader",
        1 => "Geometry",
        2 => "Texture",
        _ => "Warming up"
    };
}

public static class GpuStress
{
    public const int PreviewWidth = 256;
    public const int PreviewHeight = 144;
    public static async Task<VulkanAdapter[]> DiscoverAsync(string workerPath, CancellationToken token)
    {
        if (!File.Exists(workerPath)) return [];
        using var worker = Start(workerPath, "--list");
        var output = worker.StandardOutput.ReadToEndAsync();
        var error = worker.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await worker.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            if (worker.ExitCode != 0) throw new IOException((await error.ConfigureAwait(false)).Trim());
            return (await output.ConfigureAwait(false)).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.TrimEnd('\r').Split('\t', 3))
                .Where(parts => parts.Length == 3 && parts[0].Length == 32 && parts[0].All(Uri.IsHexDigit))
                .Select(parts => new VulkanAdapter(parts[0], parts[1], parts[2]))
                .ToArray();
        }
        finally
        {
            await FinishAsync(worker).ConfigureAwait(false);
            await Task.WhenAll(output, error).ConfigureAwait(false);
        }
    }

    public static async Task<string> RunAsync(string workerPath, VulkanAdapter adapter, int seconds, double? temperatureLimit,
        IProgress<GpuStressSample> progress, CancellationToken token, IProgress<byte[]>? preview = null)
    {
        using var sensors = new LinuxHardwareReader("/sys");

        LinuxGpuReading? Reading()
        {
            if (adapter.PciAddress.Length != 0 && sensors.Gpu(selectedDevice: adapter.PciAddress) is { } pci)
                return pci;
            return sensors.Gpu(selectedDevice: adapter.NvidiaId);
        }

        if (temperatureLimit is { } initialLimit)
        {
            var initial = Reading()?.Thermal?.TemperatureCelsius ??
                throw new InvalidOperationException("The selected GPU thermal limit requires a readable sensor.");
            if (initial >= initialLimit) return "Stopped · GPU temperature limit";
        }

        token.ThrowIfCancellationRequested();
        var duration = seconds.ToString(CultureInfo.InvariantCulture);
        using var worker = preview is null
            ? Start(workerPath, adapter.Id, duration)
            : Start(workerPath, adapter.Id, duration, "--preview");
        var error = worker.StandardError.ReadToEndAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds + 20));
        try
        {
            while (true)
            {
                // The worker publishes during warmup and measurement. A stalled driver must not suspend thermal checks.
                using var sampleDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                sampleDeadline.CancelAfter(TimeSpan.FromSeconds(5));
                var line = await worker.StandardOutput.ReadLineAsync(sampleDeadline.Token).ConfigureAwait(false);
                if (line is null) break;
                if (line.StartsWith("P\t", StringComparison.Ordinal))
                {
                    const int pixelBytes = PreviewWidth * PreviewHeight * 4;
                    if (preview is not null && line.Length == 2 + pixelBytes / 3 * 4)
                    {
                        var pixels = new byte[pixelBytes];
                        if (Convert.TryFromBase64Chars(line.AsSpan(2), pixels, out var written) && written == pixels.Length)
                            preview.Report(pixels);
                    }
                    continue;
                }

                var fields = line.Split('\t');
                if (fields.Length != 3 ||
                    !double.TryParse(fields[0], CultureInfo.InvariantCulture, out var elapsed) ||
                    !int.TryParse(fields[1], CultureInfo.InvariantCulture, out var phase) ||
                    !double.TryParse(fields[2], CultureInfo.InvariantCulture, out var rate))
                    continue;
                var reading = Reading();
                var temperature = reading?.Thermal?.TemperatureCelsius;
                progress.Report(new(elapsed, phase, rate, temperature, reading?.Load));
                if (temperatureLimit is not { } limit) continue;
                if (temperature is null) return "Stopped · GPU temperature unavailable";
                if (temperature >= limit) return "Stopped · GPU temperature limit";
            }

            await worker.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            if (worker.ExitCode != 0) throw new IOException($"GPU worker failed. {(await error.ConfigureAwait(false)).Trim()}");
            return "Completed";
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return temperatureLimit is not null
                ? "Stopped · GPU temperature monitoring interrupted"
                : throw new TimeoutException("The Vulkan GPU worker stopped responding.");
        }
        finally
        {
            await FinishAsync(worker).ConfigureAwait(false);
            await error.ConfigureAwait(false);
        }
    }

    private static Process Start(string workerPath, params string[] arguments)
    {
        var info = new ProcessStartInfo(workerPath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return Process.Start(info) ?? throw new IOException("Could not start the Vulkan GPU worker.");
    }

    private static async Task FinishAsync(Process worker)
    {
        worker.StandardInput.Close();
        using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try { await worker.WaitForExitAsync(grace.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { worker.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await worker.WaitForExitAsync().ConfigureAwait(false);
        }
    }
}
