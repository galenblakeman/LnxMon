using System.Runtime.InteropServices;
using MonCore.Monitoring;

namespace MonCore.Linux;

public sealed record LinuxProcessReading(int Pid, string Name, long StartToken, string Domain,
    double? CpuPercent, ulong? ResidentBytes, double? IoBytesPerSecond, double? GpuPercent, long? ThreadCount)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? Members { get; init; }
    public long? HandleCount { get; init; }
}

public sealed record LinuxLiveWindow(IReadOnlyList<MonitorSample> Samples, NetworkConnectionsFrame? Connections,
    UsageLedger Usage, SamplingError? Error, LinuxMeterReadings? Meters)
{
    public MonitorSample Latest => Samples[^1];
}

public static class LinuxLiveReports
{
    public static async Task<LinuxLiveWindow> SampleAsync(int durationSeconds, CancellationToken cancellationToken,
        bool connections = false, SamplingOptions? devices = null, bool processTraffic = false,
        bool collectFileDescriptors = false)
    {
        if (durationSeconds is < 0 or > 300)
            throw new ArgumentOutOfRangeException(nameof(durationSeconds));
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Live monitoring requires Linux procfs and sysfs.");

        LinuxFrameSource? collector = null;
        var session = LinuxMonitorSession.Create(
            () => new LinuxMonitoringOptions(ProcessTraffic: processTraffic)
            {
                CollectConnections = connections || processTraffic,
                CollectFileDescriptorCounts = collectFileDescriptors
            },
            () => (devices ?? new SamplingOptions()) with { RetainAll = true }, action => action(), source => collector = source);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(durationSeconds + 10));
        var samples = new List<MonitorSample>(durationSeconds + 1);
        session.LiveSampleRecorded += sample =>
        {
            samples.Add(sample);
            if (samples.Count > durationSeconds) stop.Cancel();
        };
        try
        {
            await session.Run(stop.Token);
            cancellationToken.ThrowIfCancellationRequested();
            if (samples.Count <= durationSeconds)
                throw new TimeoutException("The Linux collector did not complete the requested sample window.");
            return new(samples, session.Connections.Latest?.Connections, session.Usage, session.Error, collector?.MeterReadings);
        }
        finally
        {
            session.Close();
        }
    }

    public static async Task ObserveAsync(Action<MonitorSample, NetworkConnectionsFrame?> observe,
        CancellationToken cancellationToken, bool connections = false, SamplingOptions? devices = null,
        Func<LinuxMonitoringOptions>? monitoring = null)
    {
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("Live monitoring requires Linux.");
        var session = LinuxMonitorSession.Create(
            monitoring ?? (() => new LinuxMonitoringOptions(ProcessTraffic: false) { CollectConnections = connections }),
            () => (devices ?? new SamplingOptions()) with { RetainAll = true }, action => action());
        session.LiveSampleRecorded += sample => observe(sample, session.Connections.Latest?.Connections);
        try { await session.Run(cancellationToken); }
        finally { session.Close(); }
    }

    public static LinuxProcessReading Process(ProcessUsage process) =>
        new(process.ProcessId, process.Name, process.Identity.StartToken, process.Identity.Domain.ToString(),
            process.ObservedCpuPercent, process.WorkingSetBytes, process.IoBytesPerSecond, process.GpuPercent,
            process.ThreadCount) { HandleCount = process.HandleCount };

    public static LinuxProcessReading[] Processes(MonitorSample sample, string sort, int limit, string? filter = null,
        bool grouped = false) =>
        (grouped ? ProcessRanking.Rank([sample], grouped: true, includeInactive: true,
            identityPolicy: ProcessIdentityPolicy.ExactPaths).Processes : sample.Processes)
            .Where(process => string.IsNullOrEmpty(filter) ||
                process.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                process.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture).Contains(filter, StringComparison.Ordinal))
            .OrderByDescending(process => sort switch
            {
                "cpu" => process.ObservedCpuPercent,
                "memory" => process.WorkingSetBytes,
                "io" => process.IoBytesPerSecond,
                "gpu" => process.GpuPercent,
                "threads" => process.ThreadCount,
                "handles" => process.HandleCount,
                _ => throw new ArgumentException($"Unknown process sort '{sort}'.")
            })
            .ThenBy(process => process.ProcessId)
            .Take(limit).Select(process => grouped ? Process(process) with { Members = Math.Max(1, process.MemberCount) } : Process(process)).ToArray();

    public static LinuxProcessReading? FindProcess(MonitorSample sample, int pid, long? token, string? domain)
    {
        var process = sample.Processes.FirstOrDefault(process => process.ProcessId == pid &&
            (token is null || (process.Identity.StartToken == token &&
                string.Equals(process.Identity.Domain.ToString(), domain, StringComparison.Ordinal))));
        return process is null ? null : Process(process);
    }

    public static object Resources(MonitorSample sample)
    {
        var r = sample.Resources;
        return new
        {
            sample.Timestamp, sample.IntervalSeconds, sample.IsGap, CpuPercent = sample.TotalCpuPercent,
            r.CpuClockMhz, CpuTemperatureCelsius = r.CpuTemperature?.Celsius,
            r.MemoryPercent, r.UsedMemoryBytes, r.TotalMemoryBytes, r.AvailableMemoryBytes, r.CachedBytes,
            Disk = new { Name = AvailableName(r.DiskName), r.DiskActivePercent, r.DiskReadBytesPerSecond,
                r.DiskWriteBytesPerSecond, r.DiskResponseSeconds, r.DiskFreeBytes, r.DiskTotalBytes, r.DiskTemperatureCelsius },
            SecondaryDisk = new { Name = AvailableName(r.SecondaryDiskName), r.SecondaryDiskActivePercent,
                r.SecondaryDiskReadBytesPerSecond, r.SecondaryDiskWriteBytesPerSecond, r.SecondaryDiskResponseSeconds,
                r.SecondaryDiskFreeBytes, r.SecondaryDiskTotalBytes, r.SecondaryDiskTemperatureCelsius },
            Network = new { Name = AvailableName(r.NetworkName), r.LinkBitsPerSecond,
                r.ReceiveBytesPerSecond, r.SendBytesPerSecond },
            Gpu = new { Name = AvailableName(r.GpuName), r.GpuPercent, r.GpuMemoryUsedBytes, r.GpuMemoryTotalBytes,
                TemperatureCelsius = r.GpuThermals.FirstOrDefault()?.TemperatureCelsius },
            ObservedProcesses = sample.Processes.Count, sample.UnavailableProcesses
        };
    }

    public static object Hardware(MonitorSample sample, bool includeIdentifiers = false) => new
    {
        OperatingSystem = RuntimeInformation.OSDescription,
        Architecture = RuntimeInformation.OSArchitecture.ToString(),
        Processor = LinuxHardwareInventory.ReadProcessorModel(),
        LogicalProcessors = sample.LogicalProcessorPercents?.Count,
        sample.Resources.TotalMemoryBytes,
        Gpu = AvailableName(sample.Resources.GpuName),
        sample.Resources.GpuMemoryTotalBytes,
        PrimaryDisk = AvailableName(sample.Resources.DiskName),
        SecondaryDisk = AvailableName(sample.Resources.SecondaryDiskName),
        NetworkInterface = AvailableName(sample.Resources.NetworkName),
        sample.Resources.LinkBitsPerSecond,
        Identifiers = includeIdentifiers ? new { BoardSerial = LinuxHardwareInventory.BoardSerial() } : null
    };

    public static object Devices(LinuxLiveWindow window)
    {
        var resources = window.Latest.Resources;
        return new
        {
            Disks = LinuxHardwareInventory.Disks().Select(id =>
                new { Id = id, Primary = id == resources.DiskName, Secondary = id == resources.SecondaryDiskName }).ToArray(),
            Interfaces = LinuxHardwareInventory.Interfaces()
                .Select(id => new { Id = id, Selected = id == resources.NetworkId }).ToArray(),
            Gpus = (window.Meters?.GpuDevices ?? [])
                .Select(device => new { device.Id, device.Name, Selected = device.Id == resources.GpuId }).ToArray()
        };
    }

    public static object Usage(LinuxLiveWindow window, int limit, string? filter = null, string sort = "cpu-time") =>
        Usage(window.Usage, limit, filter, sort, window.Samples[0].Timestamp, window.Latest.Timestamp,
            window.Samples.Sum(point => point.IntervalSeconds));

    public static object Usage(UsageLedger usage, int limit, string? filter, string sort,
        DateTimeOffset since, DateTimeOffset? until, double observedSeconds, string? source = null)
    {
        var apps = usage.Apps.Where(app => string.IsNullOrEmpty(filter) ||
            app.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        var ranked = sort switch
        {
            "io" => apps.OrderByDescending(app => app.IoBytes),
            "gpu-time" => apps.OrderByDescending(app => app.GpuSeconds),
            "processes" => apps.OrderByDescending(app => app.Lifetimes),
            "last-active" => apps.OrderByDescending(app => app.LastActive?.Timestamp),
            _ => apps.OrderByDescending(app => app.CpuTicks)
        };
        return new
        {
            Source = source ?? "freshWindow", Since = since, Until = until, ObservedSeconds = observedSeconds,
            usage.MachineBusyTicks, usage.NotAttributedCpuTicks, Matched = apps.Length,
            Apps = ranked.Take(limit).Select(app => new
            {
                app.Name, app.CpuTicks, app.IoBytes, app.GpuSeconds, app.Lifetimes, app.Running,
                LastActiveUtc = app.LastActive?.Timestamp
            }).ToArray()
        };
    }

    public static object Traffic(LinuxLiveWindow window, string sort, int limit,
        int? pid = null, long? token = null, string? domain = null)
    {
        var traffic = TcpTrafficSnapshot.For(window.Connections);
        var names = window.Latest.Processes.ToDictionary(process => process.Identity, process => process.Name);
        var rows = (traffic?.ByProcess ?? new Dictionary<ProcessLifetimeIdentity, TcpTrafficReading>())
            .Where(pair => pid is null || pair.Key.ProcessId == pid &&
                (token is null || pair.Key.StartToken == token && pair.Key.Domain.ToString() == domain))
            .OrderByDescending(pair => sort switch
            {
                "receive" => pair.Value.ReceivedRate,
                "send" => pair.Value.SentRate,
                "received" => pair.Value.ReceivedBytes,
                "sent" => pair.Value.SentBytes,
                _ => throw new ArgumentException("Traffic sort must be receive, send, received or sent.")
            })
            .ThenBy(pair => pair.Key.ProcessId).ToArray();
        return new
        {
            StartUtc = window.Samples[0].Timestamp, window.Latest.Timestamp,
            Source = "observedTcp", Available = traffic?.Available ?? false, Partial = traffic?.ScanIncomplete ?? true,
            traffic?.ObservedSockets, traffic?.UnattributedSockets, Matched = rows.Length,
            Processes = rows.Take(limit).Select(pair => new
            {
                Pid = pair.Key.ProcessId, Name = names.GetValueOrDefault(pair.Key), pair.Key.StartToken,
                Domain = pair.Key.Domain.ToString(), pair.Value.ReceivedBytes, pair.Value.SentBytes,
                ReceiveBytesPerSecond = pair.Value.ReceivedRate, SendBytesPerSecond = pair.Value.SentRate
            }).ToArray()
        };
    }

    public static object Connections(LinuxLiveWindow window, int limit, bool includeEndpoints,
        int? pid = null, long? token = null, string? domain = null)
    {
        var frame = window.Connections;
        var rows = (frame?.Connections ?? []).Where(connection => pid is null ||
            (connection.ProcessId == pid && (token is null ||
                (connection.Identity is { } identity && identity.StartToken == token &&
                    string.Equals(identity.Domain.ToString(), domain, StringComparison.Ordinal))))).ToArray();
        return new
        {
            window.Latest.Timestamp, Available = frame?.Available ?? false,
            Partial = frame is null || frame.Incomplete || frame.PartiallyAvailable,
            Ipv4 = frame?.Ipv4, Ipv6 = frame?.Ipv6,
            frame?.UnavailableProcesses, frame?.UnavailableSockets, frame?.LimitReached,
            Matched = rows.Length,
            Connections = rows.Take(limit).Select(connection => new
            {
                Pid = connection.ProcessId, StartToken = connection.Identity?.StartToken,
                Domain = connection.Identity?.Domain.ToString(),
                Protocol = connection.Protocol.ToString(), State = connection.State?.ToString(),
                LocalEndpoint = includeEndpoints ? connection.LocalEndpoint?.ToString() : null,
                RemoteEndpoint = includeEndpoints ? connection.RemoteEndpoint?.ToString() : null
            }).ToArray()
        };
    }

    private static string? AvailableName(string name) => string.IsNullOrWhiteSpace(name) ? null : name;
}
