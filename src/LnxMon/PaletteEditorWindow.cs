using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace LnxMon;

internal sealed class PaletteEditorWindow : Window
{
    private static readonly string[] Labels = ["CPU", "Memory", "Disk 1", "Network", "GPU", "Disk 2", "Temperature"];

    internal PaletteEditorWindow(string title, string name, PaletteColors colors, Guid id, IEnumerable<string> takenNames)
    {
        Classes.Add("monitorDialog");
        Title = title;
        Width = 450;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(18), Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeight.SemiBold });
        var nameBox = new TextBox { Text = name, MaxLength = 64 };
        AutomationProperties.SetName(nameBox, "Palette name");
        panel.Children.Add(Field("Palette name", nameBox));
        var values = colors.ToArray();
        var inputs = Labels.Select((label, index) =>
        {
            var input = new TextBox { Text = values[index], MaxLength = 7, MinWidth = 110 };
            AutomationProperties.SetName(input, $"{label} color");
            var swatch = new Border { Width = 26, Height = 20, VerticalAlignment = VerticalAlignment.Center, CornerRadius = new CornerRadius(3) };
            void ShowSwatch() => swatch.Background = PaletteColors.IsHex(input.Text)
                ? new SolidColorBrush(Color.Parse(input.Text!)) : Brushes.Transparent;
            input.TextChanged += (_, _) => ShowSwatch();
            ShowSwatch();
            var cells = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            cells.Children.Add(input);
            cells.Children.Add(swatch);
            panel.Children.Add(Field(label, cells));
            return input;
        }).ToArray();

        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var cancel = MonitorButton.Create(MonitorIcon.Close, "Cancel");
        cancel.IsCancel = true;
        var save = MonitorButton.Create(MonitorIcon.Save, "Save", primary: true);
        save.IsDefault = true;
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        actions.Children.Add(cancel);
        actions.Children.Add(save);
        panel.Children.Add(status);
        panel.Children.Add(actions);
        Content = panel;
        cancel.Click += (_, _) => Close();
        save.Click += (_, _) =>
        {
            if (NamedChartPalette.ValidName(nameBox.Text) is not { } enteredName ||
                PaletteColors.From(inputs.Select(input => input.Text).ToArray()) is not { } enteredColors)
            {
                status.Text = "Enter a name and seven colors in #RRGGBB format.";
                return;
            }
            Close(new NamedChartPalette(id, NamedChartPalette.UniqueName(enteredName, takenNames), enteredColors));
        };
    }

    private static Grid Field(string label, Control control)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("135,*") };
        row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(control, 1);
        row.Children.Add(control);
        return row;
    }
}
