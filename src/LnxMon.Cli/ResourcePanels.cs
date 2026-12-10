using System.Diagnostics;
using System.Globalization;
using MonCore.Monitoring;

internal sealed class ResourcePanels(bool color, bool ascii)
{
    private const int WindowSeconds = 60;
    private const string Levels = "▁▂▃▄▅▆▇█";
    private const string AsciiLevels = "._-:=+*#";

    private sealed record Metric(string Label, string Color, Func<MonitorSample, double?> Read,
        Func<MonitorSample, string?>? Device = null, Func<MonitorSample, double?>? Secondary = null);

    private static readonly Metric[] Metrics =
    [
        new("CPU", "38;5;208", sample => sample.TotalCpuPercent),
        new("Memory", "38;5;75", sample => sample.Resources.MemoryPercent),
        new("Disk 1", "38;5;220", sample => sample.Resources.DiskActivePercent, sample => sample.Resources.DiskName),
        new("Disk 2", "38;5;220", sample => sample.Resources.SecondaryDiskActivePercent, sample => sample.Resources.SecondaryDiskName),
        new("Network", "38;5;213", sample => sample.Resources.ReceiveBytesPerSecond,
            sample => sample.Resources.NetworkId, sample => sample.Resources.SendBytesPerSecond),
        new("GPU", "38;5;45", sample => sample.Resources.GpuPercent, sample => sample.Resources.GpuId)
    ];

    public IEnumerable<string> Draw(MonitorSample selected, IReadOnlyList<MonitorSample> history, int width, int height)
    {
        var metrics = Metrics.Where(metric => metric.Label != "Disk 2" ||
            !string.IsNullOrEmpty(selected.Resources.SecondaryDiskName)).ToArray();
        if (width < 72 || height < 20)
        {
            yield return string.Join("  ", metrics.Take(3).Select(metric =>
                Style(metric.Label + " " + Value(metric.Read(selected), rate: false), metric.Color)));
            yield return string.Join("  ", metrics.Skip(3).Where(metric => metric.Secondary is null).Select(metric =>
                Style(metric.Label + " " + Readout(metric, selected), metric.Color)));
            var network = metrics.Single(metric => metric.Secondary is not null);
            yield return Style("Network RX/TX " + Readout(network, selected), network.Color);
            yield break;
        }

        if (width < 119 || height < 24)
        {
            foreach (var metric in metrics)
            {
                var readings = Bins(metric, selected, history, 20);
                yield return Style($"{metric.Label,-8} {Gauge(metric.Read(selected), Scale(metric, readings), 16)} " +
                    Readout(metric, selected), metric.Color);
            }
            yield break;
        }

        var cellWidth = (width - metrics.Length + 1) / metrics.Length;
        var cells = metrics.Select(metric => Cell(metric, selected, history, cellWidth)).ToArray();
        for (var row = 0; row < cells[0].Length; row++)
            yield return string.Join(" ", cells.Select(cell => cell[row]));
    }

    private string[] Cell(Metric metric, MonitorSample selected, IReadOnlyList<MonitorSample> history, int width)
    {
        var graphWidth = width - 3;
        var samples = Bins(metric, selected, history, graphWidth);
        var scale = Scale(metric, samples);
        var network = metric.Secondary is not null;
        var memory = metric.Label == "Memory";
        var low = memory ? samples.Where(sample => sample.Primary is not null).Select(sample => sample.Primary!.Value)
            .DefaultIfEmpty(0).Min() : 0;
        var high = memory ? samples.Where(sample => sample.Primary is not null).Select(sample => sample.Primary!.Value)
            .DefaultIfEmpty(100).Max() : scale;
        if (high - low < 1) high = low + 1;
        string Line(string text) => Style(text[..Math.Min(text.Length, width)].PadRight(width), metric.Color);
        return
        [
            Line(metric.Label + "  " + (network ? "" : Readout(metric, selected))),
            Line(network ? Readout(metric, selected) : Gauge(metric.Read(selected), scale, width)),
            Line((network ? "RX " : "   ") + Plot(samples.Select(sample => sample.Primary), high, low)),
            Line(network ? "TX " + Plot(samples.Select(sample => sample.Secondary), scale) : "   last 60s"),
            Line(network ? Gauge(metric.Read(selected), scale, width) :
                memory && low > 0 ? "   " + Value(low, false) + "-" + Value(high, false) : "")
        ];
    }

    private static (double? Primary, double? Secondary)[] Bins(Metric metric, MonitorSample selected,
        IReadOnlyList<MonitorSample> history, int width)
    {
        var values = new (double?, double?)[width];
        var assigned = new bool[width];
        var metricDevice = metric.Device?.Invoke(selected);
        // Each cell spans the same elapsed time. Empty cells remain empty across
        // unavailable readings, missed samples, and the previous device's epoch.
        for (var index = history.Count - 1; index >= 0; index--)
        {
            var item = history[index];
            if (item.MonotonicTimestamp > selected.MonotonicTimestamp) continue;
            var age = Stopwatch.GetElapsedTime(item.MonotonicTimestamp, selected.MonotonicTimestamp).TotalSeconds;
            if (age >= WindowSeconds || metric.Device?.Invoke(item) != metricDevice) break;
            var cell = width - 1 - (int)(age / WindowSeconds * width);
            if (assigned[cell]) continue;
            assigned[cell] = true;
            if (!item.IsGap) values[cell] = (metric.Read(item), metric.Secondary?.Invoke(item));
        }
        return values;
    }

    private static double Scale(Metric metric, (double? Primary, double? Secondary)[] values) =>
        metric.Secondary is null ? 100 : Math.Max(1024,
            values.Select(value => Math.Max(value.Primary ?? 0, value.Secondary ?? 0)).Max());

    private string Gauge(double? value, double scale, int width)
    {
        var filled = value is { } number ? Math.Clamp((int)Math.Round(number / scale * width), 0, width) : 0;
        return new string(ascii ? '#' : '━', filled) + new string(ascii ? '-' : '─', width - filled);
    }

    private string Plot(IEnumerable<double?> values, double high, double low = 0)
    {
        var levels = ascii ? AsciiLevels : Levels;
        return new string(values.Select(value => value is { } number
            ? levels[Math.Clamp((int)Math.Round((number - low) / (high - low) * (levels.Length - 1)), 0, levels.Length - 1)]
            : ' ').ToArray());
    }

    private string Readout(Metric metric, MonitorSample sample) => metric.Secondary is { } secondary
        ? Value(metric.Read(sample), true) + "/" + Value(secondary(sample), true)
        : Value(metric.Read(sample), false);

    private string Value(double? value, bool rate)
    {
        if (value is null) return ascii ? "-" : "—";
        var number = value.Value;
        if (!rate) return number.ToString("F1", CultureInfo.InvariantCulture) + "%";
        return number switch
        {
            >= 1_000_000 => $"{(number / 1_000_000).ToString("0.#", CultureInfo.InvariantCulture)}MB/s",
            >= 1_000 => $"{(number / 1_000).ToString("0.#", CultureInfo.InvariantCulture)}kB/s",
            _ => $"{number.ToString("0", CultureInfo.InvariantCulture)}B/s"
        };
    }

    public string Style(string text, string code) => color ? $"\u001b[{code}m{text}\u001b[0m" : text;
}
