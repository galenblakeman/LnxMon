using Avalonia.Threading;
using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Styling;
using LnxMon;

var state = Directory.CreateTempSubdirectory("lnxmon-check-");
foreach (var kind in new[] { "STATE", "CONFIG", "DATA" })
    Environment.SetEnvironmentVariable($"XDG_{kind}_HOME", Path.Combine(state.FullName, kind));

try
{
    RunChecks();
}
finally
{
    state.Delete(recursive: true);
}

static void RunChecks()
{
    AppBuilder.Configure<App>().UsePlatformDetect().SetupWithoutStarting();
    var dashboard = new MainWindow();
    // An independent window lets History remain visible with the dashboard hidden.
    var history = new Window();
    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
    var type = typeof(MainWindow);
    type.GetField("_historyWindow", flags)!.SetValue(dashboard, history);
    var create = type.GetMethod("CreatePreferencesWindow", flags)!;
    var general = Enum.Parse(create.GetParameters()[0].ParameterType, "General");
    var show = type.GetMethod("ShowPreferencesDialogAsync", flags)!;

    foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
    {
        Application.Current!.RequestedThemeVariant = theme;
        dashboard.Show();
        if (dashboard.ActualThemeVariant != theme) throw new Exception($"Expected {theme}");
        foreach (var section in new[] { "Chart", "Activity" })
        {
            var button = dashboard.FindControl<Button>($"Toggle{section}Panel")!;
            Check("Collapse");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check("Expand");
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check("Collapse");

            void Check(string action)
            {
                var expected = $"{action} {section.ToLowerInvariant()}";
                if (button.Content is null || AutomationProperties.GetName(button) != expected ||
                    !Equals(ToolTip.GetTip(button), expected))
                    throw new Exception($"{theme} expected icon, name and tooltip for {expected}");
            }
        }

        foreach (var mainVisible in new[] { true, false })
        foreach (var historyVisible in new[] { false, true })
        {
            if (mainVisible) dashboard.Show(); else dashboard.Hide();
            if (historyVisible) history.Show(); else history.Hide();
            var expected = historyVisible ? history : mainVisible ? dashboard : null;
            var dialog = (Window)create.Invoke(dashboard, [general])!;
            var task = (Task)show.Invoke(dashboard, [dialog])!;
            if (dialog.IsVisible != (expected != null) || dialog.Owner != expected ||
                task.IsCompleted != (expected == null))
                throw new Exception($"{theme} owner mismatch for dashboard={mainVisible}, history={historyVisible}");
            if (dialog.IsVisible) dialog.Close();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            if (!task.IsCompleted)
            {
                task.GetAwaiter().OnCompleted(timeout.Cancel);
                Dispatcher.UIThread.MainLoop(timeout.Token);
            }
            if (!task.IsCompletedSuccessfully) throw new Exception("Preferences failed to complete", task.Exception);
        }
        Console.WriteLine($"{theme} passed both collapse controls and four Preferences owner cases");
    }
    history.Close();
    dashboard.Close();
}
