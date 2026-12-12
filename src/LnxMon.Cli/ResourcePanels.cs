using System.Diagnostics;
using System.Globalization;
using MonCore.Monitoring;

internal sealed class ResourcePanels(bool color, bool ascii)
{
    private const int WindowSeconds = 60;
    private const string Levels = "▁▂▃▄▅▆▇█";
    private const string AsciiLevels = "._-:=+*#";

    public readonly record struct TerminalColor(string Rgb, string Indexed);

    internal static readonly TerminalColor Default = new("0", "0");
    internal static readonly TerminalColor Heading = new("1;38;2;135;149;165", "1;36");
    internal static readonly TerminalColor Key = new("38;2;0;216;219", "36");
    internal static readonly TerminalColor Live = new("38;2;63;185;80", "32");
    internal static readonly TerminalColor Held = new("38;2;210;153;34", "33");
    internal static readonly TerminalColor Selected = new("1;38;2;230;237;243;48;2;38;79;120", "1;44");

    internal static readonly TerminalColor SelectedKey = new("1;38;2;0;216;219;48;2;38;79;120", "1;36;44");

    private static readonly TerminalColor Cpu = new("38;2;253;108;15", "38;5;208");
    private static readonly TerminalColor Memory = new("38;2;17;149;253", "38;5;33");
    private static readonly TerminalColor Disk = new("38;2;252;234;29", "38;5;226");
    private static readonly TerminalColor Network = new("38;2;220;119;251", "38;5;177");
    private static readonly TerminalColor Gpu = new("38;2;0;242;195", "38;5;49");

    private readonly bool _trueColor = Environment.GetEnvironmentVariable("COLORTERM")?.ToLowerInvariant()
        is "truecolor" or "24bit";

    private sealed record Metric(string Label, TerminalColor Color, Func<MonitorSample, double?> Read,
        Func<MonitorSample, string?>? Device = null, Func<MonitorSample, double?>? Secondary = null);

    private static readonly Metric[] Metrics =
    [
        new("CPU", Cpu, sample => sample.TotalCpuPercent),
        new("Memory", Memory, sample => sample.Resources.MemoryPercent),
        new("Disk 1", Disk, sample => sample.Resources.DiskActivePercent, sample => sample.Resources.DiskName),
        new("Disk 2", Disk, sample => sample.Resources.SecondaryDiskActivePercent, sample => sample.Resources.SecondaryDiskName),
        new("Network", Network, sample => sample.Resources.ReceiveBytesPerSecond,
            sample => sample.Resources.NetworkId, sample => sample.Resources.SendBytesPerSecond),
        new("GPU", Gpu, sample => sample.Resources.GpuPercent, sample => sample.Resources.GpuId)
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
                    Readout(metric, selected) + "  " + SecondaryReadout(metric, selected.Resources, compact: true), metric.Color, width);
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
        var observedMemory = memory ? samples.Where(sample => sample.Primary.HasValue)
            .Select(sample => sample.Primary!.Value).ToArray() : [];
        var low = observedMemory.Length == 0 ? 0 : Math.Clamp(Math.Floor(observedMemory.Min()), 0, 95);
        var high = observedMemory.Length == 0 ? scale :
            Math.Clamp(Math.Ceiling(observedMemory.Max()), low + 5, 100);
        var bounds = network ? $"0–{Value(scale, true)}" : $"{low:0}–{high:0}%";
        if (ascii) bounds = bounds.Replace('–', '-');
        string Line(string text) => Style(Fit(text, width).PadRight(width), metric.Color);
        return
        [
            Line(metric.Label),
            Line((network ? "RX " : "") + Value(metric.Read(selected), network)),
            Line(Gauge(metric.Read(selected), scale, width)),
            Line(SecondaryReadout(metric, selected.Resources, compact: false)),
            Line((network ? "RX " : "   ") + Plot(samples.Select(sample => sample.Primary), high, low)),
            Line(network ? "TX " + Plot(samples.Select(sample => sample.Secondary), scale) : ""),
            Line($"60s {bounds}")
        ];
    }

    private string SecondaryReadout(Metric metric, ResourceSample resources, bool compact) =>
        metric.Label switch
        {
            "CPU" => resources.CpuClockMhz is > 0 and var mhz
                ? $"{(mhz / 1000d).ToString("0.00", CultureInfo.InvariantCulture)} GHz" : Missing,
            "Memory" => MemoryPair(resources.UsedMemoryBytes, resources.TotalMemoryBytes, "GiB"),
            "Disk 1" => DiskReadout(resources.DiskBytesPerSecond, resources.DiskReadBytesPerSecond,
                resources.DiskWriteBytesPerSecond, compact),
            "Disk 2" => DiskReadout(resources.SecondaryDiskBytesPerSecond, resources.SecondaryDiskReadBytesPerSecond,
                resources.SecondaryDiskWriteBytesPerSecond, compact),
            "Network" => compact ? resources.NetworkName : $"TX {Value(resources.SendBytesPerSecond, true)}",
            _ => GpuReadout(resources)
        };

    private string Missing => ascii ? "-" : "—";

    private string MemoryPair(ulong? used, ulong? total, string unit)
    {
        var divisor = unit == "GiB" ? 1_073_741_824d : 1_048_576d;
        string Size(ulong? bytes) => bytes is { } amount
            ? (amount / divisor).ToString("0.#", CultureInfo.InvariantCulture) : Missing;
        return used is null && total is null ? Missing : $"{Size(used)}/{Size(total)} {unit}";
    }

    private string GpuReadout(ResourceSample resources)
    {
        if (resources.GpuMemoryUsedBytes is not null || resources.GpuMemoryTotalBytes is not null)
            return MemoryPair(resources.GpuMemoryUsedBytes, resources.GpuMemoryTotalBytes, "MiB");
        return resources.GpuSharedMemoryUsedBytes is { } shared
            ? $"{shared / 1_048_576d:0.#} MiB shared" : Missing;
    }

    private string DiskReadout(double? total, double? read, double? write, bool compact) =>
        compact ? $"R {Value(read, true)} W {Value(write, true)}" : $"I/O {Value(total, true)}";

    private static string Fit(string text, int width) =>
        string.Concat(text.Take(width).Select(character => char.IsControl(character) ? ' ' : character));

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
        if (value is null) return Missing;
        var number = value.Value;
        if (!rate) return number.ToString("F1", CultureInfo.InvariantCulture) + "%";
        return number switch
        {
            >= 1_000_000 => $"{(number / 1_000_000).ToString("0.#", CultureInfo.InvariantCulture)}MB/s",
            >= 1_000 => $"{(number / 1_000).ToString("0.#", CultureInfo.InvariantCulture)}kB/s",
            _ => $"{number.ToString("0", CultureInfo.InvariantCulture)}B/s"
        };
    }

    public string Style(string text, TerminalColor code, int? width = null)
    {
        if (width is { } limit) text = Fit(text, limit);
        return color ? $"\u001b[{(_trueColor ? code.Rgb : code.Indexed)}m{text}\u001b[0m" : text;
    }
}
