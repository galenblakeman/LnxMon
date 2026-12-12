// Color values adapted from MacMon v6.0.1 and its shared WinMon catalog.
// See dependencies/winmon-ui/LICENSE for the original MIT notice.
namespace LnxMon;

internal static class AppearanceCatalog
{
    internal sealed record Finish(string Name, bool Light, string Panel, string Surface, string Chrome, string Header,
        string Plot, string Search, string Selected, string SelectedText, string Text, string Divider, string? UiAccent = null);
    internal sealed record Preset(string Name, PaletteColors Dark, PaletteColors Light);

    internal static readonly Finish[] Finishes =
    [
        new("Candy", true, "#FFF8F1", "#FFFFFF", "#F7A6C7", "#F7A6C7", "#FFFCF9", "#FFFFFF", "#C71D68", "#FFFFFF", "#2E2134", "#D3C6CE", "#BF155D"),
        new("Copper", false, "#574033", "#71503E", "#A67556", "#77513C", "#171D24", "#2E2927", "#B77A4D", "#15191E", "#FFF1E6", "#956E59"),
        new("Crystal", false, "#1C2938", "#344B61", "#537399", "#435E7D", "#121B27", "#142333", "#426992", "#FFFFFF", "#EDF5FC", "#5A7894", "#A5D0F2"),
        new("Evergreen", false, "#172522", "#23352F", "#30463D", "#273C34", "#111E1B", "#111E1B", "#456C4B", "#FFFFFF", "#EFF3EA", "#52665A", "#87B782"),
        new("Frost", true, "#F2F4F6", "#FFFFFF", "#EDF2F8", "#F1F5FA", "#FFFFFF", "#FFFFFF", "#38698E", "#FFFFFF", "#202B39", "#B9C8D5", "#38698E"),
        new("Gunmetal", false, "#1D252C", "#2A343D", "#3A454D", "#303B43", "#151D26", "#1B252E", "#49687C", "#FFFFFF", "#ECF3F5", "#53626B"),
        new("Midnight", false, "#101A28", "#1B2A3D", "#23364C", "#1D3045", "#0D1724", "#0D1724", "#315A82", "#FFFFFF", "#EAF1F7", "#43566A", "#477DAE"),
        new("Porcelain", true, "#F5F2EB", "#FFFEFA", "#E8E2D8", "#EEE9E0", "#FFFEFA", "#FFFEFA", "#365F85", "#FFFFFF", "#242B31", "#CCC5B9", "#365F85"),
        new("Prism", false, "#1A2031", "#303A53", "#332F5C", "#303A63", "#101624", "#151F32", "#455A91", "#FFFFFF", "#F1F2FF", "#5467A0", "#8DCAFF"),
        new("Sapphire", false, "#10213C", "#1B3050", "#19395F", "#1A3658", "#0B1930", "#0B1930", "#315D90", "#FFFFFF", "#F1F6FF", "#496787", "#5C9BE0"),
        new("Slate", false, "#2B3A48", "#3D5061", "#526878", "#4D6374", "#111A23", "#14212E", "#56768C", "#FFFFFF", "#F1F6F9", "#647986", "#B6CAD7"),
        new("Wildberry", false, "#211629", "#38203F", "#492447", "#4A2549", "#1D1424", "#25162C", "#753259", "#FFF3F9", "#FFF1FA", "#69405F", "#E36B9D"),
    ];

    internal static readonly Preset?[] Presets =
    [
        new("Classic", new("#73FF35", "#4285FF", "#FF773D", "#9B4DCA", "#00F0C8", "#FFD044", "#A18CFF"), new("#36751B", "#1469B5", "#B8461B", "#9B4DCA", "#007B83", "#876300", "#7439B3")),
        new("Neon", new("#00E5FF", "#FF1493", "#B6FF00", "#FF6D00", "#A100FF", "#FFE600", "#FF86A5"), new("#0090C1", "#F0127F", "#4E9700", "#E55900", "#9A00F0", "#B07D00", "#AD3C61")),
        new("Ocean", new("#55CFFF", "#B0A0FF", "#FFAE70", "#FF89B5", "#60E0BD", "#E5D66A", "#B779FF"), new("#006C96", "#6745A5", "#9E4810", "#A02E62", "#08765C", "#776600", "#8C3A9B")),
        new("Earth Tones", new("#60CA81", "#E29F3D", "#D7673B", "#B7A8E2", "#E7CCA3", "#CAAF60", "#7EA9FF"), new("#428156", "#A06D20", "#963712", "#573669", "#6F4E33", "#706F33", "#3956B8")),
        null, // Reserved for the legacy custom palette index.
        new("Colorblind", new("#56B4E9", "#E69F00", "#F0E442", "#CC79A7", "#3DCCA2", "#FF8053", "#D8A3FF"), new("#0173B3", "#A8733B", "#908000", "#8C356B", "#0A7A59", "#973B00", "#8C3A9B")),
        new("High-Contrast", new("#05C49A", "#5C7CFF", "#FC581E", "#A67FE0", "#87CEFA", "#ECB925", "#FF83CA"), new("#008A6A", "#0000CD", "#EF4B0E", "#663791", "#1280C3", "#744E00", "#A33878")),
        new("Sophisticated", new("#D5E8A3", "#C5CBEF", "#DFA895", "#C99AA4", "#B4E3D3", "#CDBA96", "#91A0FF"), new("#6E8C3F", "#6673C2", "#BF6F55", "#A86478", "#3E8F7A", "#957A4E", "#664EB8")),
        new("Vibrant", new("#2E9E5E", "#3A9AE0", "#4F8F84", "#4A7FE8", "#8AD6CF", "#B8C9A8", "#FF83CA"), new("#014421", "#0072B5", "#2F5F57", "#0047AB", "#1F8F87", "#6B8752", "#A33878")),
        new("Cool Tech", new("#00A8E8", "#00C9A7", "#FF6F59", "#4B6584", "#80ED99", "#845EC2", "#FFC266"), new("#00A8E8", "#00C9A7", "#FF6F59", "#4B6584", "#80ED99", "#845EC2", "#895B09")),
        new("Studio", new("#59A14F", "#4E79A7", "#F28E2B", "#B07AA1", "#76B7B2", "#EDC949", "#D28DFF"), new("#59A14F", "#4E79A7", "#F28E2B", "#B07AA1", "#76B7B2", "#EDC949", "#7439B3")),
        new("Signal", new("#009E73", "#0072B2", "#D55E00", "#CC79A7", "#56B4E9", "#E69F00", "#FF83CA"), new("#007A57", "#0B4F8A", "#A33C00", "#B0588A", "#298DCD", "#B57A00", "#9A387E")),
        new("Botanical", new("#66A61E", "#7570B3", "#D95F02", "#E7298A", "#1B9E77", "#E6AB02", "#CC9CFF"), new("#66A61E", "#7570B3", "#D95F02", "#E7298A", "#1B9E77", "#E6AB02", "#7439B3")),
        new("Spectrum", new("#22A884", "#3A8FA8", "#7AD151", "#6F75C8", "#B06CD8", "#FDE725", "#F9A17C"), new("#1E8F70", "#2A6F8E", "#4F8F1F", "#3E4A8F", "#5A0F6E", "#8A7A00", "#B4365A")),
        new("Arcade", new("#FF1744", "#2979FF", "#00E676", "#FFEA00", "#D500F9", "#FF9100", "#6DD0FF"), new("#F0153F", "#2266F0", "#009C4E", "#B07D00", "#B800D9", "#C24E00", "#2562B7")),
        new("Tropical", new("#FF3D71", "#00B8D9", "#FFAB00", "#6554FF", "#00C896", "#FF5630", "#A6ADFF"), new("#FF3D71", "#00B8D9", "#FFAB00", "#6554FF", "#00C896", "#FF5630", "#6941C6")),
        new("Candy", new("#7EE36E", "#5FA8FF", "#FF9C52", "#FF7DB8", "#45E0C6", "#FFD25E", "#A18CFF"), new("#1F6A2D", "#1265C0", "#C2430A", "#910B43", "#0E7A6C", "#694100", "#7439B3")),
        new("Wildberry", new("#9BD87B", "#81A8FF", "#FD9E5A", "#FF5BA0", "#AA7BD6", "#FFD56C", "#6DD0FF"), new("#4D8A2E", "#185BCF", "#B4510C", "#C2195B", "#7436A8", "#724700", "#17668D")),
        new("Copper", new("#77DC95", "#AFC0E5", "#F3D447", "#FD9CB6", "#97F4F0", "#C9A9FF", "#FF9478"), new("#206B31", "#2F60C6", "#8A6A00", "#B52162", "#1A7B87", "#602994", "#B4365A")),
        new("Gunmetal", new("#5CE47F", "#6BB7FA", "#FFAF21", "#F05FCE", "#9A86FD", "#FF6B4A", "#6DD0FF"), new("#297F3B", "#2B60B7", "#B66400", "#B0257F", "#443BBA", "#B32F21", "#17668D")),
    ];
    internal const int ClassicPaletteIndex = 0;

    internal static int PaletteAfterThemeChange(string previousTheme, string theme, int currentPalette) =>
        currentPalette == ClassicPaletteIndex || currentPalette == DefaultPaletteIndex(previousTheme)
            ? DefaultPaletteIndex(theme) : currentPalette;

    private static readonly Dictionary<string, string> DefaultPaletteNames = new(StringComparer.Ordinal)
    {
        ["Candy"] = "Candy",
        ["Copper"] = "Copper",
        ["Gunmetal"] = "Gunmetal",
        ["Wildberry"] = "Wildberry",
        ["Crystal"] = "Cool Tech",
        ["Evergreen"] = "Earth Tones",
        ["Porcelain"] = "Earth Tones",
        ["Frost"] = "High-Contrast",
        ["Midnight"] = "Neon",
        ["Prism"] = "Arcade",
        ["Sapphire"] = "Tropical",
        ["Slate"] = "Ocean"
    };

    internal static int DefaultPaletteIndex(string theme)
    {
        var name = theme is not null ? DefaultPaletteNames.GetValueOrDefault(theme, "Classic") : "Classic";
        return Array.FindIndex(Presets, preset => preset?.Name == name);
    }
}
