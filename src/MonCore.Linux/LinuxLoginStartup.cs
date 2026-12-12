using System.Text;

namespace MonCore.Linux;

/// <summary>Manages LnxMon's per-user XDG login entry.</summary>
public sealed class LinuxLoginStartup(string path, string executable, string? assembly = null)
{
    private const string Marker = "X-LnxMon-Managed=true";

    public static LinuxLoginStartup Current(string entryAssembly)
    {
        var executable = LoginExecutable();
        var entry = Path.Combine(LoginConfigDirectory(), "autostart", "io.github.galenblakeman.LnxMon.desktop");
        return new LinuxLoginStartup(entry, executable, Path.GetFileName(executable) == "dotnet" ? entryAssembly : null);
    }

    private static string LoginConfigDirectory()
    {
        var home = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        return Path.IsPathFullyQualified(home ?? "") ? home! :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
    }

    private static string LoginExecutable()
    {
        var appImage = Environment.GetEnvironmentVariable("APPIMAGE");
        return Path.IsPathFullyQualified(appImage ?? "") && File.Exists(appImage)
            ? appImage! : Environment.ProcessPath ?? "";
    }

    public bool IsEnabled()
    {
        var lines = ReadEntry();
        return lines is not null && !lines.Contains("Hidden=true") &&
            !lines.Contains("X-GNOME-Autostart-enabled=false");
    }

    public void SetEnabled(bool enabled)
    {
        var existing = ReadEntry();
        if (!enabled)
        {
            if (existing is not null) File.Delete(path);
            return;
        }

        if (!CanLaunch(executable) || assembly is not null && !CanLaunch(assembly))
            throw new IOException("The current LnxMon launcher could not be found.");

        var command = QuoteExec(executable) + (assembly is null ? "" : $" {QuoteExec(assembly)}");
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".lnxmon-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, $"[Desktop Entry]\nType=Application\nName=LnxMon\nExec={command}\nTerminal=false\n{Marker}\n");
            File.Move(temporary, path, overwrite: existing is not null);
        }
        finally { File.Delete(temporary); }
    }

    private string[]? ReadEntry()
    {
        string[] lines;
        try { lines = File.ReadAllLines(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        if (!lines.Contains(Marker))
            throw new IOException("An existing login entry is managed outside LnxMon.");
        return lines;
    }

    private static bool CanLaunch(string file) => Path.IsPathFullyQualified(file) &&
        !file.Any(char.IsControl) && File.Exists(file);

    private static string QuoteExec(string value)
    {
        var quoted = new StringBuilder("\"");
        foreach (var character in value)
        {
            if (character == '\\') quoted.Append(@"\\\\");
            else if (character == '%') quoted.Append("%%");
            else
            {
                if (character is '"' or '$' or '`') quoted.Append(@"\\");
                quoted.Append(character);
            }
        }
        return quoted.Append('"').ToString();
    }
}
