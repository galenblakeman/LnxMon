using Avalonia;

namespace LnxMon;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (OperatingSystem.IsLinux() && args is ["--toggle"])
        {
            if (GlobalShowShortcut.TrySignal()) return;
            args = [];
        }
        AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }
}
