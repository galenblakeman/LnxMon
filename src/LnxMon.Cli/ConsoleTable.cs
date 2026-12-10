using System.Text.Json;

internal static class ConsoleTable
{
    public static void Write(JsonElement report, string indent = "")
    {
        foreach (var field in report.EnumerateObject())
        {
            switch (field.Value.ValueKind)
            {
                case JsonValueKind.Array:
                    Console.WriteLine($"{indent}{field.Name}");
                    WriteRows(field.Value, indent + "  ");
                    break;
                case JsonValueKind.Object:
                    Console.WriteLine($"{indent}{field.Name}");
                    Write(field.Value, indent + "  ");
                    break;
                default:
                    Console.WriteLine($"{indent}{field.Name,-24} {Display(field.Value)}");
                    break;
            }
        }
    }

    private static void WriteRows(JsonElement value, string indent)
    {
        if (value.GetArrayLength() == 0)
        {
            Console.WriteLine($"{indent}(none observed)");
            return;
        }

        if (value[0].ValueKind != JsonValueKind.Object)
        {
            foreach (var item in value.EnumerateArray()) Console.WriteLine(indent + Display(item));
            return;
        }
        if (value[0].EnumerateObject().Any(field => field.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array))
        {
            foreach (var item in value.EnumerateArray())
            {
                Write(item, indent);
                Console.WriteLine();
            }
            return;
        }

        var columns = value[0].EnumerateObject().Select(field => field.Name).ToArray();
        var rows = value.EnumerateArray().Select(item => columns.Select(name => Display(item.GetProperty(name))).ToArray()).ToArray();
        var widths = columns.Select((name, index) => Math.Min(48, Math.Max(name.Length, rows.Max(row => row[index].Length)))).ToArray();
        Console.WriteLine(indent + FormatRow(columns, widths));
        foreach (var row in rows) Console.WriteLine(indent + FormatRow(row, widths));
    }

    private static string FormatRow(string[] cells, int[] widths) =>
        string.Join("  ", cells.Select((cell, index) => cell.Length > widths[index]
            ? cell[..(widths[index] - 1)] + "…" : cell.PadRight(widths[index]))).TrimEnd();

    private static string Display(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null) return "—";
        if (value.ValueKind == JsonValueKind.Number && !value.TryGetInt64(out _) && !value.TryGetUInt64(out _) &&
            value.TryGetDouble(out var number))
            return number.ToString("G5", System.Globalization.CultureInfo.InvariantCulture);
        return string.Concat(value.ToString().Select(c => char.IsControl(c) ? ' ' : c));
    }
}
