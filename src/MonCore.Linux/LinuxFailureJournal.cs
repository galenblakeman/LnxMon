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
    internal enum FailureKind { Crash, Freeze }

    public static Task<object> ListAsync(int days, string? filter, int limit, CancellationToken token) =>
        ListAsync(days, filter, limit, token, null, null);

    internal static async Task<object> ListAsync(int days, string? filter, int limit, CancellationToken token,
        Func<string, string[], CancellationToken, Task<CommandResult>>? read, Func<string>? readCoreDumpHandler)
    {
        ValidateListRange(days, limit);
        var now = DateTimeOffset.UtcNow;
        return Project(await ReadAsync(now.AddDays(-days), now, filter, null, limit, token, read, readCoreDumpHandler),
            includeNames: true);
    }

    private static void ValidateListRange(int days, int limit)
    {
        if (days is < 1 or > 90 || limit is < 1 or > 100)
            throw new ArgumentException("Specify 1–90 days and 1–100 failure groups.");
    }

    internal static async Task<FailureSearch> DiagnoseAsync(string symptom, DateTimeOffset? time, string? application,
        CancellationToken token, Func<string, string[], CancellationToken, Task<CommandResult>>? read = null,
        Func<string>? readCoreDumpHandler = null)
    {
        var (start, end) = DiagnosisWindow(time, DateTimeOffset.UtcNow);
        return await ReadAsync(start, end, application, symptom == "crash" ? FailureKind.Crash : FailureKind.Freeze,
            20, token, read, readCoreDumpHandler);
    }

    private static (DateTimeOffset Start, DateTimeOffset End) DiagnosisWindow(DateTimeOffset? time, DateTimeOffset now)
    {
        if (time is not { } center) return (now.AddDays(-30), now);
        if (center < now.AddDays(-90) || center > now.AddSeconds(15))
            throw new ArgumentException("Diagnosis timestamp must be within the past 90 days.");
        return (center.AddSeconds(-15), center.AddSeconds(15));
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

    internal static async Task<FailureSearch> ReadAsync(DateTimeOffset start, DateTimeOffset end, string? filter,
        FailureKind? kind, int limit, CancellationToken token,
        Func<string, string[], CancellationToken, Task<CommandResult>>? read = null,
        Func<string>? readCoreDumpHandler = null)
    {
        var scopes = await Task.WhenAll(ReadScopeAsync("system", start, end, kind, token, read),
            ReadScopeAsync("user", start, end, kind, token, read));
        return SummarizeSearch(start, end, filter, kind, limit, scopes, (readCoreDumpHandler ?? ReadCoreDumpHandler)());
    }

    private static FailureSearch SummarizeSearch(DateTimeOffset start, DateTimeOffset end, string? filter,
        FailureKind? kind, int limit, ScopeResult[] scopes, string handler)
    {
        var events = scopes.SelectMany(scope => scope.Events).DistinctBy(entry => entry.Cursor).ToArray();
        var groups = Group(events, filter);
        var coverage = scopes.Select(scope => scope.Coverage).ToArray();
        var status = SearchStatus(groups.Length, coverage, kind, handler, events.Length);
        return new(status, start, end, groups.Sum(group => group.Count), groups.Length,
            groups.Length > limit || coverage.Any(scope => scope.EventLimitReached),
            groups.Take(limit).ToArray(), coverage, handler);
    }

    private static string SearchStatus(int groups, JournalCoverage[] coverage, FailureKind? kind, string handler, int events)
    {
        if (groups > 0) return "ok";
        var visible = coverage.Any(scope => scope.Status != "unavailable" && scope.WindowOverlapsVisibleBounds);
        var canObserve = kind != FailureKind.Crash || handler != "other" || events > 0;
        return visible && canObserve ? "notObserved" : "unavailable";
    }

    internal static async Task<ScopeResult> ReadScopeAsync(string scope, DateTimeOffset start,
        DateTimeOffset end, FailureKind? kind, CancellationToken token,
        Func<string, string[], CancellationToken, Task<CommandResult>>? read = null)
    {
        read ??= RunAsync;
        var results = await Task.WhenAll(
            read(scope, ScanArguments(start, end, kind), token),
            read(scope, ["--list-boots"], token));
        return SummarizeScope(scope, start, end, results[0], results[1]);
    }

    private static string[] ScanArguments(DateTimeOffset start, DateTimeOffset end, FailureKind? kind)
    {
        const string format = "yyyy-MM-dd HH:mm:ss.ffffff 'UTC'";
        var matches = kind switch
        {
            FailureKind.Crash => new[] { $"MESSAGE_ID={CoredumpId}" },
            FailureKind.Freeze => new[] { $"MESSAGE_ID={UnitFailureId}", "UNIT_RESULT=watchdog" },
            _ => new[] { $"MESSAGE_ID={CoredumpId}", "+", $"MESSAGE_ID={UnitFailureId}", "UNIT_RESULT=watchdog" }
        };
        // Coredump processing can write the journal record after the process failed.
        var journalEnd = kind == FailureKind.Freeze ? end : end.AddMinutes(5);
        return ["--output=json", $"--output-fields={OutputFields}", $"--lines={EventLimit + 1}",
            $"--since={start.ToString(format, CultureInfo.InvariantCulture)}",
            $"--until={journalEnd.ToString(format, CultureInfo.InvariantCulture)}", .. matches];
    }

    private static ScopeResult SummarizeScope(string scope, DateTimeOffset start, DateTimeOffset end,
        CommandResult scan, CommandResult boots)
    {
        var (oldest, newest) = VisibleBounds(boots.Output);
        var lines = scan.Output?.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        var limited = lines.Length > EventLimit;
        var parsed = lines.TakeLast(EventLimit).Select(Parse).OfType<FailureEvent>().ToArray();
        var events = parsed.Where(entry => entry.At >= start && entry.At <= end).ToArray();
        var candidates = Math.Min(lines.Length, EventLimit);
        var skipped = candidates - parsed.Length;
        var overlaps = events.Length > 0 || (oldest <= end && newest >= start);
        var reason = scan.Error ?? boots.Error ?? RetentionReason(oldest, newest, start, end);
        var status = ScopeStatus(scan.Output, oldest, candidates, reason, limited, skipped);
        return new(new(scope, status, reason, oldest, newest, overlaps, limited, candidates, skipped), events);
    }

    private static string? RetentionReason(DateTimeOffset? oldest, DateTimeOffset? newest,
        DateTimeOffset start, DateTimeOffset end)
    {
        if (oldest is null) return "noVisibleJournalBounds";
        if (oldest > end) return "retentionStartsAfterWindow";
        if (newest < start) return "visibleJournalEndsBeforeWindow";
        return oldest > start ? "retentionStartsWithinWindow" : null;
    }

    private static string ScopeStatus(string? output, DateTimeOffset? oldest, int candidates, string? reason,
        bool limited, int skipped)
    {
        if (output is null || (oldest is null && candidates == 0)) return "unavailable";
        return reason is not null || limited || skipped > 0 ? "partial" : "visible";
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
            return Field(row, "MESSAGE_ID") switch
            {
                CoredumpId when IsCoredumpReporter(row, reporter) => ParseCrash(row, cursor, timestamp.Value),
                UnitFailureId when IsWatchdogReporter(row, reporter) => ParseWatchdog(row, cursor, timestamp.Value),
                _ => null
            };
        }
        catch (JsonException) { return null; }
    }

    private static bool IsCoredumpReporter(JsonElement row, string? reporter) =>
        reporter == "systemd-coredump" ||
        Field(row, "_SYSTEMD_UNIT") is { } unit && unit.StartsWith("systemd-coredump@", StringComparison.Ordinal) &&
        unit.EndsWith(".service", StringComparison.Ordinal);

    private static bool IsWatchdogReporter(JsonElement row, string? reporter) =>
        Field(row, "UNIT_RESULT") == "watchdog" && (reporter == "systemd" || Field(row, "_PID") == "1");

    private static FailureEvent? ParseCrash(JsonElement row, string cursor, DateTimeOffset timestamp)
    {
        var executable = Field(row, "COREDUMP_EXE");
        var name = Path.GetFileName(executable ?? Field(row, "COREDUMP_COMM"));
        var unit = Field(row, "COREDUMP_USER_UNIT") ?? Field(row, "COREDUMP_UNIT");
        if (!int.TryParse(Field(row, "COREDUMP_SIGNAL"), NumberStyles.None, CultureInfo.InvariantCulture,
            out var signal) || signal is < 1 or > 64) return null;
        var crashTime = CrashTimestamp(timestamp, Timestamp(Field(row, "COREDUMP_TIMESTAMP")));
        return new(cursor, "crash", "systemdCoredump", executable ?? name ?? unit ?? "", name, unit, signal, crashTime);
    }

    private static DateTimeOffset CrashTimestamp(DateTimeOffset timestamp, DateTimeOffset? crashTime)
    {
        // Preserve journal time if dump metadata is absent or implausible.
        if (crashTime is not { } observed) return timestamp;
        var delay = timestamp - observed;
        return delay >= -TimeSpan.FromSeconds(1) && delay <= TimeSpan.FromMinutes(5) ? observed : timestamp;
    }

    private static FailureEvent? ParseWatchdog(JsonElement row, string cursor, DateTimeOffset timestamp)
    {
        var userUnit = Field(row, "USER_UNIT");
        var service = userUnit ?? Field(row, "UNIT");
        if (service is null || !service.EndsWith(".service", StringComparison.Ordinal)) return null;
        return new(cursor, "freeze", "systemdWatchdog", (userUnit is null ? "system:" : "user:") + service,
            null, service, null, timestamp);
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

    private static Task<CommandResult> RunAsync(string scope, string[] arguments, CancellationToken token)
    {
        var startInfo = new ProcessStartInfo(File.Exists("/usr/bin/journalctl") ? "/usr/bin/journalctl" : "/bin/journalctl")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "--" + scope, "--no-pager", "--utc" }
        };
        startInfo.Environment["LC_ALL"] = "C";
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        return ReadCommandAsync(startInfo, TimeSpan.FromSeconds(5), token);
    }

    internal static async Task<CommandResult> ReadCommandAsync(ProcessStartInfo startInfo, TimeSpan limit,
        CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(limit);
        using var process = new Process { StartInfo = startInfo };
        var started = false;
        try
        {
            process.Start();
            started = true;
            var streams = await Task.WhenAll(
                ReadBoundedAsync(process.StandardError, 32_768, timeout.Token),
                ReadBoundedAsync(process.StandardOutput, 4_000_000, timeout.Token));
            await process.WaitForExitAsync(timeout.Token);
            return CommandOutcome(process.ExitCode, streams[1], streams[0]);
        }
        catch (Win32Exception ex) { return new(null, ex.NativeErrorCode == 2 ? "journalctlUnavailable" : "journalStartFailed"); }
        catch (InvalidDataException) { return new(null, "outputLimit"); }
        catch (IOException) { return new(null, "journalReadFailed"); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new(null, "journalTimedOut"); }
        finally
        {
            if (started) await StopCommandAsync(process);
        }
    }

    private static async Task StopCommandAsync(Process process)
    {
        if (process.HasExited) return;
        try { process.Kill(); }
        catch (InvalidOperationException) { }
        await process.WaitForExitAsync(CancellationToken.None);
    }

    internal static CommandResult CommandOutcome(int exitCode, string output, string error)
    {
        if (AccessRestricted(error)) return new(exitCode == 0 ? output : null, "accessRestricted");
        if (error.Contains("No journal files", StringComparison.OrdinalIgnoreCase)) return new(null, "noJournalFiles");
        return exitCode == 0 ? new(output, null) : new(null, "journalReadFailed");
    }

    private static bool AccessRestricted(string error) =>
        error.Contains("permission", StringComparison.OrdinalIgnoreCase) ||
        error.Contains("insufficient", StringComparison.OrdinalIgnoreCase) ||
        error.Contains("not seeing messages from other users", StringComparison.OrdinalIgnoreCase);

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
    internal sealed record CommandResult(string? Output, string? Error);
    internal sealed record ScopeResult(JournalCoverage Coverage, FailureEvent[] Events);
}
