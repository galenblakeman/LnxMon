namespace LnxMon;

internal enum TemperatureUnit { Celsius, Fahrenheit }

internal static class TemperatureDisplay
{
    internal static string Symbol(TemperatureUnit unit) => unit == TemperatureUnit.Fahrenheit ? "°F" : "°C";

    internal static double FromCelsius(double celsius, TemperatureUnit unit) =>
        unit == TemperatureUnit.Fahrenheit ? celsius * 1.8 + 32 : celsius;

    private static double ToCelsius(double value, TemperatureUnit unit) =>
        unit == TemperatureUnit.Fahrenheit ? (value - 32) / 1.8 : value;

    internal static string Format(double? celsius, TemperatureUnit unit) =>
        celsius is { } value && double.IsFinite(value) ? $"{FromCelsius(value, unit):0.#} {Symbol(unit)}" : "—";

    // Choose clean tick bounds in the display unit, then return them in the plot's canonical Celsius coordinates.
    internal static (double Minimum, double Maximum) Bounds(double minimum, double maximum, TemperatureUnit unit)
    {
        var step = unit == TemperatureUnit.Fahrenheit ? 20d : 10d;
        var low = Math.Floor(FromCelsius(minimum - 3, unit) / step) * step;
        var high = Math.Ceiling(FromCelsius(maximum + 3, unit) / step) * step;
        return (ToCelsius(low, unit), ToCelsius(Math.Max(low + step, high), unit));
    }
}
