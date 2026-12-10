using System.Text.Json;

namespace LnxMon;

internal sealed record PaletteColors(string Cpu, string Memory, string Disk, string Network, string Gpu,
    string SecondDisk, string Temperature)
{
    internal string[] ToArray() => [Cpu, Memory, Disk, Network, Gpu, SecondDisk, Temperature];

    internal static PaletteColors? From(IReadOnlyList<string?> values) =>
        values.Count == 7 && values.All(IsHex)
            ? new(values[0]!, values[1]!, values[2]!, values[3]!, values[4]!, values[5]!, values[6]!)
            : null;

    internal static bool IsHex(string? color) =>
        color is { Length: 7 } && color[0] == '#' && color.AsSpan(1).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;
}

internal sealed record NamedChartPalette(Guid Id, string Name, PaletteColors Colors)
{
    internal const int Limit = 256;

    internal static string? ValidName(string? name) =>
        name?.Trim() is { Length: > 0 and <= 64 } trimmed && !trimmed.Any(char.IsControl) ? trimmed : null;

    internal static string UniqueName(string name, IEnumerable<string> existing)
    {
        var names = existing.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidate = name;
        for (var number = 2; names.Contains(candidate); number++)
        {
            var suffix = $" ({number})";
            var length = Math.Min(name.Length, 64 - suffix.Length);
            if (char.IsHighSurrogate(name[length - 1])) length--;
            candidate = name[..length].TrimEnd() + suffix;
        }
        return candidate;
    }

    internal static NamedChartPalette[] Normalize(IEnumerable<NamedChartPalette>? palettes)
    {
        var result = new List<NamedChartPalette>();
        var ids = new HashSet<Guid>();
        foreach (var palette in palettes ?? [])
        {
            if (result.Count >= Limit) break;
            if (palette is null || palette.Id == Guid.Empty || !ids.Add(palette.Id) ||
                ValidName(palette.Name) is not { } name || palette.Colors is not { } colors ||
                PaletteColors.From(colors.ToArray()) is null) continue;
            result.Add(palette with { Name = UniqueName(name, result.Select(item => item.Name)) });
        }
        return result.ToArray();
    }
}

internal static class ChartPaletteFile
{
    private const string Format = "winmon.chart-palettes";
    private const int MaximumBytes = 1_048_576;
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private sealed record PaletteEntry(string Name, PaletteColors Colors);
    private sealed record Document(string Format, int Version, PaletteEntry[] Palettes);

    internal static async Task<NamedChartPalette[]> ReadAsync(string path, IReadOnlyList<NamedChartPalette> library)
    {
        await using var stream = File.OpenRead(path);
        if (stream.Length > MaximumBytes) throw new InvalidDataException("The palette file exceeds 1 MiB.");
        var bytes = new byte[(int)stream.Length];
        await stream.ReadExactlyAsync(bytes);
        if (stream.ReadByte() != -1) throw new InvalidDataException("The palette file changed during import.");
        var start = bytes.AsSpan().StartsWith("\uFEFF"u8) ? 3 : 0;
        var document = JsonSerializer.Deserialize<Document>(bytes.AsSpan(start), Options);
        if (document is not { Format: Format, Version: 1, Palettes.Length: > 0 } ||
            document.Palettes.Length > NamedChartPalette.Limit - library.Count)
            throw new InvalidDataException("Unsupported palette file or the palette library is full.");

        var names = library.Select(entry => entry.Name).ToList();
        var imported = new List<NamedChartPalette>();
        foreach (var entry in document.Palettes)
        {
            if (NamedChartPalette.ValidName(entry?.Name) is not { } name ||
                entry?.Colors is not { } colors || PaletteColors.From(colors.ToArray()) is null)
                throw new InvalidDataException("The palette file contains an invalid name or color.");
            var unique = NamedChartPalette.UniqueName(name, names);
            names.Add(unique);
            imported.Add(new NamedChartPalette(Guid.NewGuid(), unique, colors));
        }
        return imported.ToArray();
    }

    internal static async Task WriteAsync(string path, IReadOnlyList<NamedChartPalette> palettes)
    {
        var document = new Document(Format, 1, palettes.Select(entry => new PaletteEntry(entry.Name, entry.Colors)).ToArray());
        var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".palette-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(stream, document, Options);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
