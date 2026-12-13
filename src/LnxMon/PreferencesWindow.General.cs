using MonCore.Linux;

namespace LnxMon;

public partial class PreferencesWindow
{
    private LinuxLoginStartup? _loginStartup;
    private bool _updatingLoginCheckbox;

    private void InitializeLoginStartup()
    {
        if (!OperatingSystem.IsLinux())
        {
            LoginStatus.IsVisible = true;
            LoginStatus.Text = "Desktop login startup is available on Linux.";
            return;
        }

        _loginStartup = LinuxLoginStartup.Current(Path.GetFullPath(Environment.GetCommandLineArgs()[0]));
        Opened += async (_, _) => await UpdateLoginStartupAsync(null);
        OpenAtLogin.IsCheckedChanged += async (_, _) =>
        {
            if (!_updatingLoginCheckbox) await UpdateLoginStartupAsync(OpenAtLogin.IsChecked == true);
        };
    }

    private async Task UpdateLoginStartupAsync(bool? enabled)
    {
        if (_loginStartup is not { } startup) return;
        OpenAtLogin.IsEnabled = false;
        _updatingLoginCheckbox = true;
        var previous = enabled is { } requested && !requested;
        try
        {
            OpenAtLogin.IsChecked = await Task.Run(() =>
            {
                if (enabled is { } value) startup.SetEnabled(value);
                return startup.IsEnabled();
            });
            LoginStatus.IsVisible = false;
        }
        catch (Exception ex) when (IsPreferenceIoError(ex))
        {
            OpenAtLogin.IsChecked = previous;
            LoginStatus.IsVisible = true;
            LoginStatus.Text = $"Login startup: {ex.Message}";
        }
        finally
        {
            _updatingLoginCheckbox = false;
            OpenAtLogin.IsEnabled = true;
        }
    }

    private static bool IsPreferenceIoError(Exception error) => error is IOException or UnauthorizedAccessException;
}
