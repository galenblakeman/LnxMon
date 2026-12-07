using System.Text.Json;
using Avalonia;
using Avalonia.Styling;
using MonCore.Linux;
using MonCore.Monitoring;

namespace LnxMon;

public partial class MainWindow
{
    private static readonly ThemeVariant[] Themes = [ThemeVariant.Default, ThemeVariant.Light, ThemeVariant.Dark];
    private readonly string _preferencesPath = LinuxUsageArchiveStore.StatePath(Path.Combine("preferences", "settings.json"));
    private Task _preferencesWrite = Task.CompletedTask;
    private string? _bootId;
    private bool _preferencesLoaded;

    private void InitializePreferences()
    {
        ThemeBox.ItemsSource = new[] { "System theme", "Light", "Dark" };
        ThemeBox.SelectedIndex = 0;
        ThemeBox.SelectionChanged += (_, _) =>
        {
            if (Application.Current is { } application && ThemeBox.SelectedIndex >= 0)
                application.RequestedThemeVariant = Themes[ThemeBox.SelectedIndex];
            SavePreferences();
        };
        SortBox.SelectionChanged += (_, _) => SavePreferences();
        GroupProcessesBox.IsCheckedChanged += (_, _) => SavePreferences();
        CompactBox.IsCheckedChanged += (_, _) => SavePreferences();
        HistoryModeBox.SelectionChanged += (_, _) => SavePreferences();
    }

    private async Task LoadPreferencesAsync()
    {
        _bootId = LinuxUsageArchiveStore.ReadBootId();
        var token = _stopping.Token;
        try
        {
            var preferences = await Task.Run(async () =>
            {
                if (!File.Exists(_preferencesPath)) return null;
                await using var file = File.OpenRead(_preferencesPath);
                if (file.Length > 1_048_576) throw new InvalidDataException("Settings exceed 1 MiB.");
                return await JsonSerializer.DeserializeAsync<Preferences>(file, cancellationToken: token)
                    ?? throw new InvalidDataException("Settings are empty.");
            });
            if (token.IsCancellationRequested) return;
            if (preferences is { Version: 1 })
            {
                Volatile.Write(ref _primaryDiskId, preferences.PrimaryDisk);
                Volatile.Write(ref _secondaryDiskId, preferences.SecondaryDisk);
                Volatile.Write(ref _networkInterfaceId, preferences.NetworkInterface);
                SortBox.SelectedIndex = Math.Clamp(preferences.ProcessSort, 0, SortBox.ItemCount - 1);
                GroupProcessesBox.IsChecked = preferences.GroupProcesses;
                CompactBox.IsChecked = preferences.Compact;
                ThemeBox.SelectedIndex = Math.Clamp(preferences.Theme, 0, Themes.Length - 1);
                HistoryModeBox.SelectedIndex = Math.Clamp(preferences.Chart, 0, HistoryModeBox.ItemCount - 1);
                var pins = preferences.Pins ?? [];
                _pins.Restore(pins.Where(pin => pin is not null && (pin.Grouped || preferences.BootId == _bootId)));
                UpdateProcessRetention();
            }
            else if (preferences is not null) throw new InvalidDataException("Unsupported settings version.");
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            PreferencesStatusText.Text = $"Could not load settings: {ex.Message}";
        }
        finally
        {
            _preferencesLoaded = true;
        }
    }

    private void SavePreferences()
    {
        if (!_preferencesLoaded || _stopping.IsCancellationRequested) return;
        var preferences = new Preferences(1, _primaryDiskId, _secondaryDiskId, _networkInterfaceId, _bootId,
            _pins.Snapshot(), SortBox.SelectedIndex, GroupProcessesBox.IsChecked == true, CompactBox.IsChecked == true,
            ThemeBox.SelectedIndex, HistoryModeBox.SelectedIndex);
        _preferencesWrite = WritePreferencesAsync(_preferencesWrite, preferences);
    }

    private async Task WritePreferencesAsync(Task previous, Preferences preferences)
    {
        await previous;
        try
        {
            await Task.Run(async () =>
            {
                if (!OperatingSystem.IsLinux()) return;
                var directory = Path.GetDirectoryName(_preferencesPath)!;
                Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                var temporary = Path.Combine(directory, $"settings-{Guid.NewGuid():N}.tmp");
                try
                {
                    await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        await JsonSerializer.SerializeAsync(file, preferences);
                    File.Move(temporary, _preferencesPath, overwrite: true);
                }
                finally
                {
                    File.Delete(temporary);
                }
            });
            PreferencesStatusText.Text = "Settings saved.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            PreferencesStatusText.Text = $"Could not save settings: {ex.Message}";
        }
    }

    private sealed record Preferences(int Version, string? PrimaryDisk, string? SecondaryDisk,
        string? NetworkInterface, string? BootId, SavedProcessPin[]? Pins, int ProcessSort, bool GroupProcesses,
        bool Compact, int Theme, int Chart);
}
