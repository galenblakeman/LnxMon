using System.Text.Json;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;

namespace LnxMon;

public partial class PreferencesWindow
{
    private static readonly FilePickerFileType PaletteFile = new("Chart palettes") { Patterns = ["*.json"] };
    private readonly List<NamedChartPalette> _customPalettes = [];
    private bool _refreshingPaletteChoices;

    private sealed record PaletteOption(string Name, int Index, Guid? Id = null)
    {
        public override string ToString() => Name;
    }

    private void InitializePaletteLibrary(MonitorAppearance appearance)
    {
        PaletteChoice.ItemTemplate = new FuncDataTemplate<PaletteOption>((option, _) =>
        {
            if (option is null) return new TextBlock();
            return PaletteSwatches(option.Name, PaletteOptionColors(option));
        });
        CustomPaletteList.ItemTemplate = new FuncDataTemplate<NamedChartPalette>((entry, _) =>
            PaletteSwatches(entry.Name, entry.Colors));
        _customPalettes.AddRange(appearance.Library ?? []);
        CustomPaletteList.SelectionChanged += (_, _) => UpdatePaletteButtons();
        NewPaletteButton.Click += async (_, _) => await EditPaletteAsync();
        EditPaletteButton.Click += async (_, _) =>
        {
            if (CustomPaletteList.SelectedItem is NamedChartPalette entry) await EditPaletteAsync(entry);
        };
        DuplicatePaletteButton.Click += async (_, _) =>
        {
            if (CustomPaletteList.SelectedItem is NamedChartPalette entry) await EditPaletteAsync(entry, duplicate: true);
        };
        UsePaletteButton.Click += (_, _) =>
        {
            if (CustomPaletteList.SelectedItem is NamedChartPalette entry) RefreshPaletteLibrary(MonitorAppearance.CustomIndex, entry.Id);
        };
        DeletePaletteButton.Click += (_, _) => DeleteSelectedPalette();
        ImportPalettesButton.Click += async (_, _) => await ImportPalettesAsync();
        ExportPalettesButton.Click += async (_, _) => await ExportPalettesAsync(_customPalettes.ToArray());
        ExportPaletteButton.Click += async (_, _) =>
        {
            if (CustomPaletteList.SelectedItem is NamedChartPalette entry) await ExportPalettesAsync([entry]);
        };
        RefreshPaletteLibrary(appearance.Palette, appearance.CustomId, refreshPreview: false);
    }

    private PaletteColors PaletteOptionColors(PaletteOption option)
    {
        var preset = AppearanceCatalog.Presets[option.Index] ?? AppearanceCatalog.Presets[0]!;
        return _customPalettes.FirstOrDefault(entry => entry.Id == option.Id)?.Colors
            ?? (ActualThemeVariant == ThemeVariant.Dark ? preset.Dark : preset.Light);
    }

    private void DeleteSelectedPalette()
    {
        if (CustomPaletteList.SelectedItem is not NamedChartPalette entry) return;
        var active = PaletteChoice.SelectedItem as PaletteOption;
        _customPalettes.Remove(entry);
        if (active is { } selection && selection.Id != entry.Id)
            RefreshPaletteLibrary(selection.Index, selection.Id);
        else
            RefreshPaletteLibrary(0, null);
        PaletteStatus.Text = $"“{entry.Name}” will be removed when you save Preferences.";
    }

    private static Control PaletteSwatches(string name, PaletteColors colors)
    {
        var label = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        foreach (var color in colors.ToArray())
            strip.Children.Add(new Border
            {
                Width = 9, Height = 9, CornerRadius = new CornerRadius(2),
                Background = new SolidColorBrush(Color.Parse(color))
            });
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        AutomationProperties.SetName(row, name);
        ToolTip.SetTip(row, name);
        Grid.SetColumn(strip, 1);
        row.Children.Add(label);
        row.Children.Add(strip);
        return row;
    }

    private void RefreshPaletteLibrary(int index, Guid? custom, bool refreshPreview = true)
    {
        var existingSelection = (CustomPaletteList.SelectedItem as NamedChartPalette)?.Id;
        var named = _customPalettes.OrderBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var builtIns = AppearanceCatalog.Presets.Select((preset, id) => (Preset: preset, Id: id))
            .Where(item => item.Preset is not null)
            .Select(item => new PaletteOption(item.Preset!.Name, item.Id))
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var options = builtIns.Concat(named.Select(entry => new PaletteOption(entry.Name, MonitorAppearance.CustomIndex, entry.Id))).ToArray();
        _refreshingPaletteChoices = true;
        try
        {
            List<object> items = [HeadingItem("Built-in palettes"), .. builtIns];
            if (named.Length > 0)
            {
                items.Add(HeadingItem("Custom palettes"));
                items.AddRange(options.Where(option => option.Id is not null));
            }
            PaletteChoice.ItemsSource = items;
            PaletteChoice.SelectedItem = options.FirstOrDefault(option => option.Index == index && option.Id == custom)
                ?? options.First(option => option.Index == 0);
            CustomPaletteList.ItemsSource = named;
            CustomPaletteList.SelectedItem = named.FirstOrDefault(entry => entry.Id == (custom ?? existingSelection));
        }
        finally { _refreshingPaletteChoices = false; }

        UpdatePaletteButtons();
        if (refreshPreview) RefreshPreview();
    }

    private void FollowThemePalette(string previousTheme, string theme)
    {
        if (PaletteChoice.SelectedItem is not PaletteOption { Id: null } current) return;

        var nextIndex = AppearanceCatalog.PaletteAfterThemeChange(previousTheme, theme, current.Index);
        if (nextIndex == current.Index) return;
        var next = PaletteChoice.Items.OfType<PaletteOption>().FirstOrDefault(palette => palette.Index == nextIndex);
        if (next is null) return;

        _refreshingPaletteChoices = true;
        try { PaletteChoice.SelectedItem = next; }
        finally { _refreshingPaletteChoices = false; }
    }

    private static ComboBoxItem HeadingItem(string label) => new()
    {
        Content = label,
        IsEnabled = false,
        Focusable = false,
        FontWeight = Avalonia.Media.FontWeight.SemiBold
    };

    private void UpdatePaletteButtons()
    {
        var selected = CustomPaletteList.SelectedItem is NamedChartPalette;
        var available = _customPalettes.Count < NamedChartPalette.Limit;
        NewPaletteButton.IsEnabled = ImportPalettesButton.IsEnabled = available;
        DuplicatePaletteButton.IsEnabled = selected && available;
        UsePaletteButton.IsEnabled = EditPaletteButton.IsEnabled = DeletePaletteButton.IsEnabled = ExportPaletteButton.IsEnabled = selected;
        ExportPalettesButton.IsEnabled = _customPalettes.Count > 0;
        CustomPaletteList.IsVisible = _customPalettes.Count > 0;
        EmptyPaletteLibrary.IsVisible = !CustomPaletteList.IsVisible;
    }

    private async Task EditPaletteAsync(NamedChartPalette? source = null, bool duplicate = false)
    {
        if (!CanEditPalette(source, duplicate)) return;

        var editor = CreatePaletteEditor(source, duplicate);
        var saved = await editor.ShowDialog<NamedChartPalette?>(this);
        if (saved is not null) ApplyEditedPalette(saved);
    }

    private bool CanEditPalette(NamedChartPalette? source, bool duplicate) =>
        (source is not null && !duplicate) || _customPalettes.Count < NamedChartPalette.Limit;

    private PaletteEditorWindow CreatePaletteEditor(NamedChartPalette? source, bool duplicate)
    {
        var appearance = SelectedAppearance();
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        var (id, name, taken) = PaletteEditorIdentity(source, duplicate);
        var colors = source?.Colors ?? appearance.OriginalColors(dark);
        var editor = new PaletteEditorWindow(PaletteEditorTitle(source, duplicate), name, colors, id, taken)
        {
            RequestedThemeVariant = ActualThemeVariant
        };
        appearance.ApplySurfaces(editor.Resources, dark);
        return editor;
    }

    private (Guid Id, string Name, string[] Taken) PaletteEditorIdentity(NamedChartPalette? source, bool duplicate)
    {
        var id = duplicate ? Guid.NewGuid() : source?.Id ?? Guid.NewGuid();
        var taken = _customPalettes.Where(entry => entry.Id != id).Select(entry => entry.Name).ToArray();
        return (id, PaletteEditorName(source, duplicate, taken), taken);
    }

    private static string PaletteEditorName(NamedChartPalette? source, bool duplicate, string[] taken) =>
        duplicate ? NamedChartPalette.UniqueName(source!.Name, taken) : source?.Name ?? "";

    private static string PaletteEditorTitle(NamedChartPalette? source, bool duplicate) =>
        duplicate ? "Duplicate palette" : source is null ? "New palette" : "Edit palette";

    private void ApplyEditedPalette(NamedChartPalette saved)
    {
        _customPalettes.RemoveAll(entry => entry.Id == saved.Id);
        _customPalettes.Add(saved);
        RefreshPaletteLibrary(MonitorAppearance.CustomIndex, saved.Id);
        PaletteStatus.Text = $"“{saved.Name}” is selected. Save Preferences to apply it.";
    }

    private async Task ImportPalettesAsync()
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Import chart palettes",
                FileTypeFilter = [PaletteFile]
            });
            if (files.Count == 0) return;
            await ImportPaletteFileAsync(files[0]);
        }
        catch (Exception ex) when (IsPaletteFileError(ex))
        {
            PaletteStatus.Text = $"Could not import palettes: {ex.Message}";
        }
    }

    private async Task ImportPaletteFileAsync(IStorageFile file)
    {
        var path = file.TryGetLocalPath() ?? throw new InvalidDataException("Choose a local palette file.");
        var imported = await ChartPaletteFile.ReadAsync(path, _customPalettes);
        if (_customPalettes.Count + imported.Length > NamedChartPalette.Limit)
            throw new InvalidDataException("The palette library is full.");
        _customPalettes.AddRange(imported);
        RefreshPaletteLibrary(MonitorAppearance.CustomIndex, imported[0].Id);
        PaletteStatus.Text = $"Imported {imported.Length} palette(s). Save Preferences to keep them.";
    }

    private static bool IsPaletteFileError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException;

    private async Task ExportPalettesAsync(NamedChartPalette[] palettes)
    {
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export chart palettes",
                SuggestedFileName = "LnxMon-palettes.json",
                DefaultExtension = "json",
                FileTypeChoices = [PaletteFile]
            });
            if (file is null) return;
            var path = file.TryGetLocalPath() ?? throw new InvalidDataException("Choose a local destination.");
            await ChartPaletteFile.WriteAsync(path, palettes);
            PaletteStatus.Text = $"Exported {palettes.Length} palette(s).";
        }
        catch (Exception ex) when (IsPaletteFileError(ex))
        {
            PaletteStatus.Text = $"Could not export palettes: {ex.Message}";
        }
    }
}
