using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using MonCore.Linux.PerformanceTests;

namespace LnxMon.PerformanceTests;

public partial class PerformanceTestsWindow
{
    private WriteableBitmap? _previewBitmap;
    private readonly List<BenchmarkSeries[]> _diskSeries = [];

    private void PositionGpuPreview()
    {
        GpuPreviewPanel.IsVisible = _displayedPage == 0 && _cpuMode.IsChecked != true;
        var sideBySide = GpuPreviewPanel.IsVisible && PageScroll.Bounds.Width >= 550;
        Grid.SetColumnSpan(Setup, sideBySide ? 1 : 2);
        Grid.SetColumn(GpuPreviewPanel, sideBySide ? 1 : 0);
        Grid.SetColumnSpan(GpuPreviewPanel, sideBySide ? 1 : 2);
        Grid.SetRow(GpuPreviewPanel, sideBySide ? 0 : 1);
        GpuPreviewPanel.Margin = sideBySide ? new Thickness(12, 0, 0, 0) : new Thickness(0, 8, 0, 0);
        GpuPreviewPanel.Width = sideBySide ? 274 : double.NaN;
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

    private BenchmarkSeries[] SelectedDiskSeries() => _diskSeries.Count == 0 ? _charts[2] :
        DiskChartPass.SelectedIndex > 0 ? _diskSeries[DiskChartPass.SelectedIndex - 1] : _diskSeries[^1];

    private void AddDiskSample(DiskThroughputSample sample)
    {
        if (sample.Pass > _diskSeries.Count)
        {
            _diskSeries.Add(_charts[2].Select(line => new BenchmarkSeries(line.Name, line.BrushKey, line.Dash)).ToArray());
            var selected = Math.Max(0, DiskChartPass.SelectedIndex);
            DiskChartPass.ItemsSource = new[] { "Latest pass" }.Concat(
                Enumerable.Range(1, _diskSeries.Count).Select(pass => $"Pass {pass}")).ToArray();
            DiskChartPass.SelectedIndex = selected;
        }

        var points = _diskSeries[sample.Pass - 1][sample.IsWrite ? 1 : 0].Points;
        if (points.Count == 0) points.Add(new(0, sample.MegabytesPerSecond));
        points.Add(new(sample.Seconds, sample.MegabytesPerSecond));
        if (_displayedPage == 2) UpdatePrimaryChart(2);
    }
}
