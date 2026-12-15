using System.Diagnostics;
using System.Text.Json;

namespace MonCore.Linux.PerformanceTests;

public sealed record DiskPass(double WriteRate, double ReadRate);

public static class DiskBenchmark
{
    private const long MiB = 1024 * 1024;
    private static string? FindFio() =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Where(Path.IsPathFullyQualified)
            .Select(directory => Path.Combine(directory, "fio"))
            .FirstOrDefault(File.Exists);

    public static bool IsAvailable => FindFio() is not null;

    public static long AvailableSpace(string folder)
    {
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
            throw new IOException("Choose an existing local folder.");
        var volume = new DriveInfo(folder);
        if (!IsLocalStorage(volume.DriveFormat))
            throw new IOException("Choose a supported local filesystem.");
        return volume.AvailableFreeSpace;
    }

    private static bool IsLocalStorage(string format) => format is
        "ext2" or "ext3" or "ext4" or "btrfs" or "xfs" or "zfs" or "f2fs" or "vfat" or "exfat" or
        "ntfs" or "ntfs3" or "jfs" or "bcachefs" or "nilfs2" or "reiserfs";

    public static async Task<DiskPass[]> RunAsync(string folder, int sizeMiB, int count,
        IProgress<DiskPass> progress, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var fio = FindFio() ?? throw new InvalidOperationException("Install the fio storage benchmark package.");
        if (sizeMiB is not (256 or 1024 or 2048) || count is not (1 or 3 or 5))
            throw new ArgumentOutOfRangeException(nameof(sizeMiB), "Select a supported file size and pass count.");
        token.ThrowIfCancellationRequested();
        var size = sizeMiB * MiB;
        if (AvailableSpace(folder) < size + 64 * MiB)
            throw new IOException("The selected filesystem has insufficient free space.");
        // Keep the scratch directory on the selected filesystem and private to this user.
        var path = Path.Combine(folder, $".lnxmon-disk-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var file = Path.Combine(path, "test.bin");
        try
        {
            var passes = new DiskPass[count];
            for (var index = 0; index < count; index++)
            {
                token.ThrowIfCancellationRequested();
                using (new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                var write = await MeasureAsync(fio, path, size, "write", token).ConfigureAwait(false);
                var read = await MeasureAsync(fio, path, size, "read", token).ConfigureAwait(false);
                File.Delete(file);
                progress.Report(passes[index] = new(write, read));
            }
            return passes;
        }
        finally
        {
            File.Delete(file);
            Directory.Delete(path);
        }
    }

    private static async Task<double> MeasureAsync(string fio, string directory, long bytes, string direction, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(fio)
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            ArgumentList =
            {
                "--name=lnxmon", "--filename=test.bin", "--output-format=json", "--ioengine=psync",
                "--direct=1", "--iodepth=1", "--bs=1m", $"--size={bytes}", $"--rw={direction}",
                "--fallocate=none", "--refill_buffers=1", "--create_on_open=0"
            }
        };
        if (direction == "write") info.ArgumentList.Add("--end_fsync=1");

        var started = Stopwatch.GetTimestamp();
        using var process = Process.Start(info) ?? throw new IOException("Could not start fio.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(output, error).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            throw new TimeoutException("fio did not finish within five minutes.");
        }

        var elapsed = Stopwatch.GetElapsedTime(started);
        var detail = await error.ConfigureAwait(false);
        var json = await output.ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new IOException($"Direct {direction} failed. {detail.Trim()}");

        using var result = JsonDocument.Parse(json);
        var job = result.RootElement.GetProperty("jobs")[0];
        if (job.GetProperty("error").GetInt32() != 0 ||
            job.GetProperty(direction).GetProperty("io_bytes").GetInt64() != bytes)
            throw new IOException($"fio did not complete the requested direct {direction}.");
        return bytes / elapsed.TotalSeconds / 1_000_000;
    }
}
