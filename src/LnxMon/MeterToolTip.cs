using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace LnxMon;

internal sealed record MeterPeak(int Minutes, string Reading, string? NativeReading, DateTimeOffset? Timestamp, string Scale);

internal sealed record MeterDetails(DateTimeOffset? Timestamp, (string Label, string Value)[] Rows, string? Note = null);

internal sealed class MeterToolTip : ToolTip
{
    protected override Type StyleKeyOverride => typeof(ToolTip);

    private readonly TextBlock _heading = new() { FontSize = 16, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _status = new() { FontSize = 11, Opacity = 0.7, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _current = new() { FontSize = 20, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock _description;
    private readonly StackPanel _rows = new();
    private readonly StackPanel _peakRows = new();
    private readonly Border _peakPanel;
    private readonly TextBlock _note = new() { FontSize = 11, Opacity = 0.74, TextWrapping = TextWrapping.Wrap };

    internal MeterToolTip(string definition)
    {
        this[!BackgroundProperty] = new DynamicResourceExtension("MonitorSurface");
        this[!ForegroundProperty] = new DynamicResourceExtension("MonitorText");
        this[!BorderBrushProperty] = new DynamicResourceExtension("MonitorDivider");
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(6);
        Padding = new Thickness(12);
        _description = new TextBlock { Text = definition, TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.78 };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(_status, 1);
        header.Children.Add(_heading);
        header.Children.Add(_status);
        _peakPanel = new Border { Child = _peakRows, Padding = new Thickness(8, 4), CornerRadius = new CornerRadius(4) };
        _peakPanel[!BackgroundProperty] = new DynamicResourceExtension("MonitorHeader");
        Content = new StackPanel
        {
            Width = 288, Spacing = 6,
            Children = { header, _description, _current, _rows, _peakPanel, _note }
        };
    }

    internal void Show(string title, IBrush? accent, string value, MeterDetails details, MeterPeak? peak)
    {
        _heading.Text = title;
        _heading.Foreground = accent;
        _current.Text = value;
        _current.Foreground = accent;
        _status.Text = details.Timestamp is { } stamp ? $"Live · {stamp.ToLocalTime():HH:mm:ss}" : "Waiting for readings";
        _note.Text = details.Note;
        _note.IsVisible = !string.IsNullOrEmpty(details.Note);
        UpdateRows(_rows, details.Timestamp is null ? [] : details.Rows);
        _peakPanel.IsVisible = details.Timestamp is not null && peak is not null;
        if (peak is not null) UpdatePeakRows(peak);
    }

    private void UpdatePeakRows(MeterPeak info)
    {
        var window = info.Minutes == 1 ? "Peak · last minute" : $"Peak · last {info.Minutes} minutes";
        var recorded = info.Timestamp is { } time ? time.ToLocalTime().ToString("HH:mm:ss") : "—";
        UpdateRows(_peakRows, info.NativeReading is { } native && native != info.Reading
            ? [(window, info.Reading), ("At peak", native), ("Peak time", recorded), ("Gauge scale", info.Scale)]
            : [(window, info.Reading), ("Peak time", recorded), ("Gauge scale", info.Scale)]);
    }

    private static void UpdateRows(StackPanel panel, (string Label, string Value)[] rows)
    {
        while (panel.Children.Count > rows.Length) panel.Children.RemoveAt(panel.Children.Count - 1);
        for (var index = 0; index < rows.Length; index++)
        {
            if (index == panel.Children.Count)
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("1.1*,*"), ColumnSpacing = 8, MinHeight = 21 };
                var label = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Opacity = 0.74, TextWrapping = TextWrapping.Wrap };
                var value = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right, TextWrapping = TextWrapping.Wrap };
                Grid.SetColumn(value, 1);
                row.Children.Add(label);
                row.Children.Add(value);
                panel.Children.Add(row);
            }
            var display = (Grid)panel.Children[index];
            ((TextBlock)display.Children[0]).Text = rows[index].Label;
            ((TextBlock)display.Children[1]).Text = rows[index].Value;
        }
    }
}
