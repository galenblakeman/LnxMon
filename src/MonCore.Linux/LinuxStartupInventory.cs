namespace MonCore.Linux;

public enum StartupState { Enabled, Disabled, Unknown }

public sealed record StartupEntry(string FileName, string Name, string Command, string Path,
    string Scope, StartupState State, string Reason);

public sealed record StartupInventoryResult(IReadOnlyList<StartupEntry> Entries, bool Complete, int UnreadableFiles);

public sealed record StartupEnvironment(IReadOnlyList<string> ConfigDirectories,
    IReadOnlyList<string> DesktopNames, IReadOnlyList<string> PathDirectories)
{
    public static StartupEnvironment Current() => new(
        ReadConfigDirectories(), ReadEnvironmentList("XDG_CURRENT_DESKTOP"), ReadEnvironmentList("PATH"));

    private static string[] ReadConfigDirectories()
    {
        var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrEmpty(configHome)) configHome = DefaultConfigHome();
        var configDirs = Environment.GetEnvironmentVariable("XDG_CONFIG_DIRS");
        if (string.IsNullOrEmpty(configDirs)) configDirs = "/etc/xdg";
        return new[] { configHome }.Concat(configDirs.Split(':')).Where(Path.IsPathFullyQualified).ToArray();
    }

    private static string DefaultConfigHome()
    {
        var home = Environment.GetEnvironmentVariable("HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".config");
    }

    private static string[] ReadEnvironmentList(string name) =>
        (Environment.GetEnvironmentVariable(name) ?? "").Split(':', StringSplitOptions.RemoveEmptyEntries);

}

/// <summary>Read-only XDG desktop autostart inventory for the current user and session.</summary>
public static class LinuxStartupInventory
{
    private const int MaximumEntries = 4096;
    private const long MaximumFileBytes = 64 * 1024;

    public static StartupInventoryResult Scan(StartupEnvironment environment)
    {
        var entries = new List<StartupEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var unreadable = 0;
        var complete = true;
        for (var directoryIndex = 0; directoryIndex < environment.ConfigDirectories.Count; directoryIndex++)
        {
            var root = environment.ConfigDirectories[directoryIndex];
            if (!Path.IsPathFullyQualified(root)) continue;
            var directory = Path.Combine(root, "autostart");
            IEnumerable<string> files;
            try { files = Directory.GetFiles(directory, "*.desktop"); }
            catch (DirectoryNotFoundException) { continue; }
            catch (IOException) { complete = false; continue; }
            catch (UnauthorizedAccessException) { complete = false; continue; }
            foreach (var path in files.Order(StringComparer.Ordinal))
            {
                var fileName = Path.GetFileName(path);
                if (!seen.Add(fileName)) continue;
                if (entries.Count >= MaximumEntries) { complete = false; break; }
                var scope = directoryIndex == 0 ? "User" : "System";
                try
                {
                    if (new FileInfo(path).Length > MaximumFileBytes) throw new InvalidDataException("Desktop entry exceeds scan limit.");
                    entries.Add(Parse(fileName, path, scope, File.ReadAllLines(path), environment));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    unreadable++;
                    complete = false;
                    entries.Add(new StartupEntry(fileName, fileName, "", path, scope, StartupState.Unknown, "Entry unreadable"));
                }
            }
            if (entries.Count >= MaximumEntries) break;
        }
        return new StartupInventoryResult(entries.OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase).ToArray(),
            complete, unreadable);
    }

    private static StartupEntry Parse(string fileName, string path, string scope, string[] lines,
        StartupEnvironment environment)
    {
        var values = ReadDesktopEntryFields(lines);
        string Get(string key) => values.GetValueOrDefault(key, "");
        var name = Get("Name");
        if (name.Length == 0) name = fileName;
        var command = Get("Exec");
        var state = StartupState.Enabled;
        var reason = "Enabled for this desktop";
        if (values.Count == 0 || Get("Type") != "Application") (state, reason) = (StartupState.Unknown, "Invalid application entry");
        else if (Get("Hidden").Equals("true", StringComparison.OrdinalIgnoreCase)) (state, reason) = (StartupState.Disabled, "Hidden by this entry");
        else if (Get("OnlyShowIn").Length > 0 && !DesktopMatches(Get("OnlyShowIn"), environment.DesktopNames))
            (state, reason) = (StartupState.Disabled, "Different desktop session");
        else if (Get("NotShowIn").Length > 0 && DesktopMatches(Get("NotShowIn"), environment.DesktopNames))
            (state, reason) = (StartupState.Disabled, "Excluded from this desktop");
        else if (Get("TryExec").Length > 0 && !ExecutableExists(Get("TryExec"), environment.PathDirectories))
            (state, reason) = (StartupState.Disabled, "TryExec unavailable");
        else if (command.Length == 0 && !Get("DBusActivatable").Equals("true", StringComparison.OrdinalIgnoreCase))
            (state, reason) = (StartupState.Unknown, "No launch command");
        return new StartupEntry(fileName, name, command, path, scope, state, reason);
    }

    private static Dictionary<string, string> ReadDesktopEntryFields(string[] lines)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var inDesktopEntry = false;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.StartsWith('#') || line.Length == 0) continue;
            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                inDesktopEntry = line == "[Desktop Entry]";
                continue;
            }
            if (!inDesktopEntry) continue;
            var separator = line.IndexOf('=');
            if (separator > 0) values[line[..separator].Trim()] = line[(separator + 1)..].Trim();
        }
        return values;
    }

    private static bool DesktopMatches(string value, IReadOnlyList<string> desktops) =>
        value.Split(';', StringSplitOptions.RemoveEmptyEntries).Any(desktop => desktops.Contains(desktop, StringComparer.Ordinal));

    private static bool ExecutableExists(string name, IReadOnlyList<string> pathDirectories)
    {
        if (Path.IsPathFullyQualified(name)) return File.Exists(name) && IsExecutable(name);
        if (name.Contains('/')) return false;
        return pathDirectories.Where(Path.IsPathFullyQualified).Any(directory =>
        {
            var path = Path.Combine(directory, name);
            return File.Exists(path) && IsExecutable(path);
        });
    }

    private static bool IsExecutable(string path)
    {
        try { return !OperatingSystem.IsLinux() || (File.GetUnixFileMode(path) &
            (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
