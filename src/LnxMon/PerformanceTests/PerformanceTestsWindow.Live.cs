using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using MonCore.Linux.PerformanceTests;

namespace LnxMon.PerformanceTests;

public partial class PerformanceTestsWindow
{
    private WriteableBitmap? _previewBitmap;
    private readonly List<BenchmarkSeries[]> _diskSeries = [];
    private int _highlightedDiskPass;
    private static readonly string[] DiskPassColors = ["MonitorDisk", "MonitorGpu", "MonitorMemory", "MonitorNetwork", "MonitorCpu"];

    private void PositionGpuPreview()
    {
        GpuPreviewPanel.IsVisible = _displayedPage == 0;
        var cpuMode = _cpuMode.IsChecked == true;
        StressPreviewTitle.Text = cpuMode ? "Logical CPU preview" : "GPU preview";
        CpuPreviewPanel.IsVisible = cpuMode;
        GpuImagePanel.IsVisible = !cpuMode;
        var sideBySide = GpuPreviewPanel.IsVisible && PageScroll.Bounds.Width >= 550;
        Grid.SetColumnSpan(Setup, sideBySide ? 1 : 2);
        Grid.SetColumn(GpuPreviewPanel, sideBySide ? 1 : 0);
        Grid.SetColumnSpan(GpuPreviewPanel, sideBySide ? 1 : 2);
        Grid.SetRow(GpuPreviewPanel, sideBySide ? 0 : 1);
        GpuPreviewPanel.Margin = sideBySide ? new Thickness(12, 0, 0, 0) : new Thickness(0, 8, 0, 0);
        GpuPreviewPanel.Width = sideBySide ? 274 : double.NaN;
    }

    private readonly Dictionary<int, (TextBlock Value, ProgressBar Bar)> _cpuTiles = [];
    private readonly BenchmarkSeries[] _temperatures =
    [
        new("CPU temp. (right)", "MonitorCpu", DashStyle.Dot) { RightAxis = true },
        new("GPU temp. (right)", "MonitorGpu", DashStyle.DashDot) { RightAxis = true }
    ];
    private BenchmarkGuide[] _temperatureGuides = [];

    private void ShowCpuPreview(IReadOnlyList<CpuCoreSample> cores)
    {
        if (_cpuTiles.Count != cores.Count || cores.Any(core => !_cpuTiles.ContainsKey(core.Id)))
        {
            CpuCoreTiles.Children.Clear();
            _cpuTiles.Clear();
            foreach (var core in cores)
            {
                var value = new TextBlock { FontSize = 11 };
                var bar = new ProgressBar { Minimum = 0, Maximum = 100, MinWidth = 0, Height = 4, ClipToBounds = true };
                Avalonia.Automation.AutomationProperties.SetName(bar, $"Logical CPU {core.Id} utilization");
                CpuCoreTiles.Children.Add(new StackPanel
                {
                    Width = 57, Spacing = 2,
                    Children = { new TextBlock { Text = $"CPU {core.Id}", FontSize = 11 }, value, bar }
                });
                _cpuTiles.Add(core.Id, (value, bar));
            }
        }

        CpuPreviewHint.IsVisible = cores.Count == 0;
        foreach (var core in cores)
        {
            var (value, bar) = _cpuTiles[core.Id];
            value.Text = core.Utilization is { } load ? $"{load:0}%" : "—";
            bar.IsVisible = core.Utilization.HasValue;
            bar.Value = core.Utilization.GetValueOrDefault();
        }
    }

    private void ResetStressPreview()
    {
        ResetGpuPreview();
        ShowCpuPreview([]);
        foreach (var line in _temperatures) line.Points.Clear();
        _temperatureGuides = [];
    }

    private void ShowGpuPreview(byte[] pixels)
    {
        const int stride = GpuStress.PreviewWidth * 4;
        var bitmap = _previewBitmap ??= new WriteableBitmap(
            new PixelSize(GpuStress.PreviewWidth, GpuStress.PreviewHeight), new Vector(96, 96),
            PixelFormat.Rgba8888, AlphaFormat.Opaque);
        using (var frame = bitmap.Lock())
            for (var row = 0; row < GpuStress.PreviewHeight; row++)
                Marshal.Copy(pixels, row * stride, frame.Address + row * frame.RowBytes, stride);
        GpuPreview.Source = bitmap;
        GpuPreview.InvalidateVisual();
        GpuPreviewHint.IsVisible = false;
    }

    private void ResetGpuPreview()
    {
        GpuPreview.Source = null;
        _previewBitmap?.Dispose();
        _previewBitmap = null;
        GpuPreviewHint.IsVisible = true;
    }

    private BenchmarkSeries[] SelectedDiskSeries() => (_diskSeries.Count, DiskChartPass.SelectedIndex) switch
    {
        (0, _) => _charts[2],
        (_, <= 0) => _diskSeries.SelectMany(series => series).ToArray(),
        (_, 1) => _diskSeries[^1],
        (_, var selected) => _diskSeries[selected - 2]
    };

    private void AddDiskHighlight(int pass, string? brushKey = null)
    {
        var label = pass == 0 ? "All" : $"Pass {pass}";
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        if (brushKey is not null)
        {
            var swatch = new Border { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
            swatch.Bind(Border.BackgroundProperty, swatch.GetResourceObservable(brushKey));
            content.Children.Add(swatch);
        }
        content.Children.Add(new TextBlock { Text = label });
        var choice = new RadioButton { Content = content, GroupName = "DiskPassHighlight", IsChecked = pass == 0 };
        Avalonia.Automation.AutomationProperties.SetName(choice, pass == 0 ? "Highlight all passes" : $"Highlight {label}");
        choice.IsCheckedChanged += (_, _) =>
        {
            if (choice.IsChecked != true) return;
            _highlightedDiskPass = pass;
            if (_displayedPage == 2) UpdatePrimaryChart(2);
        };
        DiskPassLegend.Children.Add(choice);
    }

    private void AddDiskSample(DiskThroughputSample sample)
    {
        if (sample.Pass > _diskSeries.Count)
        {
            var color = DiskPassColors[(sample.Pass - 1) % DiskPassColors.Length];
            _diskSeries.Add(_charts[2].Select(line => new BenchmarkSeries(line.Name, color, line.Dash)).ToArray());
            if (sample.Pass == 1) AddDiskHighlight(0);
            AddDiskHighlight(sample.Pass, color);
            var selected = Math.Max(0, DiskChartPass.SelectedIndex);
            DiskChartPass.ItemsSource = new[] { "All passes", "Latest pass" }.Concat(
                Enumerable.Range(1, _diskSeries.Count).Select(pass => $"Pass {pass}")).ToArray();
            DiskChartPass.SelectedIndex = selected;
        }

        var points = _diskSeries[sample.Pass - 1][sample.IsWrite ? 1 : 0].Points;
        if (points.Count == 0) points.Add(new(0, sample.MegabytesPerSecond));
        points.Add(new(sample.Seconds, sample.MegabytesPerSecond));
        if (_displayedPage == 2) UpdatePrimaryChart(2);
    }
}
