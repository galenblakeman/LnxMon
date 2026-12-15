using System.Diagnostics;
using System.Globalization;

namespace MonCore.Linux.PerformanceTests;

public readonly record struct CpuCoreSample(int Id, double? Utilization);

public readonly record struct CpuStressSample(double Seconds, double MillionsPerSecond, double? Temperature, double? Utilization)
{
    public IReadOnlyList<CpuCoreSample> Cores { get; init; } = [];
}

public static class CpuStress
{
    public const string WorkerArgument = "--internal-cpu-stress-worker";
    private const int Batch = 16384;
    private const int RampSeconds = 5;

    public static async Task<string> RunAsync(int seconds, double? temperatureLimit,
        IProgress<CpuStressSample> progress, CancellationToken token)
    {
        if (seconds is < 10 or > 600) throw new ArgumentOutOfRangeException(nameof(seconds));
        using var sensors = new LinuxHardwareReader("/sys");
        double? Temperature() => sensors.CpuTemperature()?.Celsius;
        if (temperatureLimit is { } initialLimit)
        {
            var initial = Temperature() ??
                throw new InvalidOperationException("The CPU thermal limit requires a readable package sensor.");
            if (initial >= initialLimit) return "Stopped · CPU temperature limit";
        }

        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (Path.GetFileNameWithoutExtension(info.FileName) == "dotnet")
            info.ArgumentList.Add(System.Reflection.Assembly.GetEntryAssembly()!.Location);
        info.ArgumentList.Add(WorkerArgument);
        info.ArgumentList.Add(seconds.ToString(CultureInfo.InvariantCulture));
        token.ThrowIfCancellationRequested();
        using var worker = Process.Start(info) ?? throw new IOException("Could not start the CPU worker.");
        var error = worker.StandardError.ReadToEndAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds + RampSeconds + 10));
        var outcome = "Completed";
        var previous = CpuCounters();
        try
        {
            while (true)
            {
                using var sampleDeadline = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                sampleDeadline.CancelAfter(TimeSpan.FromSeconds(5));
                var line = await worker.StandardOutput.ReadLineAsync(sampleDeadline.Token).ConfigureAwait(false);
                if (line is null) break;
                var separator = line.IndexOf(' ');
                if (separator < 0 ||
                    !double.TryParse(line.AsSpan(0, separator), CultureInfo.InvariantCulture, out var elapsed) ||
                    !double.TryParse(line.AsSpan(separator + 1), CultureInfo.InvariantCulture, out var rate))
                    continue;

                var reading = Temperature();
                var current = CpuCounters();
                var utilization = Utilization(current.Total, previous.Total);
                var cores = current.Cores.Select(core =>
                    new CpuCoreSample(core.Key, Utilization(core.Value, previous.Cores.GetValueOrDefault(core.Key)))).ToArray();
                previous = current;
                progress.Report(new CpuStressSample(elapsed, rate, reading, utilization) { Cores = cores });
                if (temperatureLimit is not { } limit) continue;
                if (reading is not null && reading < limit) continue;
                outcome = reading is null ? "Stopped · CPU temperature unavailable" : "Stopped · CPU temperature limit";
                break;
            }

            if (outcome == "Completed")
            {
                await worker.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                if (worker.ExitCode != 0) throw new IOException($"CPU worker failed. {(await error.ConfigureAwait(false)).Trim()}");
            }
            return outcome;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return temperatureLimit is not null
                ? "Stopped · CPU temperature monitoring interrupted"
                : throw new TimeoutException("The CPU worker stopped responding.");
        }
        finally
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
            await error.ConfigureAwait(false);
        }
    }

    private static double? Utilization(RawCpu? current, RawCpu? previous)
    {
        if (current is null || previous is null || current.Total <= previous.Total || current.Idle < previous.Idle)
            return null;
        var total = current.Total - previous.Total;
        var idle = current.Idle - previous.Idle;
        return idle <= total ? 100 * (1 - (double)idle / total) : null;
    }

    private static (RawCpu? Total, Dictionary<int, RawCpu> Cores) CpuCounters()
    {
        try
        {
            RawCpu? total = null;
            var cores = new Dictionary<int, RawCpu>();
            foreach (var line in File.ReadLines("/proc/stat"))
            {
                if (line.StartsWith("cpu ", StringComparison.Ordinal))
                    total = LinuxProcReader.ParseCpu(line);
                else if (line.StartsWith("cpu", StringComparison.Ordinal) && line.IndexOf(' ') is > 3 and var end &&
                    int.TryParse(line.AsSpan(3, end - 3), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                    cores[id] = LinuxProcReader.ParseCpu(line);
                else break;
            }

            return (total, cores);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (null, []);
        }
    }

    public static int RunWorker(int seconds)
    {
        if (seconds is < 10 or > 600) return 2;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(seconds + RampSeconds));
        _ = Task.Run(() =>
        {
            // The parent keeps stdin open for the lifetime of the run.
            Console.In.Read();
            try { stop.Cancel(); }
            catch (ObjectDisposedException) { }
        });
        var clock = Stopwatch.StartNew();
        var count = Math.Max(1, Environment.ProcessorCount);
        var iterations = new long[count];
        var workers = new List<Thread>(count);
        for (var i = 0; i < count; i++)
        {
            var index = i;
            var worker = new Thread(() =>
            {
                if (stop.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(RampSeconds * (double)index / count))) return;
                var value = unchecked((ulong)index + 1);
                while (!stop.IsCancellationRequested)
                {
                    for (var step = 0; step < Batch; step++)
                        value = unchecked((value ^ (value >> 17)) * 0x9E3779B185EBCA87UL + 1);
                    Interlocked.Add(ref iterations[index], Batch);
                }
                GC.KeepAlive(value);
            }) { IsBackground = true };
            workers.Add(worker);
            worker.Start();
        }

        long Total()
        {
            long total = 0;
            for (var index = 0; index < iterations.Length; index++) total += Interlocked.Read(ref iterations[index]);
            return total;
        }

        long baseline = 0;
        try
        {
            while (!stop.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(1)))
            {
                var elapsed = clock.Elapsed.TotalSeconds - RampSeconds;
                if (elapsed <= 0.5)
                {
                    baseline = Total();
                    Console.WriteLine(FormattableString.Invariant($"{clock.Elapsed.TotalSeconds:F3} 0"));
                    continue;
                }

                Console.WriteLine(FormattableString.Invariant($"{clock.Elapsed.TotalSeconds:F3} {(Total() - baseline) / elapsed / 1_000_000:F3}"));
            }
        }
        finally
        {
            stop.Cancel();
            foreach (var worker in workers) worker.Join();
        }
        return 0;
    }
}
