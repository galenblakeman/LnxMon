using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.VisualTree;
using MonCore.Linux;

namespace LnxMon;

public partial class MainWindow
{
    private readonly string _incidentIndexDirectory = LinuxUsageArchiveStore.StatePath("incident-index");
    private int _incidentRefreshVersion;
    private bool _openingSavedIncident;

    private sealed record SavedIncidentRow(string Path, DateTime ModifiedUtc, bool Automatic)
    {
        public string Name => System.IO.Path.GetFileName(Path);
        public string Kind => Automatic ? "Automatic capture" : "Saved incident";
        public string Modified => ModifiedUtc.ToLocalTime().ToString("g");
    }

    private bool SavedIncidentsVisible => _historyWindow is not null && HistoryTabs.SelectedItem == SavedIncidentsTab;

    private void InitializeSavedIncidents()
    {
        HistoryTabs.SelectionChanged += async (_, e) =>
        {
            if (e.Source == HistoryTabs && SavedIncidentsVisible) await RefreshSavedIncidentsAsync();
        };
        RefreshIncidentsButton.Click += async (_, _) => await RefreshSavedIncidentsAsync();
        SavedIncidentList.SelectionChanged += (_, _) => UpdateSavedIncidentSelection();
        OpenSavedIncidentButton.Click += async (_, _) => await OpenSelectedSavedIncidentAsync();
        SavedIncidentList.DoubleTapped += async (_, e) =>
        {
            if (e.Source is Visual visual &&
                visual.FindAncestorOfType<ListBoxItem>(includeSelf: true) is not null)
                await OpenSelectedSavedIncidentAsync();
        };
        SavedIncidentList.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter || SavedIncidentList.SelectedItem is null) return;
            e.Handled = true;
            await OpenSelectedSavedIncidentAsync();
        };
    }

    private void UpdateSavedIncidentSelection()
    {
        var selected = SavedIncidentList.SelectedItem as SavedIncidentRow;
        OpenSavedIncidentButton.IsEnabled = selected is not null && !_openingSavedIncident;
        SavedIncidentPath.Text = selected?.Path ?? "";
    }

    private async Task OpenSelectedSavedIncidentAsync()
    {
        if (_openingSavedIncident || SavedIncidentList.SelectedItem is not SavedIncidentRow selected) return;
        ++_incidentRefreshVersion;
        _openingSavedIncident = true;
        UpdateSavedIncidentSelection();
        try
        {
            await OpenIncidentFileAsync(selected.Path);
        }
        finally
        {
            _openingSavedIncident = false;
            UpdateSavedIncidentSelection();
        }
    }

    private async Task RefreshSavedIncidentsAsync()
    {
        if (!SavedIncidentsVisible) return;
        var version = ++_incidentRefreshVersion;
        var result = await Task.Run(ReadSavedIncidents);
        if (version != _incidentRefreshVersion || !SavedIncidentsVisible) return;

        var selected = (SavedIncidentList.SelectedItem as SavedIncidentRow)?.Path;
        SavedIncidentList.ItemsSource = result.Rows;
        SavedIncidentList.SelectedItem = result.Rows.FirstOrDefault(row => row.Path == selected);
        SavedIncidentsStatus.Text = result.Rows.Length switch
        {
            0 => "No incidents found. Save an incident or open an existing file to add it here.",
            1 => "1 incident",
            _ => $"{result.Rows.Length} incidents"
        };
        if (result.Errors.Length > 0) SavedIncidentsStatus.Text += $" · {string.Join(" · ", result.Errors)}";
        UpdateSavedIncidentSelection();
    }

    private (SavedIncidentRow[] Rows, string[] Errors) ReadSavedIncidents()
    {
        var rows = new Dictionary<string, SavedIncidentRow>(StringComparer.Ordinal);
        var errors = new List<string>();

        void Add(string path, bool automatic)
        {
            if (!Path.IsPathFullyQualified(path)) return;
            var file = new FileInfo(path);
            if (file.Exists) rows.TryAdd(file.FullName, new SavedIncidentRow(file.FullName, file.LastWriteTimeUtc, automatic));
        }

        try
        {
            foreach (var folder in new[] { _captureDirectory, CaptureReportOptions.DefaultFolder }.Distinct(StringComparer.Ordinal))
                if (Directory.Exists(folder))
                    foreach (var path in Directory.EnumerateFiles(folder, "Auto-*.lnxincident")) Add(path, automatic: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errors.Add("Automatic captures could not be listed");
        }

        try
        {
            if (Directory.Exists(_incidentIndexDirectory))
                foreach (var entry in Directory.EnumerateFiles(_incidentIndexDirectory, "*.path"))
                {
                    try
                    {
                        var path = File.ReadAllText(entry);
                        Add(path, automatic: Path.GetFileName(path).StartsWith("Auto-", StringComparison.Ordinal));
                    }
                    catch (FileNotFoundException) { }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        const string error = "Some saved files could not be listed";
                        if (!errors.Contains(error)) errors.Add(error);
                    }
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errors.Add("Saved files could not be listed");
        }

        return (rows.Values.OrderByDescending(row => row.ModifiedUtc).ThenBy(row => row.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(row => row.Path, StringComparer.Ordinal).ToArray(), errors.ToArray());
    }

    private async Task RememberIncidentAsync(string path)
    {
        try
        {
            await Task.Run(() =>
            {
                var fullPath = Path.GetFullPath(path);
                var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(fullPath)));
                if (OperatingSystem.IsLinux())
                    Directory.CreateDirectory(_incidentIndexDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                else
                    Directory.CreateDirectory(_incidentIndexDirectory);
                var entry = Path.Combine(_incidentIndexDirectory, $"{key}.path");
                if (File.Exists(entry)) return;

                var temporary = Path.Combine(_incidentIndexDirectory, $"{Guid.NewGuid():N}.tmp");
                try
                {
                    File.WriteAllText(temporary, fullPath);
                    File.Move(temporary, entry, overwrite: true);
                }
                finally
                {
                    File.Delete(temporary);
                }
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowHistoryNotice($"Could not add the file to Saved Incidents: {ex.Message}");
        }
    }
}
