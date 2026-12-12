namespace MonCore.Linux;

public static class DesktopApplications
{
    private static readonly Lazy<HashSet<string>> Executables = new(ReadExecutables);

    private static readonly HashSet<string> IgnoredCommands = new(StringComparer.Ordinal)
    {
        "", "env", "/usr/bin/env", "flatpak", "/usr/bin/flatpak"
    };

    public static bool Contains(string executable) => executable.Length > 0 &&
        (Executables.Value.Contains(executable) || Executables.Value.Contains(Path.GetFileName(executable)));

    private static HashSet<string> ReadExecutables()
    {
        var home = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
        if (string.IsNullOrEmpty(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        var data = Environment.GetEnvironmentVariable("XDG_DATA_DIRS");
        if (string.IsNullOrEmpty(data)) data = "/usr/local/share:/usr/share";
        return ReadExecutables(data.Split(':', StringSplitOptions.RemoveEmptyEntries).Prepend(home));
    }

    internal static HashSet<string> ReadExecutables(IEnumerable<string> roots)
    {
        var executables = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in roots)
        {
            if (!Path.IsPathFullyQualified(root)) continue;
            var directory = Path.Combine(root, "applications");
            try
            {
                if (!Directory.Exists(directory)) continue;
                foreach (var path in Directory.EnumerateFiles(directory, "*.desktop", SearchOption.TopDirectoryOnly))
                {
                    if (!seen.Add(Path.GetFileName(path))) continue;
                    try { AddExecutable(path, executables); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return executables;
    }

    private static void AddExecutable(string file, HashSet<string> executables)
    {
        var executable = ReadExecutable(File.ReadLines(file));
        if (executable is null) return;
        executables.Add(executable);
        if (Path.IsPathFullyQualified(executable))
            AddResolvedExecutable(executable, executables);
    }

    private static string? ReadExecutable(IEnumerable<string> lines)
    {
        var entry = lines.SkipWhile(line => line.Trim() != "[Desktop Entry]").Skip(1)
            .TakeWhile(line => !line.TrimStart().StartsWith('[')).ToArray();
        if (entry.Contains("Hidden=true", StringComparer.OrdinalIgnoreCase) ||
            !entry.Contains("Type=Application", StringComparer.OrdinalIgnoreCase)) return null;
        var command = entry.FirstOrDefault(line => line.StartsWith("TryExec=", StringComparison.Ordinal)) ??
            entry.FirstOrDefault(line => line.StartsWith("Exec=", StringComparison.Ordinal));
        if (command is null) return null;
        var value = command[(command.IndexOf('=') + 1)..].Trim();
        if (value.Length == 0) return null;
        var executable = value[0] == '"' ? value[1..].Split('"', 2)[0] : value.Split([' ', '\t'], 2)[0];
        return IgnoredCommands.Contains(executable) ? null : executable;
    }

    private static void AddResolvedExecutable(string executable, HashSet<string> executables)
    {
        try
        {
            if (File.ResolveLinkTarget(executable, returnFinalTarget: true) is { } resolved)
                executables.Add(resolved.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }
}
