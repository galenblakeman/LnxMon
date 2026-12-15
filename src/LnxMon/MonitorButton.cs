using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Shapes;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;

namespace LnxMon;

public enum MonitorIcon
{
    None, Up, Down, Settings, History, Capture, Pause, Play, Stop, Information, Copy, More, Close,
    Save, Open, Refresh, Export, Add, Edit, Check, Delete, Back, Pin, Expand, Network, Peak, BackgroundCollection, StressTest, MemoryTest, DiskTest, NetworkTest
}

public sealed class MonitorButtonLabelExtension : MarkupExtension
{
    public MonitorIcon Icon { get; set; }
    public string Text { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider) => MonitorButton.Label(Icon, Text);
}

internal static class MonitorButton
{
    private static readonly IReadOnlyDictionary<MonitorIcon, Geometry> Icons = new Dictionary<MonitorIcon, string>
    {
        [MonitorIcon.Up] = "M 3,10 L 8,5 13,10",
        [MonitorIcon.Down] = "M 3,6 L 8,11 13,6",
        [MonitorIcon.Settings] = "M 6,1 L 10,1 10.5,3.2 12,4 14,3.5 15.5,6.5 14,8 15.5,9.5 14,12.5 12,12 10.5,12.8 10,15 6,15 5.5,12.8 4,12 2,12.5 0.5,9.5 2,8 0.5,6.5 2,3.5 4,4 5.5,3.2 Z M 8,5 A 3,3 0 1 1 8,11 A 3,3 0 1 1 8,5",
        [MonitorIcon.History] = "M 8,1 A 7,7 0 1 1 8,15 A 7,7 0 1 1 8,1 M 8,4 L 8,8 11,10",
        [MonitorIcon.Capture] = "M 1,5 L 1,2 5,2 M 11,2 L 15,2 15,5 M 15,11 L 15,14 11,14 M 5,14 L 1,14 1,11 M 8,5 A 3,3 0 1 1 8,11 A 3,3 0 1 1 8,5",
        [MonitorIcon.Pause] = "M 5,2 L 5,14 M 11,2 L 11,14",
        [MonitorIcon.Play] = "M 4,2 L 13,8 4,14 Z",
        [MonitorIcon.Stop] = "M 3,3 L 13,3 13,13 3,13 Z",
        [MonitorIcon.Information] = "M 8,1 A 7,7 0 1 1 8,15 A 7,7 0 1 1 8,1 M 8,7 L 8,12 M 8,4 L 8,4.2",
        [MonitorIcon.Copy] = "M 5,5 L 14,5 14,14 5,14 Z M 11,2 L 2,2 2,11",
        [MonitorIcon.More] = "M 3,7 A 1,1 0 1 1 3,9 A 1,1 0 1 1 3,7 M 8,7 A 1,1 0 1 1 8,9 A 1,1 0 1 1 8,7 M 13,7 A 1,1 0 1 1 13,9 A 1,1 0 1 1 13,7",
        [MonitorIcon.Close] = "M 3,3 L 13,13 M 13,3 L 3,13",
        [MonitorIcon.Save] = "M 2,2 L 11,2 14,5 14,14 2,14 Z M 5,2 L 5,6 10,6 10,2 M 5,14 L 5,9 11,9 11,14",
        [MonitorIcon.Open] = "M 2,13 L 2,3 6,3 8,5 14,5 14,7 M 2,13 L 5,7 15,7 12,13 Z",
        [MonitorIcon.Refresh] = "M 14,6 A 6,6 0 1 0 14,10 M 14,2 L 14,6 10,6",
        [MonitorIcon.Export] = "M 8,11 L 8,1 M 4,5 L 8,1 12,5 M 2,9 L 2,14 14,14 14,9",
        [MonitorIcon.Add] = "M 8,2 L 8,14 M 2,8 L 14,8",
        [MonitorIcon.Edit] = "M 3,10 L 11,2 14,5 6,13 2,14 Z M 9,4 L 12,7",
        [MonitorIcon.Check] = "M 2,8 L 6,12 14,4",
        [MonitorIcon.Delete] = "M 2,4 L 14,4 M 6,4 L 6,2 10,2 10,4 M 4,4 L 5,14 11,14 12,4 M 7,7 L 7,11 M 9,7 L 9,11",
        [MonitorIcon.Back] = "M 7,3 L 2,8 7,13 M 2,8 L 14,8",
        [MonitorIcon.Pin] = "M 5,2 L 11,2 10,3 10,7 12,9 4,9 6,7 6,3 Z M 8,9 L 8,14",
        [MonitorIcon.Expand] = "M 1,6 L 1,1 6,1 M 10,1 L 15,1 15,6 M 15,10 L 15,15 10,15 M 6,15 L 1,15 1,10",
        [MonitorIcon.BackgroundCollection] = "M 2,4 C 2,1 14,1 14,4 C 14,7 2,7 2,4 L 2,12 C 2,15 14,15 14,12 L 14,4 M 4,9 L 6,9 L 7,7 L 9,12 L 10,9 L 12,9",
        [MonitorIcon.Peak] = "M 1,13 L 7,3 11,10 13,7 16,13 Z",
        [MonitorIcon.StressTest] = "M 1,8 H 4 L 6,3 L 9,13 L 11,7 H 15",
        [MonitorIcon.MemoryTest] = "M 1,4 H 15 V 11 H 1 Z M 4,7 V 9 M 8,7 V 9 M 12,7 V 9 M 4,11 V 14 M 8,11 V 14 M 12,11 V 14",
        [MonitorIcon.DiskTest] = "M 1,3 H 15 V 13 H 1 Z M 1,9 H 15 M 11,11 H 13",
        [MonitorIcon.NetworkTest] = "M 2,12 V 14 M 6,9 V 14 M 10,6 V 14 M 14,3 V 14",
        [MonitorIcon.Network] = "M 2,4 L 14,4 14,11 2,11 Z M 5,11 L 5,14 M 11,11 L 11,14 M 4,14 L 12,14 M 5,7 L 5,8 M 8,7 L 8,8 M 11,7 L 11,8"
    }.ToDictionary(pair => pair.Key, pair => Geometry.Parse(pair.Value));

    internal static Control Label(MonitorIcon icon, string text = "", double iconSize = 16)
    {
        if (icon == MonitorIcon.None) return new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
        const double stroke = 1.4;
        var geometry = Icons[icon];
        var bounds = geometry.Bounds.Inflate(stroke / 2);
        var scale = iconSize / Math.Max(bounds.Width, bounds.Height);
        var glyph = new Avalonia.Controls.Shapes.Path
        {
            Data = geometry,
            Width = bounds.Width * scale,
            Height = bounds.Height * scale,
            Stretch = Stretch.Uniform,
            StrokeThickness = stroke,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false
        };
        glyph.Bind(Shape.StrokeProperty, new Binding(nameof(ContentPresenter.Foreground))
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor) { AncestorType = typeof(ContentPresenter), Tree = TreeType.Visual }
        });
        var slot = new Grid { Width = iconSize, Height = iconSize, IsHitTestVisible = false, Children = { glyph } };
        if (text.Length == 0) return slot;

        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = iconSize < 16 ? 3 : 5,
            Children = { slot, new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center } }
        };
    }

    internal static void SetLabel(Button button, MonitorIcon icon, string text)
    {
        button.Content = Label(icon, text);
        AutomationProperties.SetName(button, text);
    }

    internal static Button Create(MonitorIcon icon, string text, bool primary = false, bool danger = false)
    {
        var button = new Button();
        button.Classes.Add("monitorControl");
        if (primary) button.Classes.Add("monitorPrimary");
        if (danger) button.Classes.Add("monitorDanger");
        SetLabel(button, icon, text);
        return button;
    }
}
