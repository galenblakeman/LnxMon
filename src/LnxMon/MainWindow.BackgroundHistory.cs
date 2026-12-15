using MonCore.Linux;
using MonCore.Monitoring;

namespace LnxMon;

public partial class MainWindow
{
    private MonitorSample[] _backgroundChartSamples = [];
    private DateTimeOffset _backgroundRestoredThrough;
    private DateTimeOffset? _backgroundLiveFrom;
    private int _backgroundHistoryGeneration;

    private async Task LoadBackgroundChartAsync()
    {
        var generation = _backgroundHistoryGeneration;
        var token = _stopping.Token;
        try
        {
            await ReadBackgroundChartAsync(generation, token);
            // The first read can precede the checkpoint that covers sampler warm-up.
            await Task.Delay(TimeSpan.FromSeconds(10), token);
            await ReadBackgroundChartAsync(generation, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (IsLocalArchiveLoadError(error))
        {
            ShowHistoryNotice($"Recent background history could not be recovered: {error.Message}");
        }
    }

    private async Task ReadBackgroundChartAsync(int generation, CancellationToken token)
    {
        var samples = await LinuxRecentBackgroundHistory.LoadAsync();
        if (generation != _backgroundHistoryGeneration || token.IsCancellationRequested) return;
        var loadedThrough = _backgroundChartSamples.LastOrDefault()?.Timestamp ?? DateTimeOffset.MinValue;
        _backgroundChartSamples = [.. _backgroundChartSamples, .. samples.Where(sample => sample.Timestamp > loadedThrough)];
        if (_pausedChartSamples is null) UpdateLiveChart();
    }

    private IReadOnlyCollection<MonitorSample> LiveChartSamples() =>
        _backgroundChartSamples.Length > 0 && _backgroundLiveFrom is { } liveFrom &&
        DateTimeOffset.UtcNow - liveFrom <= TimeSpan.FromHours(1)
            ? LinuxRecentBackgroundHistory.FillChartGap(_chartSamples, _backgroundChartSamples,
                _backgroundRestoredThrough, liveFrom)
            : _chartSamples;

    private bool IsBackgroundChartSample(MonitorSample sample) =>
        Array.Exists(_backgroundChartSamples, candidate => ReferenceEquals(candidate, sample));

    private void ClearBackgroundChart()
    {
        _backgroundHistoryGeneration++;
        _backgroundChartSamples = [];
        if (_liveChartSnapshot) ResumeLiveChart();
        else if (_pausedChartSamples is not null) SetChartPaused(true);
        else UpdateLiveChart();
    }
}
