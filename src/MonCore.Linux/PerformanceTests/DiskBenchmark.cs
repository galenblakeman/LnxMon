using System.Diagnostics;
using System.Globalization;

namespace MonCore.Linux.PerformanceTests;

public sealed record DiskPass(double WriteRate, double ReadRate);

public static class DiskBenchmark
{
    private const long MiB = 1024 * 1024;
    public static long AvailableSpace(string folder)
    {
        if (!Path.IsPathFullyQualified(folder) || !Directory.Exists(folder))
            throw new IOException("Choose an existing local folder.");
        var volume = new DriveInfo(folder);
        if (!IsLocalStorage(volume.DriveFormat))
            throw new IOException("The selected filesystem does not support this direct I/O test. Choose a folder on a supported local filesystem.");
        return volume.AvailableFreeSpace;
    }

    private static bool IsLocalStorage(string format) => format is
        "ext2" or "ext3" or "ext4" or "btrfs" or "xfs" or "zfs" or "f2fs" or "vfat" or "exfat" or
        "ntfs" or "ntfs3" or "jfs" or "bcachefs" or "nilfs2" or "reiserfs";

    public static async Task<DiskPass[]> RunAsync(string worker, string folder, int sizeMiB, int count,
        IProgress<DiskPass> progress, CancellationToken token)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        if (!File.Exists(worker)) throw new IOException("The bundled disk test worker is unavailable.");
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
                var pass = await MeasureAsync(worker, path, sizeMiB, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                progress.Report(passes[index] = pass);
            }
            return passes;
        }
        finally
        {
            File.Delete(file);
            Directory.Delete(path);
        }
    }

    private static async Task<DiskPass> MeasureAsync(string worker, string directory, int sizeMiB, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(worker)
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            ArgumentList = { sizeMiB.ToString(CultureInfo.InvariantCulture) }
        };

        using var process = Process.Start(info) ?? throw new IOException("Could not start the disk test worker.");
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
            throw new TimeoutException("The disk test pass did not finish within five minutes.");
        }

        var detail = (await error.ConfigureAwait(false)).Trim();
        var sample = (await output.ConfigureAwait(false)).Trim();
        if (process.ExitCode != 0)
            throw new IOException(detail.Length > 0 ? detail : "The disk test worker did not complete.");

        var values = sample.Split('\t');
        if (values.Length != 2 || !ParseRate(values[0], out var write) || !ParseRate(values[1], out var read))
            throw new IOException("The disk test worker returned invalid measurements.");
        return new(write, read);
    }

    private static bool ParseRate(string value, out double rate) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out rate) &&
        double.IsFinite(rate) && rate > 0;
}
