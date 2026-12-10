using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MonCore.Linux;

/// <summary>Reads bounded, structured failure metadata from the local journal.</summary>
public static class LinuxFailureJournal
{
    private const string CoredumpId = "fc2e22bc6ee647b6b90729ab34a250b1";
    private const string UnitFailureId = "d9b373ed55a64feb8242e02dbe79a49c";
    private const int EventLimit = 1000;
    private const string OutputFields = "MESSAGE_ID,_EXE,_PID,_SYSTEMD_UNIT,UNIT,USER_UNIT,UNIT_RESULT," +
        "COREDUMP_EXE,COREDUMP_COMM,COREDUMP_UNIT,COREDUMP_USER_UNIT,COREDUMP_SIGNAL,COREDUMP_TIMESTAMP";
    private enum FailureKind { Crash, Freeze }

    public static async Task<object> ListAsync(int days, string? filter, int limit, CancellationToken token)
    {
        if (days is < 1 or > 90 || limit is < 1 or > 100)
            throw new ArgumentException("Specify 1–90 days and 1–100 failure groups.");
        var now = DateTimeOffset.UtcNow;
        return Project(await ReadAsync(now.AddDays(-days), now, filter, null, limit, token), includeNames: true);
    }

    internal static async Task<FailureSearch> DiagnoseAsync(string symptom, DateTimeOffset? time, string? application,
        CancellationToken token)
    {
        var now = DateTimeOffset.UtcNow;
        if (time < now.AddDays(-90) || time > now.AddSeconds(15))
            throw new ArgumentException("Diagnosis timestamp must be within the past 90 days.");
        return await ReadAsync(time?.AddSeconds(-15) ?? now.AddDays(-30), time?.AddSeconds(15) ?? now,
            application, symptom == "crash" ? FailureKind.Crash : FailureKind.Freeze, 20, token);
    }

    internal static object Project(FailureSearch search, bool includeNames) => new
    {
        search.Status, search.StartUtc, search.EndUtc, search.MatchedEvents, search.MatchedGroups, search.Truncated,
        Coverage = new
        {
            Complete = false,
            search.Scopes,
            search.CoreDumpHandler,
            EventLimitPerScope = EventLimit,
            Note = "Only retained records visible to this account are counted. An empty result cannot rule out a crash or hang."
        },
        Groups = search.Groups.Select(group => new
        {
            group.Kind, group.Source,
            Application = includeNames ? group.Application : null,
            Unit = includeNames ? group.Unit : null,
            group.Signal, group.Count, group.FirstUtc, group.LastUtc
        }).ToArray()
    };

    private static async Task<FailureSearch> ReadAsync(DateTimeOffset start, DateTimeOffset end, string? filter,
        FailureKind? kind, int limit, CancellationToken token)
    {
        var scopes = await Task.WhenAll(ReadScopeAsync("system", start, end, kind, token),
            ReadScopeAsync("user", start, end, kind, token));
        var handler = ReadCoreDumpHandler();
        var events = scopes.SelectMany(scope => scope.Events).DistinctBy(entry => entry.Cursor).ToArray();
        var groups = Group(events, filter);
        var coverage = scopes.Select(scope => scope.Coverage).ToArray();
        var available = coverage.Any(scope => scope.Status != "unavailable" && scope.WindowOverlapsVisibleBounds) &&
            (kind != FailureKind.Crash || handler != "other" || events.Length > 0);
        var status = groups.Length > 0 ? "ok" : available ? "notObserved" : "unavailable";
        return new(status, start, end, groups.Sum(group => group.Count), groups.Length,
            groups.Length > limit || coverage.Any(scope => scope.EventLimitReached),
            groups.Take(limit).ToArray(), coverage, handler);
    }

    private static async Task<ScopeResult> ReadScopeAsync(string scope, DateTimeOffset start,
        DateTimeOffset end, FailureKind? kind, CancellationToken token)
    {
        var format = "yyyy-MM-dd HH:mm:ss.ffffff 'UTC'";
        var matches = kind switch
        {
            FailureKind.Crash => new[] { $"MESSAGE_ID={CoredumpId}" },
            FailureKind.Freeze => new[] { $"MESSAGE_ID={UnitFailureId}", "UNIT_RESULT=watchdog" },
            _ => new[] { $"MESSAGE_ID={CoredumpId}", "+", $"MESSAGE_ID={UnitFailureId}", "UNIT_RESULT=watchdog" }
        };
        // Coredump processing can write the journal record after the process failed.
        var journalEnd = kind == FailureKind.Freeze ? end : end.AddMinutes(5);
        var scan = RunAsync(scope, ["--output=json", $"--output-fields={OutputFields}", $"--lines={EventLimit + 1}",
            $"--since={start.ToString(format, CultureInfo.InvariantCulture)}",
            $"--until={journalEnd.ToString(format, CultureInfo.InvariantCulture)}", .. matches], token);
        var bounds = RunAsync(scope, ["--list-boots"], token);
        await Task.WhenAll(scan, bounds);
        var result = await scan;
        var boots = await bounds;
        var (oldest, newest) = VisibleBounds(boots.Output);
        var lines = result.Output?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        var limited = lines.Length > EventLimit;
        var parsed = lines.TakeLast(EventLimit).Select(Parse).OfType<FailureEvent>().ToArray();
        var events = parsed.Where(entry => entry.At >= start && entry.At <= end).ToArray();
        var skipped = Math.Min(lines.Length, EventLimit) - parsed.Length;
        var overlaps = events.Length > 0 || (oldest <= end && newest >= start);
        var reason = result.Error ?? boots.Error ?? (oldest is null ? "noVisibleJournalBounds" :
            oldest > end ? "retentionStartsAfterWindow" : newest < start ? "visibleJournalEndsBeforeWindow" :
            oldest > start ? "retentionStartsWithinWindow" : null);
        var status = result.Output is null || (oldest is null && lines.Length == 0) ? "unavailable" :
            reason is not null || limited || skipped > 0 ? "partial" : "visible";
        return new(new(scope, status, reason, oldest, newest, overlaps, limited, Math.Min(lines.Length, EventLimit), skipped), events);
    }

    internal static FailureEvent? Parse(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var row = document.RootElement;
            var cursor = Field(row, "__CURSOR");
            var timestamp = Timestamp(Field(row, "__REALTIME_TIMESTAMP"));
            if (cursor is null || timestamp is null) return null;
            var reporter = Path.GetFileName(Field(row, "_EXE"));
            var reporterUnit = Field(row, "_SYSTEMD_UNIT");
            switch (Field(row, "MESSAGE_ID"))
            {
                case CoredumpId when reporter == "systemd-coredump" ||
                    reporterUnit is not null && reporterUnit.StartsWith("systemd-coredump@", StringComparison.Ordinal) &&
                    reporterUnit.EndsWith(".service", StringComparison.Ordinal):
                    var executable = Field(row, "COREDUMP_EXE");
                    var name = Path.GetFileName(executable ?? Field(row, "COREDUMP_COMM"));
                    var unit = Field(row, "COREDUMP_USER_UNIT") ?? Field(row, "COREDUMP_UNIT");
                    if (!int.TryParse(Field(row, "COREDUMP_SIGNAL"), NumberStyles.None, CultureInfo.InvariantCulture,
                        out var signal) || signal is < 1 or > 64) return null;
                    var crashTime = Timestamp(Field(row, "COREDUMP_TIMESTAMP"));
                    // Preserve journal time if dump metadata is absent or implausible.
                    var delay = timestamp - crashTime;
                    var at = delay >= -TimeSpan.FromSeconds(1) && delay <= TimeSpan.FromMinutes(5)
                        ? crashTime!.Value : timestamp.Value;
                    return new(cursor, "crash", "systemdCoredump", executable ?? name ?? unit ?? "", name, unit, signal, at);
                case UnitFailureId when Field(row, "UNIT_RESULT") == "watchdog" &&
                    (reporter == "systemd" || Field(row, "_PID") == "1"):
                    var userUnit = Field(row, "USER_UNIT");
                    var service = userUnit ?? Field(row, "UNIT");
                    if (service is null || !service.EndsWith(".service", StringComparison.Ordinal)) return null;
                    return new(cursor, "freeze", "systemdWatchdog", (userUnit is null ? "system:" : "user:") + service,
                        null, service, null, timestamp.Value);
                default:
                    return null;
            }
        }
        catch (JsonException) { return null; }
    }

    internal static FailureGroup[] Group(IEnumerable<FailureEvent> events, string? filter) =>
        events.Where(entry => string.IsNullOrEmpty(filter) ||
                entry.Application?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true ||
                entry.Unit?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true)
            .GroupBy(entry => (entry.Kind, entry.Source, Identity: entry.Identity.Length == 0 ? entry.Cursor : entry.Identity,
                entry.Signal))
            .Select(group =>
            {
                var latest = group.MaxBy(entry => entry.At)!;
                return new FailureGroup(latest.Kind, latest.Source, Label(latest.Application), Label(latest.Unit),
                    latest.Signal, group.Count(), group.Min(entry => entry.At), latest.At);
            })
            .OrderByDescending(group => group.Count).ThenByDescending(group => group.LastUtc).ToArray();

    private static string? Label(string? value) => value is null ? null :
        new string(value.Where(character => !char.IsControl(character)).Take(160).ToArray());

    private static string? Field(JsonElement row, string field) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(field, out var value) &&
        value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

    private static DateTimeOffset? Timestamp(string? text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var micros) &&
        micros <= 253_402_300_799_999_999 ? DateTimeOffset.UnixEpoch.AddTicks(micros * 10) : null;

    internal static (DateTimeOffset? Oldest, DateTimeOffset? Newest) VisibleBounds(string? boots)
    {
        var timestamps = Regex.Matches(boots ?? "", @"[0-9]{4}-[0-9]{2}-[0-9]{2} [0-9]{2}:[0-9]{2}:[0-9]{2} UTC")
            .Select(match => DateTimeOffset.TryParseExact(match.Value, "yyyy-MM-dd HH:mm:ss 'UTC'",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value) ? (DateTimeOffset?)value : null)
            .ToArray();
        return (timestamps.Min(), timestamps.Max());
    }

    private static string ReadCoreDumpHandler()
    {
        try
        {
            var pattern = File.ReadAllText("/proc/sys/kernel/core_pattern").Trim();
            return pattern.StartsWith('|') &&
                Path.GetFileName(pattern[1..].Split(' ', 2)[0]) == "systemd-coredump" ? "systemdCoredump" : "other";
        }
        catch (IOException) { return "unknown"; }
        catch (UnauthorizedAccessException) { return "unknown"; }
    }

    private static async Task<CommandResult> RunAsync(string scope, string[] arguments, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo(File.Exists("/usr/bin/journalctl") ? "/usr/bin/journalctl" : "/bin/journalctl")
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { "--" + scope, "--no-pager", "--utc" }
            }
        };
        process.StartInfo.Environment["LC_ALL"] = "C";
        foreach (var argument in arguments) process.StartInfo.ArgumentList.Add(argument);
        var started = false;
        try
        {
            process.Start();
            started = true;
            var stderr = ReadBoundedAsync(process.StandardError, 32_768, timeout.Token);
            var stdout = ReadBoundedAsync(process.StandardOutput, 4_000_000, timeout.Token);
            await Task.WhenAll(stderr, stdout);
            var output = await stdout;
            var error = await stderr;
            await process.WaitForExitAsync(timeout.Token);
            if (error.Contains("permission", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("insufficient", StringComparison.OrdinalIgnoreCase) ||
                error.Contains("not seeing messages from other users", StringComparison.OrdinalIgnoreCase))
                return new(process.ExitCode == 0 ? output : null, "accessRestricted");
            if (error.Contains("No journal files", StringComparison.OrdinalIgnoreCase)) return new(null, "noJournalFiles");
            return process.ExitCode == 0 ? new(output, null) : new(null, "journalReadFailed");
        }
        catch (Win32Exception ex) { return new(null, ex.NativeErrorCode == 2 ? "journalctlUnavailable" : "journalStartFailed"); }
        catch (InvalidDataException) { return new(null, "outputLimit"); }
        catch (IOException) { return new(null, "journalReadFailed"); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new(null, "journalTimedOut"); }
        finally
        {
            if (started && !process.HasExited)
            {
                try { process.Kill(); }
                catch (InvalidOperationException) { }
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    private static async Task<string> ReadBoundedAsync(StreamReader reader, int limit, CancellationToken token)
    {
        var buffer = new char[4096];
        var text = new StringBuilder();
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), token)) != 0)
        {
            if (count > limit - text.Length) throw new InvalidDataException("Journal output exceeds the read limit.");
            text.Append(buffer, 0, count);
        }
        return text.ToString();
    }

    internal sealed record FailureEvent(string Cursor, string Kind, string Source, string Identity,
        string? Application, string? Unit, int? Signal, DateTimeOffset At);
    internal sealed record FailureGroup(string Kind, string Source, string? Application, string? Unit,
        int? Signal, int Count, DateTimeOffset FirstUtc, DateTimeOffset LastUtc);
    internal sealed record JournalCoverage(string Scope, string Status, string? Reason, DateTimeOffset? OldestVisibleUtc,
        DateTimeOffset? NewestVisibleUtc, bool WindowOverlapsVisibleBounds, bool EventLimitReached, int CandidateRecords, int SkippedRecords);
    internal sealed record FailureSearch(string Status, DateTimeOffset StartUtc, DateTimeOffset EndUtc,
        int MatchedEvents, int MatchedGroups, bool Truncated, FailureGroup[] Groups, JournalCoverage[] Scopes, string CoreDumpHandler);
    private sealed record CommandResult(string? Output, string? Error);
    private sealed record ScopeResult(JournalCoverage Coverage, FailureEvent[] Events);
}
