using System.Globalization;
using System.Text;
using MonCore.Monitoring;

namespace MonCore.Linux;

/// <summary>Atomic CSV export of the selected resource metric or ICMP minute summaries.</summary>
public static class LinuxTrendCsv
{
    public static void Write(string path, IReadOnlyList<ResourceTrendBucket> buckets, ResourceTrendMetric? metric)
    {
        var destination = Path.GetFullPath(path);
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".lnxmon-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using var writer = new StreamWriter(stream, new UTF8Encoding(true), leaveOpen: true);
                if (metric is { } key) WriteResource(writer, buckets, key);
                else WriteProbes(writer, buckets);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static void WriteResource(TextWriter writer, IReadOnlyList<ResourceTrendBucket> buckets, ResourceTrendMetric metric)
    {
        writer.WriteLine("minute_utc,metric,device_id,device_label,average,minimum,maximum,observed_seconds,discontinuity");
        foreach (var bucket in buckets)
        {
            if (!bucket.Values.TryGetValue(metric, out var reading)) continue;
            writer.WriteLine(string.Join(',', Timestamp(bucket.StartUtc), metric, Text(reading.DeviceId), Text(reading.DeviceLabel),
                reading.IsBreak ? "" : Number(reading.Average), reading.IsBreak ? "" : Number(reading.Minimum),
                reading.IsBreak ? "" : Number(reading.Maximum), Number(reading.ObservedSeconds), reading.Break));
        }
    }

    private static void WriteProbes(TextWriter writer, IReadOnlyList<ResourceTrendBucket> buckets)
    {
        writer.WriteLine("minute_utc,target,replies,timeouts,unavailable,average_round_trip_ms,peak_round_trip_ms");
        foreach (var bucket in buckets)
        foreach (var probe in bucket.NetworkProbes ?? [])
            writer.WriteLine(string.Join(',', Timestamp(bucket.StartUtc), Text(probe.Target), Number(probe.Replies),
                Number(probe.Timeouts), Number(probe.Unavailable), Number(probe.AverageRoundTripMilliseconds),
                Number(probe.PeakRoundTripMilliseconds)));
    }

    private static string Timestamp(DateTimeOffset time) => time.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
    private static string Number(double? value) => value?.ToString("G", CultureInfo.InvariantCulture) ?? "";

    private static string Text(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var trimmed = value.TrimStart();
        if (trimmed.Length > 0 && trimmed[0] is '=' or '+' or '-' or '@' || value[0] is '\t' or '\r' or '\n')
            value = "'" + value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }
}
