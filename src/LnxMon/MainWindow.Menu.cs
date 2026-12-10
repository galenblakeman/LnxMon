using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using MonCore.Monitoring;

namespace LnxMon;

public partial class MainWindow
{
    private async Task ShowExportChooserAsync()
    {
        var formats = new List<(string Label, CsvExportKind Kind)>
        {
            ("Resources", CsvExportKind.ResourceHistory),
            ("Processes", CsvExportKind.ProcessSamples)
        };
        formats.Add(("Usage", CsvExportKind.UsageTotals));
        if (_openedIncident is null || _openedConnections.Length > 0)
            formats.Add(("Connections", CsvExportKind.Connections));

        var label = new TextBlock { Text = "Data to export" };
        var format = new ComboBox
        {
            ItemsSource = formats.Select(item => item.Label).ToArray(),
            SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetLabeledBy(format, label);

        var cancel = MonitorButton.Create(MonitorIcon.Close, "Cancel");
        cancel.IsCancel = true;
        var export = MonitorButton.Create(MonitorIcon.Export, "Export…", primary: true);
        export.IsDefault = true;
        var dialog = new Window
        {
            Classes = { "monitorDialog" },
            Title = "Export CSV",
            Width = 340,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(16),
                Spacing = 8,
                Children =
                {
                    label,
                    format,
                    new StackPanel
                    {
                        Margin = new Thickness(0, 8, 0, 0),
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { cancel, export }
                    }
                }
            }
        };
        cancel.Click += (_, _) => dialog.Close();
        export.Click += (_, _) => dialog.Close(formats[format.SelectedIndex].Kind);
        dialog.Opened += (_, _) => format.Focus();
        if (await dialog.ShowDialog<CsvExportKind?>(this) is { } kind)
            await ExportAsync(kind);
    }
}
