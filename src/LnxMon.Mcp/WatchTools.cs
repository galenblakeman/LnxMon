using MonCore.Linux;

internal sealed class WatchTools : IAsyncDisposable
{
    private readonly object _gate = new();
    private CancellationTokenSource? _stop;
    private Task? _worker;
    private LinuxWatchResult _status = new(0, null, "idle");
    private string? _error;

    public Tool[] Catalog =>
    [
        new("start_incident_watch", "Watch a threshold and save new incidents to an existing folder. Confirm the recording with the user first. " +
            "Network thresholds are in Mbps. Other thresholds are percentages. Saves after 15 follow-up samples.",
            [new("folder", "string", MaxLength: 4096, Required: true),
                new("metric", "string", Choices: ["cpu", "memory", "primary-disk", "secondary-disk", "network", "gpu"], Required: true),
                new("threshold", "number", Required: true), new("holdSeconds", "integer", 1, 300),
                new("maximumSeconds", "integer", 1, 3600), new("maxCaptures", "integer", 1, 20)],
            (a, ct) => Task.FromResult(Start(LinuxWatchOptions.Create(a.String("folder")!, a.String("metric")!,
                a.Double("threshold"), a.Int("holdSeconds") ?? 3, a.Int("maximumSeconds") ?? 300,
                a.Int("maxCaptures") ?? 1), ct)), ReadOnly: false),
        new("get_incident_watch_status", "Report this MCP session's active or last watch.", [],
            (_, _) => Task.FromResult(Status())),
        new("stop_incident_watch", "Stop this MCP session's watch and discard an unfinished follow-up window.", [],
            (_, _) => StopAsync(), ReadOnly: false)
    ];

    private object Start(LinuxWatchOptions options, CancellationToken token)
    {
        lock (_gate)
        {
            token.ThrowIfCancellationRequested();
            if (_worker is { IsCompleted: false }) throw new ArgumentException("An incident watch is already active.");
            _stop?.Dispose();
            _stop = new();
            var stop = _stop.Token;
            _status = new(0, null, "watching");
            _error = null;
            _worker = Task.Run(async () =>
            {
                try { Update(await LinuxIncidentWatch.RunAsync(options, Update, stop)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    lock (_gate)
                    {
                        _status = _status with { Reason = "failed" };
                        _error = ex.Message;
                    }
                }
            });
            return Status();
        }
    }

    private void Update(LinuxWatchResult status)
    {
        lock (_gate) _status = status;
    }

    private object Status()
    {
        lock (_gate)
            return new { Active = _worker is { IsCompleted: false } && _status.Reason == "watching",
                _status.SavedCount, _status.LastFileName, _status.Reason, Error = _error };
    }

    private async Task<object> StopAsync()
    {
        Task? worker;
        lock (_gate)
        {
            _stop?.Cancel();
            worker = _worker;
        }
        if (worker is not null) await worker;
        return Status();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _stop?.Dispose();
    }
}
