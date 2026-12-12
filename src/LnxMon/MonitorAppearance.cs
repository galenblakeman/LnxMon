using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;

namespace LnxMon;

// Values 1 and 2 preserve persisted Bar and Readout-only selections.
internal enum GaugePresentation
{
    Bowl = 0, BottomBar = 1, None = 2, Needle = 3, SegmentedArc = 4, LeftBar = 5, SegmentedBar = 6
}

internal static class GaugePresentationExtensions
{
    internal static bool IsArc(this GaugePresentation style) =>
        style is GaugePresentation.Bowl or GaugePresentation.Needle or GaugePresentation.SegmentedArc;
}

internal sealed record MonitorAppearance(int Theme = 0, int Palette = 0,
    GaugePresentation Gauge = GaugePresentation.Bowl, int Peak = 2,
    NamedChartPalette[]? Library = null, Guid? CustomId = null, TemperatureUnit Temperature = TemperatureUnit.Celsius)
{
    internal static readonly string[] ThemeNames = ["System", "Light", "Dark", .. AppearanceCatalog.Finishes.Select(theme => theme.Name)];
    internal static readonly string[] MetricKeys =
        ["MonitorCpu", "MonitorMemory", "MonitorDisk", "MonitorNetwork", "MonitorGpu", "MonitorSecondDisk", "MonitorTemperature"];
    internal const int CustomIndex = 4;
    private static readonly string[] SurfaceKeys =
        ["MonitorPanel", "MonitorSurface", "MonitorChrome", "MonitorHeader", "MonitorPlot", "MonitorSearch",
            "MonitorSelected", "MonitorSelectedText", "MonitorText", "MonitorDivider"];
    private static readonly AppearanceCatalog.Finish DefaultLight = new("Light", true,
        "#EAF0F5", "#F7F9FB", "#F7F9FB", "#EAF0F5", "#F7F9FB", "#FFFFFF", "#1469B5", "#FFFFFF", "#24374A", "#C4CFDA");
    private static readonly AppearanceCatalog.Finish DefaultDark = new("Dark", false,
        "#101923", "#182532", "#182532", "#101923", "#182532", "#101923", "#145B8A", "#FFFFFF", "#D3DFEA", "#435365");

    internal ThemeVariant Variant => Theme switch
    {
        0 => ThemeVariant.Default,
        1 => ThemeVariant.Light,
        2 => ThemeVariant.Dark,
        _ => AppearanceCatalog.Finishes[Theme - 3].Light ? ThemeVariant.Light : ThemeVariant.Dark
    };

    internal MonitorAppearance Normalize()
    {
        var library = NamedChartPalette.Normalize(Library);
        var custom = SelectedCustomPalette(library);
        return this with
        {
            Theme = Math.Clamp(Theme, 0, ThemeNames.Length - 1),
            Palette = NormalizedPalette(custom),
            Gauge = Enum.IsDefined(Gauge) ? Gauge : GaugePresentation.Bowl,
            Temperature = Enum.IsDefined(Temperature) ? Temperature : TemperatureUnit.Celsius,
            Peak = NormalizePeak(Peak),
            Library = library,
            CustomId = custom
        };
    }

    private Guid? SelectedCustomPalette(NamedChartPalette[] library) =>
        Palette == CustomIndex && library.Any(palette => palette.Id == CustomId) ? CustomId : null;

    private int NormalizedPalette(Guid? custom)
    {
        if (custom is not null) return CustomIndex;
        return AppearanceCatalog.Presets.ElementAtOrDefault(Palette) is not null ? Palette : AppearanceCatalog.ClassicPaletteIndex;
    }

    private static int NormalizePeak(int peak) => peak is 1 or 2 or 5 or 10 ? peak : 2;

    internal PaletteColors OriginalColors(bool dark)
    {
        if (CustomPaletteColors() is { } custom) return custom;
        var preset = AppearanceCatalog.Presets[Palette] ?? AppearanceCatalog.Presets[0]!;
        return dark ? preset.Dark : preset.Light;
    }

    private PaletteColors? CustomPaletteColors() =>
        Palette == CustomIndex ? Library?.FirstOrDefault(entry => entry.Id == CustomId)?.Colors : null;

    internal void ApplySurfaces(IResourceDictionary resources, bool dark)
    {
        var finish = SurfaceFinish(dark);
        string[] values =
        [
            finish.Panel, finish.Surface, finish.Chrome, finish.Header, finish.Plot, finish.Search,
            finish.Selected, finish.SelectedText, finish.Text, finish.Divider
        ];
        for (var index = 0; index < SurfaceKeys.Length; index++)
            resources[SurfaceKeys[index]] = new SolidColorBrush(Color.Parse(values[index]));

        var accentColor = Color.Parse(finish.UiAccent ?? DefaultTabAccent(dark));
        if (dark && finish.UiAccent is null)
            accentColor = FitContrast(accentColor, Color.Parse(finish.Panel), Color.Parse(finish.Plot), dark);
        resources["TabItemHeaderSelectedPipeFill"] = new SolidColorBrush(accentColor);
    }

    private AppearanceCatalog.Finish SurfaceFinish(bool dark) =>
        Theme >= 3 ? AppearanceCatalog.Finishes[Theme - 3] : dark ? DefaultDark : DefaultLight;

    private string DefaultTabAccent(bool dark)
    {
        if (!dark) return "#1469B5";
        return (Palette == CustomIndex ? AppearanceCatalog.Presets[AppearanceCatalog.ClassicPaletteIndex]!.Dark
            : OriginalColors(true)).Cpu;
    }

    internal void ApplyPalette(Control control)
    {
        var dark = control.ActualThemeVariant == ThemeVariant.Dark;
        var finish = SurfaceFinish(dark);
        var colors = OriginalColors(dark).ToArray();
        control.Resources["MonitorSeriesPatterns"] = AppearanceCatalog.Presets[Palette]?.Name is
            "Colorblind" or "High-Contrast";
        var surface = Color.Parse(finish.Panel);
        var plot = Color.Parse(finish.Plot);
        for (var index = 0; index < MetricKeys.Length; index++)
        {
            var color = FitContrast(Color.Parse(colors[index]), surface, plot, dark);
            control.Resources[MetricKeys[index]] = new SolidColorBrush(color);
        }
    }

    private static Color FitContrast(Color seed, Color surface, Color plot, bool dark)
    {
        bool Readable(Color color) => Contrast(color, surface) >= 4.5 && Contrast(color, plot) >= 3.5;
        if (Readable(seed)) return seed;
        var target = dark ? 255 : 0;
        var low = 0d;
        var high = 1d;
        Color Mix(double alpha) => Color.FromRgb(
            (byte)Math.Round(seed.R + (target - seed.R) * alpha),
            (byte)Math.Round(seed.G + (target - seed.G) * alpha),
            (byte)Math.Round(seed.B + (target - seed.B) * alpha));
        for (var i = 0; i < 12; i++)
        {
            var middle = (low + high) / 2;
            if (Readable(Mix(middle))) high = middle;
            else low = middle;
        }
        return Mix(high);
    }

    private static double Contrast(Color a, Color b)
    {
        static double Linear(byte channel)
        {
            var raw = channel / 255d;
            return raw <= 0.04045 ? raw / 12.92 : Math.Pow((raw + 0.055) / 1.055, 2.4);
        }
        static double Luminance(Color value) => 0.2126 * Linear(value.R) + 0.7152 * Linear(value.G) + 0.0722 * Linear(value.B);
        var left = Luminance(a);
        var right = Luminance(b);
        return (Math.Max(left, right) + 0.05) / (Math.Min(left, right) + 0.05);
    }
}
