using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Collections;
using Avalonia.Layout;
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

    private sealed record StressReading(string Device, string Load, string Temperature, string Peak, string Throughput);
    private StressReading[] _stressReadings = [];

    private void PositionFooter()
    {
        var stacked = Footer.Bounds.Width < 570;
        Grid.SetColumnSpan(FooterStatus, stacked ? 2 : 1);
        Grid.SetColumn(FooterActions, stacked ? 0 : 1);
        Grid.SetColumnSpan(FooterActions, stacked ? 2 : 1);
        Grid.SetRow(FooterActions, stacked ? 1 : 0);
    }

    private static WrapPanel CreateLegend(BenchmarkSeries[] series)
    {
        var legend = new WrapPanel { ItemSpacing = 12, LineSpacing = 4 };
        foreach (var entry in series)
        {
            var swatch = new Line
            {
                EndPoint = new Point(20, 0), StrokeThickness = 2, Width = 20, Height = 4,
                VerticalAlignment = VerticalAlignment.Center, StrokeLineCap = PenLineCap.Round,
                StrokeDashArray = entry.Dash is { } dash ? new AvaloniaList<double>(dash.Dashes ?? []) : null
            };
            swatch.Bind(Shape.StrokeProperty, swatch.GetResourceObservable(entry.BrushKey));
            legend.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 5,
                Children = { swatch, new TextBlock { Text = entry.Name } }
            });
        }
        return legend;
    }

    private void SetReadings(int page, params (string Label, string Value)[] rows)
    {
        _readings[page] = rows;
        _results[page] = string.Join("\n", rows.Select(row => $"{row.Label}: {row.Value}"));
    }

    private void UpdateReadings(int page)
    {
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
            1 => ReadingsTable("Measurement", "Median result", rows[..4]),
            2 => ReadingTiles(rows[^2..], DiskRanges()),
            3 => NetworkResults(rows),
            _ => StressResults()
        };
        SupplementalResults.Content = page switch
        {
            0 when _readings[page] is not null => RunDetails(rows),
            1 => MemoryDetails(rows[4..]),
            2 when _completedDiskPasses.Length != 0 => DiskPassTable(),
            _ => null
        };
    }

    private Control StressResults()
    {
        var table = new StackPanel { Spacing = 5, Children = { SectionTitle("Live readings") } };
        StressReading[] readings = _stressReadings.Length != 0 ? _stressReadings :
            [new("CPU", "—", "—", "—", "—"), new("GPU", "—", "—", "—", "—")];
        if (PageScroll.Bounds.Width < 480)
        {
            foreach (var entry in readings)
                table.Children.Add(ReadingsTable(entry.Device, "Reading",
                    [("Utilization", entry.Load), ("Temperature", entry.Temperature),
                     ("Peak temperature", entry.Peak), ("Throughput", entry.Throughput)]));
        }
        else
        {
            string[] columns = ["0.7*", "*", "*", "*", "1.2*"];
            table.Children.Add(TableRow(columns, ["Device", "Utilization", "Temperature", "Peak temperature", "Throughput"], heading: true));
            foreach (var entry in readings)
                table.Children.Add(TableRow(columns, [entry.Device, entry.Load, entry.Temperature, entry.Peak, entry.Throughput]));
        }

        return table;
    }

    private static Control RunDetails((string Label, string Value)[] rows) =>
        ReadingsTable("Run details", "Reading", rows.Where(row =>
            row.Label is "Workload" or "Elapsed" or "Adapter" or "Shader" or "Geometry" or "Texture").ToArray());

    private static TextBlock MemoryDetails((string Label, string Value)[] rows) =>
        new() { Text = string.Join(" · ", rows.Select(row => $"{row.Label}: {row.Value}")), TextWrapping = TextWrapping.Wrap };

    private string[]? DiskRanges() => _completedDiskPasses.Length == 0 ? null :
        [Range(_completedDiskPasses.Select(pass => pass.ReadRate)), Range(_completedDiskPasses.Select(pass => pass.WriteRate))];

    private static string Range(IEnumerable<double> rates) => $"Range: {rates.Min():0.00}–{rates.Max():0.00} MB/s";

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

    private static Border ReadingTiles((string Label, string Value)[] rows, string[]? ranges = null)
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
            if (ranges is not null)
                tile.Children.Add(new TextBlock { Text = ranges[index], FontSize = 12, TextWrapping = TextWrapping.Wrap });
            var cell = new Border { Child = tile, Padding = index == 0 ? default : new Thickness(8, 0, 0, 0) };
            if (index > 0)
            {
                cell.BorderThickness = new Thickness(1, 0, 0, 0);
                cell.Bind(Border.BorderBrushProperty, cell.GetResourceObservable("MonitorDivider"));
            }
            Grid.SetColumn(cell, index);
            grid.Children.Add(cell);
        }

        var border = new Border { Padding = new Thickness(10), CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(1), Child = grid };
        border.Bind(Border.BorderBrushProperty, border.GetResourceObservable("MonitorDivider"));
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
