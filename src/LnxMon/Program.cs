using System.Text.Json;
using Avalonia;
using MonCore.Linux;
using MonCore.Linux.PerformanceTests;

namespace LnxMon;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is [CpuStress.WorkerArgument, var duration] && int.TryParse(duration, out var seconds))
            return CpuStress.RunWorker(seconds);
        if (args is ["--collect"]) return RunCollector();

        if (!OperatingSystem.IsLinux())
        {
            RunDesktop(args);
            return 0;
        }

        var toggle = args is ["--toggle"];
        FileStream lease;
        try
        {
            var path = LinuxUsageArchiveStore.StatePath(".desktop.lock");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            lease = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex)
        {
            if (GlobalShowShortcut.TrySignal(toggle)) return 0;
            Console.Error.WriteLine($"Could not open LnxMon desktop state: {ex.Message}");
            return 1;
        }
        catch (UnauthorizedAccessException ex)
        {
            Console.Error.WriteLine($"Could not open LnxMon desktop state: {ex.Message}");
            return 1;
        }

        using (lease) RunDesktop(toggle ? [] : args);
        return 0;
    }

    private static int RunCollector()
    {
        try
        {
            LinuxBackgroundCollection.RunUntilTerminatedAsync().GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                                       or JsonException or PlatformNotSupportedException)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private static void RunDesktop(string[] args) =>
        AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
}
