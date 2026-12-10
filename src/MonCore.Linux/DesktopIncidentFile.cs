using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using MonCore.Monitoring;

namespace MonCore.Linux;

public sealed record IncidentServiceSnapshot(DateTimeOffset ObservedAt, LinuxServiceInventoryResult Inventory,
    LinuxServiceJobsResult Jobs);

public sealed record IncidentConnectionFrame(int Index, NetworkConnectionsFrame Frame, IncidentTraffic? Traffic);

public sealed record IncidentTraffic(bool Available, int ObservedSockets, int UnattributedSockets, bool ScanIncomplete,
    IncidentProcessTraffic[] Processes, Dictionary<string, TcpTrafficReading> Apps)
{
    public static IncidentTraffic? Capture(NetworkConnectionsFrame frame, IReadOnlyList<ProcessUsage> owners)
    {
        if (TcpTrafficSnapshot.For(frame) is not { } traffic) return null;
        var identities = frame.Connections.Select(connection => connection.Identity).OfType<ProcessLifetimeIdentity>().ToHashSet();
        var paths = owners.Where(owner => identities.Contains(owner.Identity)).Select(owner => owner.ImagePath)
            .ToHashSet(StringComparer.Ordinal);
        return new(traffic.Available, traffic.ObservedSockets, traffic.UnattributedSockets, traffic.ScanIncomplete,
            traffic.ByProcess.Where(pair => identities.Contains(pair.Key))
                .Select(pair => new IncidentProcessTraffic(pair.Key, pair.Value)).ToArray(),
            traffic.ByApp.Where(pair => paths.Contains(pair.Key)).ToDictionary(StringComparer.Ordinal));
    }

    public TcpTrafficSnapshot Restore() => new(Available, ObservedSockets, UnattributedSockets, ScanIncomplete,
        Processes.ToDictionary(row => row.Identity, row => row.Reading), Apps);
}

public sealed record IncidentProcessTraffic(ProcessLifetimeIdentity Identity, TcpTrafficReading Reading);

public sealed record IncidentServiceChange(int Index, int Manager, IncidentServiceSnapshot? Snapshot);

public sealed record IncidentActivity(IncidentConnectionFrame[] Connections, IncidentServiceChange[] Services)
{
    public static IncidentActivity Empty { get; } = new([], []);

    public ConnectionCapture[] RestoreConnections(IncidentRecording recording) =>
        Connections.Select(point =>
        {
            var observation = recording.Observations[point.Index];
            return new ConnectionCapture(observation.Sample, point.Frame, observation.Owners, observation.Network);
        }).ToArray();

    public IncidentServiceSnapshot? ServicesAt(int index, int manager) =>
        Services.LastOrDefault(point => point.Manager == manager && point.Index <= index)?.Snapshot;
}

/// <summary>Keep the MonCore incident readable by older desktop and headless clients.</summary>
public static class DesktopIncidentFile
{
    private const string ActivityProperty = "LinuxActivity";
    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new EndpointConverter(), new LifetimeConverter() }
    };

    private sealed record Envelope(IncidentActivity? LinuxActivity);

    public static (IncidentRecording Recording, IncidentActivity Activity) Load(string path)
    {
        var recording = IncidentRecording.Load(path);
        using var file = File.OpenRead(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        var activity = JsonSerializer.Deserialize<Envelope>(gzip, Json)?.LinuxActivity ?? IncidentActivity.Empty;
        var count = recording.Observations.Length;
        if (activity.Connections is null || activity.Services is null ||
            activity.Connections.Any(point => point?.Frame is null || point.Index < 0 || point.Index >= count) ||
            activity.Connections.Select(point => point.Index).Distinct().Count() != activity.Connections.Length ||
            activity.Services.Any(point => point is null || point.Index < 0 || point.Index >= count || point.Manager is < 0 or > 1))
            throw new InvalidDataException("Incident activity references an invalid observation.");
        return (recording, new IncidentActivity(activity.Connections.OrderBy(point => point.Index).ToArray(),
            activity.Services.OrderBy(point => point.Index).ToArray()));
    }

    public static void Save(string path, IncidentRecording recording, IncidentActivity activity, bool overwrite = true)
    {
        if (activity.Connections.Length == 0 && activity.Services.Length == 0)
        {
            recording.Save(path, overwrite);
            return;
        }

        var temporary = path + "." + Guid.NewGuid().ToString("N");
        var corePath = temporary + ".core";
        try
        {
            recording.Save(corePath, overwrite: false);
            using (var input = new GZipStream(File.OpenRead(corePath), CompressionMode.Decompress))
            using (var output = new GZipStream(CreatePrivateFile(temporary), CompressionLevel.Fastest))
            {
                if (input.ReadByte() != '{') throw new InvalidDataException("Unexpected incident encoding.");
                output.Write(System.Text.Encoding.UTF8.GetBytes($"{{\"{ActivityProperty}\":"));
                JsonSerializer.Serialize(output, activity, Json);
                output.WriteByte((byte)',');
                input.CopyTo(output);
            }
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            File.Delete(temporary);
            File.Delete(corePath);
        }
    }

    private static FileStream CreatePrivateFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (OperatingSystem.IsLinux()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, options);
    }

    private sealed record Lifetime(int ProcessId, long StartToken, ProcessLifetimeDomain Domain);

    private sealed class LifetimeConverter : JsonConverter<ProcessLifetimeIdentity>
    {
        public override ProcessLifetimeIdentity Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            var lifetime = JsonSerializer.Deserialize<Lifetime>(ref reader, options)
                ?? throw new JsonException("Invalid incident process identity.");
            return new(lifetime.ProcessId, lifetime.StartToken, lifetime.Domain);
        }

        public override void Write(Utf8JsonWriter writer, ProcessLifetimeIdentity value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, new Lifetime(value.ProcessId, value.StartToken, value.Domain), options);
    }

    private sealed class EndpointConverter : JsonConverter<IPEndPoint>
    {
        public override IPEndPoint Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            reader.GetString() is { } text && IPEndPoint.TryParse(text, out var endpoint)
                ? endpoint : throw new JsonException("Invalid incident endpoint.");

        public override void Write(Utf8JsonWriter writer, IPEndPoint value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString());
    }
}
