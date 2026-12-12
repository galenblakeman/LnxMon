using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace LnxMon;

internal enum ChartUnit { Percent, Throughput, Latency, Temperature }

internal static class ChartAxes
{
    internal static double NiceMaximum(ChartUnit unit, double peak)
    {
        var divisor = unit == ChartUnit.Throughput ? ThroughputDivisor(peak) : 1;
        var value = Math.Max(peak, 1) / divisor;
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(value)));
        var fraction = value / magnitude;
        var rounded = magnitude * NiceAxisMultiple(fraction) * divisor;
        return double.IsFinite(rounded) ? rounded : peak;
    }

    private static int NiceAxisMultiple(double fraction) => fraction switch
    {
        <= 1 => 1,
        <= 2 => 2,
        <= 5 => 5,
        _ => 10
    };

    private static double ThroughputDivisor(double value) => value switch
    {
        >= 1_073_741_824 => 1_073_741_824,
        >= 1_048_576 => 1_048_576,
        >= 1024 => 1024,
        _ => 1
    };

    internal static string Format(ChartUnit unit, double value, TemperatureUnit temperature = TemperatureUnit.Celsius) => unit switch
    {
        ChartUnit.Percent => $"{value:0.#}%",
        ChartUnit.Temperature => TemperatureDisplay.Format(value, temperature),
        ChartUnit.Latency => $"{value:0.##} ms",
        _ => FormatThroughput(value)
    };

    private static string FormatThroughput(double value) => ThroughputDivisor(value) switch
    {
        1_073_741_824 => $"{value / 1_073_741_824d:0.##} GiB/s",
        1_048_576 => $"{value / 1_048_576d:0.##} MiB/s",
        1024 => $"{value / 1024:0.##} KiB/s",
        _ => $"{value:0.#} B/s"
    };

    internal static Typeface Typeface(Control control) =>
        control.TryFindResource("MonitorFontFamily", control.ActualThemeVariant, out var resource) &&
        resource is FontFamily font ? new Typeface(font) : Avalonia.Media.Typeface.Default;

    internal static FormattedText Text(string value, IBrush brush, Typeface typeface, double fontSize = 12) =>
        new(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, fontSize, brush);

    internal static int TimeTickStep(double width) => width < 240 ? 4 : width < 400 ? 2 : 1;

    internal static string ResourceTimeLabel(DateTimeOffset start, DateTimeOffset end, int tick, bool live)
    {
        var duration = end - start;
        if (!live)
            return AbsoluteTimeLabel(start, duration, tick);

        var remaining = duration.TotalSeconds * (1 - tick / 4d);
        if (tick == 0 && remaining >= 120) return $"{remaining / 60:0.#} min ago";
        return remaining < 120 ? $"{remaining:0}s" : $"{remaining / 60:0.#}m";
    }

    private static string AbsoluteTimeLabel(DateTimeOffset start, TimeSpan duration, int tick) =>
        (start + duration * (tick / 4d)).ToLocalTime().ToString(duration.TotalMinutes <= 10 ? "HH:mm:ss" : "HH:mm");
}
