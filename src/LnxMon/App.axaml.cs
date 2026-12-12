using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace LnxMon;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow();
            desktop.MainWindow = window;
            if (OperatingSystem.IsLinux())
            {
                var shortcut = new GlobalShowShortcut(window.ToggleVisibilityFromShortcut, window.ActivateFromLaunch);
                window.GlobalShortcutStatus = () => shortcut.Status;
                desktop.Exit += (_, _) => shortcut.Dispose();
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}
