using System.Text.Json;

internal static class ConsoleCsv
{
    private static readonly string[] RowFields =
        ["processes", "connections", "services", "apps", "samples", "metrics", "incidents"];

    public static void Write(JsonElement report, TextWriter output)
    {
        var table = RowFields.Select(name => report.TryGetProperty(name, out var array) ? (name, array) : default)
            .FirstOrDefault(item => item.array.ValueKind == JsonValueKind.Array);
        var common = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in report.EnumerateObject().Where(property => property.Name != table.name))
            Flatten(property.Name, property.Value, common);

        var rows = new List<Dictionary<string, string>>();
        if (table.array.ValueKind == JsonValueKind.Array)
        {
            foreach (var value in table.array.EnumerateArray())
            {
                var row = new Dictionary<string, string>(common, StringComparer.Ordinal);
                Flatten(table.name, value, row);
                rows.Add(row);
            }
        }
        if (rows.Count == 0) rows.Add(common);

        var fields = rows.SelectMany(row => row.Keys).Distinct(StringComparer.Ordinal).ToArray();
        output.WriteLine(string.Join(",", fields.Select(Escape)));
        foreach (var row in rows)
            output.WriteLine(string.Join(",", fields.Select(field => Escape(row.GetValueOrDefault(field, "")))));
    }

    private static void Flatten(string path, JsonElement value, Dictionary<string, string> row)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject()) Flatten(path + "." + property.Name, property.Value, row);
        }
        else row[path] = value.ValueKind switch
        {
            JsonValueKind.Null => "",
            JsonValueKind.String => Neutralize(value.GetString()!),
            _ => value.GetRawText()
        };
    }

    private static string Neutralize(string value) => value.TrimStart() is ['=' or '+' or '-' or '@', ..] ||
        value.StartsWith('\t') || value.StartsWith('\r') ? "'" + value : value;

    private static string Escape(string value) => value.IndexOfAny([',', '"', '\r', '\n']) >= 0
        ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
}
