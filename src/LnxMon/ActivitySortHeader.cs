using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;

namespace LnxMon;

public sealed class ActivitySortHeader : Button
{
    public static readonly StyledProperty<string> LabelProperty =
        AvaloniaProperty.Register<ActivitySortHeader, string>(nameof(Label), "");
    public static readonly StyledProperty<bool> NumericProperty =
        AvaloniaProperty.Register<ActivitySortHeader, bool>(nameof(Numeric));

    private bool? _ascending;
    protected override Type StyleKeyOverride => typeof(Button);

    public string Label
    {
        get => GetValue(LabelProperty);
        set => SetValue(LabelProperty, value);
    }

    public bool Numeric
    {
        get => GetValue(NumericProperty);
        set => SetValue(NumericProperty, value);
    }

    internal void ShowDirection(bool? ascending)
    {
        if (_ascending == ascending) return;
        _ascending = ascending;
        UpdateHeader();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == LabelProperty || change.Property == NumericProperty) UpdateHeader();
    }

    private void UpdateHeader()
    {
        var label = new TextBlock { Text = Label, VerticalAlignment = VerticalAlignment.Center };
        if (_ascending is not { } ascending)
        {
            Content = label;
            Classes.Set("sorted", false);
            AutomationProperties.SetName(this, $"Sort by {Label}");
            return;
        }

        var arrow = new TextBlock { Text = ascending ? "▴" : "▾", FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        content.Children.Add(Numeric ? arrow : label);
        content.Children.Add(Numeric ? label : arrow);
        Content = content;
        Classes.Set("sorted", true);
        AutomationProperties.SetName(this, $"Sort by {Label}, {(ascending ? "ascending" : "descending")}");
    }
}
