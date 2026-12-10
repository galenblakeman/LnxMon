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
        var rounded = magnitude * (fraction <= 1 ? 1 : fraction <= 2 ? 2 : fraction <= 5 ? 5 : 10);
        return double.IsFinite(rounded * divisor) ? rounded * divisor : peak;
    }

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
        _ => value >= 1024 * 1024 * 1024d ? $"{value / (1024 * 1024 * 1024d):0.##} GiB/s" :
            value >= 1024 * 1024 ? $"{value / (1024 * 1024):0.##} MiB/s" :
            value >= 1024 ? $"{value / 1024:0.##} KiB/s" : $"{value:0.#} B/s"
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
            return (start + duration * (tick / 4d)).ToLocalTime().ToString(duration.TotalMinutes <= 10 ? "HH:mm:ss" : "HH:mm");

        var remaining = duration.TotalSeconds * (1 - tick / 4d);
        if (tick == 0 && remaining >= 120) return $"{remaining / 60:0.#} min ago";
        return remaining < 120 ? $"{remaining:0}s" : $"{remaining / 60:0.#}m";
    }
}
