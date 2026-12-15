using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;

namespace LnxMon.PerformanceTests;

public partial class PerformanceTestsWindow
{
    private static TextBlock SectionTitle(string title) => new() { Text = title, FontWeight = FontWeight.SemiBold };

    private void SetSidebarStatus(int page, string? status)
    {
        var title = MonitorButton.Label(PageIcons[page], NavigationLabels[page]);
        var row = new StackPanel { Spacing = 3, Children = { title } };
        if (status is not null)
            row.Children.Add(new TextBlock { Text = status, FontSize = 11, Margin = new Thickness(21, 0, 0, 0) });

        var item = _pages[page];
        item.Content = row;
        item.MinHeight = 43;
        ToolTip.SetTip(item, TestTitles[page]);
        AutomationProperties.SetName(item, TestTitles[page]);
        AutomationProperties.SetItemStatus(item, status ?? "");
    }

    private void PositionReadings()
    {
        var twoColumns = _displayedPage == 0 && PageTop.Bounds.Width >= 535;
        Grid.SetColumnSpan(Setup, twoColumns ? 1 : 2);
        Grid.SetRow(Readings, twoColumns ? 0 : 1);
        Grid.SetColumn(Readings, twoColumns ? 1 : 0);
        Grid.SetColumnSpan(Readings, twoColumns ? 1 : 2);
        Readings.Margin = twoColumns ? new Thickness(18, 0, 0, 0) : new Thickness(0, 8, 0, 0);
    }

    private void SetReadings(int page, params (string Label, string Value)[] rows)
    {
        _readings[page] = rows;
        _results[page] = string.Join("\n", rows.Select(row => $"{row.Label}: {row.Value}"));
    }

    private void UpdateReadings(int page)
    {
        PositionReadings();
        var rows = _readings[page] ?? page switch
        {
            0 => [("Elapsed", "—"), ("CPU throughput", "—"), ("Peak temperature", "—")],
            1 => [("Sequential read", "—"), ("Sequential write", "—"), ("Memory copy", "—"),
                ("Random-access latency", "—"), ("Working set", "256 MiB per buffer")],
            2 => [("Median read", "—"), ("Median write", "—")],
            _ => [("Tested against", "—"), ("Download", "—"), ("Upload", "—"),
                (_provider.SelectedIndex == 1 ? "HTTP request latency" : "Minimum TCP RTT", "—"), ("Transfer", "—")]
        };
        Readings.Content = page switch
        {
            1 => ReadingsTable("Measurement", "Median result", rows),
            2 => ReadingTiles(rows[^2..]),
            3 => NetworkResults(rows),
            _ => ReadingsTable("Results", "Reading", rows)
        };
        PassResults.Content = page == 2 && _completedDiskPasses.Length != 0 ? DiskPassTable() : null;
    }

    private static StackPanel NetworkResults((string Label, string Value)[] rows)
    {
        var metrics = rows.Where(row => row.Label is "Download" or "Upload" or
            "HTTP request latency" or "Minimum TCP RTT").ToArray();
        var panel = new StackPanel { Spacing = 5, Children = { ReadingTiles(metrics) } };
        var transfer = rows.FirstOrDefault(row => row.Label == "Transfer").Value;
        if (transfer is not null and not ("—" or "Unavailable"))
            panel.Children.Add(new TextBlock { Text = $"Transfer: {transfer}", TextWrapping = TextWrapping.Wrap });
        return panel;
    }

    private static Border ReadingTiles((string Label, string Value)[] rows)
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(string.Join(",", rows.Select(_ => "*"))),
            ColumnSpacing = 12
        };
        for (var index = 0; index < rows.Length; index++)
        {
            var (label, value) = rows[index];
            var tile = new StackPanel
            {
                Spacing = 4,
                Children = {
                    new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = value, FontSize = 20, FontWeight = FontWeight.SemiBold,
                        TextWrapping = TextWrapping.Wrap }
                }
            };
            Grid.SetColumn(tile, index);
            grid.Children.Add(tile);
        }

        var border = new Border { Padding = new Thickness(12), CornerRadius = new CornerRadius(4), Child = grid };
        border.Bind(Border.BackgroundProperty,
            border.GetResourceObservable("MonitorSurface"));
        return border;
    }

    private static StackPanel ReadingsTable(string heading, string valueHeading, (string Label, string Value)[] rows)
    {
        var table = new StackPanel { Spacing = 5 };
        table.Children.Add(TableRow(["*", "*"], [heading, valueHeading], heading: true));
        foreach (var (label, value) in rows)
            table.Children.Add(TableRow(["*", "*"], [label, value]));
        return table;
    }

    private StackPanel DiskPassTable()
    {
        var table = new StackPanel { Spacing = 5, Children = { SectionTitle("Results by pass") } };
        table.Children.Add(TableRow(["*", "*", "*"], ["Pass", "Read (MB/s)", "Write (MB/s)"], heading: true));
        for (var index = 0; index < _completedDiskPasses.Length; index++)
        {
            var pass = _completedDiskPasses[index];
            table.Children.Add(TableRow(["*", "*", "*"], [(index + 1).ToString(), $"{pass.ReadRate:0.00}", $"{pass.WriteRate:0.00}"]));
        }
        return table;
    }

    private static Grid TableRow(string[] columns, string[] values, bool heading = false)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions(string.Join(",", columns)), ColumnSpacing = 10 };
        for (var column = 0; column < values.Length; column++)
        {
            var cell = new TextBlock
            {
                Text = values[column], TextWrapping = TextWrapping.Wrap,
                FontWeight = heading ? FontWeight.SemiBold : FontWeight.Normal
            };
            Grid.SetColumn(cell, column);
            row.Children.Add(cell);
        }
        return row;
    }
}
