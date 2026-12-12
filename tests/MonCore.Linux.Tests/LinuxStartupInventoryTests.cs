using MonCore.Linux;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

[TestFixture]
public sealed class LinuxStartupInventoryTests
{
    [Test]
    [NonParallelizable]
    [Platform(Include = "Linux")]
    public void StartupEnvironmentReadsOrderedAbsoluteConfigPathsAndSessionLists()
    {
        string[] names = ["XDG_CONFIG_HOME", "XDG_CONFIG_DIRS", "XDG_CURRENT_DESKTOP", "PATH"];
        var original = names.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", "/fixture/home");
            Environment.SetEnvironmentVariable("XDG_CONFIG_DIRS", "/fixture/first:relative::/fixture/second");
            Environment.SetEnvironmentVariable("XDG_CURRENT_DESKTOP", "GNOME::KDE");
            Environment.SetEnvironmentVariable("PATH", "/fixture/bin::/usr/bin");
            var configured = StartupEnvironment.Current();
            Assert.That(configured.ConfigDirectories, Is.EqualTo(new[] { "/fixture/home", "/fixture/first", "/fixture/second" }));
            Assert.That(configured.DesktopNames, Is.EqualTo(new[] { "GNOME", "KDE" }));
            Assert.That(configured.PathDirectories, Is.EqualTo(new[] { "/fixture/bin", "/usr/bin" }));

            foreach (var name in names) Environment.SetEnvironmentVariable(name, null);
            var fallback = StartupEnvironment.Current();
            var home = Environment.GetEnvironmentVariable("HOME") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Assert.That(fallback.ConfigDirectories,
                Is.EqualTo(new[] { Path.Combine(home, ".config"), "/etc/xdg" }.Where(Path.IsPathFullyQualified)));
            Assert.That(fallback.DesktopNames, Is.Empty);
            Assert.That(fallback.PathDirectories, Is.Empty);
        }
        finally
        {
            foreach (var (name, value) in original) Environment.SetEnvironmentVariable(name, value);
        }
    }

    [Test]
    [NonParallelizable]
    public void CurrentUsesAnExistingAppImageUnderTheXdgConfigHome()
    {
        var folder = Directory.CreateTempSubdirectory("lnxmon-login-current-");
        var previousConfig = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var previousImage = Environment.GetEnvironmentVariable("APPIMAGE");
        try
        {
            var image = Path.Combine(folder.FullName, "LnxMon Fixture.AppImage");
            File.WriteAllText(image, "");
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", folder.FullName);
            Environment.SetEnvironmentVariable("APPIMAGE", image);

            var startup = LinuxLoginStartup.Current(Path.Combine(folder.FullName, "unused.dll"));
            startup.SetEnabled(true);
            var entry = Path.Combine(folder.FullName, "autostart", "io.github.galenblakeman.LnxMon.desktop");
            Assert.That(File.ReadAllLines(entry), Does.Contain($"Exec=\"{image}\""));
            Assert.That(startup.IsEnabled(), Is.True);

            startup.SetEnabled(false);
            Assert.That(File.Exists(entry), Is.False);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", previousConfig);
            Environment.SetEnvironmentVariable("APPIMAGE", previousImage);
            folder.Delete(recursive: true);
        }
    }

    [Test]
    public void LoginStartupWritesAQuotedCommandAndPreservesUnmanagedEntries()
    {
        using var folder = new TempLoginDirectory(Directory.CreateTempSubdirectory("lnxmon-login-"));
        var entry = Path.Combine(folder.Directory.FullName, "autostart", "lnxmon.desktop");
        var launcher = Path.Combine(folder.Directory.FullName, "dotnet launcher");
        var assembly = Path.Combine(folder.Directory.FullName, "LnxMon 100%.dll");
        File.WriteAllText(launcher, "");
        File.WriteAllText(assembly, "");
        var startup = new LinuxLoginStartup(entry, launcher, assembly);
        Assert.That(startup.IsEnabled(), Is.False);

        startup.SetEnabled(true);
        Assert.That(startup.IsEnabled(), Is.True);
        Assert.That(File.ReadAllText(entry), Does.Contain($"Exec=\"{launcher}\" \"{assembly.Replace("%", "%%")}\""));
        startup.SetEnabled(false);
        Assert.That(File.Exists(entry), Is.False);

        const string unmanaged = "[Desktop Entry]\nName=External\n";
        File.WriteAllText(entry, unmanaged);
        Assert.Throws<IOException>(() => startup.SetEnabled(true));
        Assert.Throws<IOException>(() => startup.SetEnabled(false));
        Assert.That(File.ReadAllText(entry), Is.EqualTo(unmanaged));
    }

    private sealed class TempLoginDirectory(DirectoryInfo directory) : IDisposable
    {
        public DirectoryInfo Directory => directory;
        public void Dispose() => directory.Delete(recursive: true);
    }

    [Test]
    public void UserHiddenEntrySuppressesSystemEntryWithSameFileName()
    {
        using var files = new StartupFixture();
        files.Write("system", "agent.desktop", "[Desktop Entry]\nType=Application\nName=System Agent\nExec=agent\n");
        files.Write("user", "agent.desktop", "[Desktop Entry]\nType=Application\nName=Agent Override\nHidden=true\n");
        var inventory = LinuxStartupInventory.Scan(files.Environment());
        Assert.Multiple(() =>
        {
            Assert.That(inventory.Complete, Is.True);
            Assert.That(inventory.Entries, Has.Count.EqualTo(1));
            Assert.That(inventory.Entries[0].Name, Is.EqualTo("Agent Override"));
            Assert.That(inventory.Entries[0].State, Is.EqualTo(StartupState.Disabled));
            Assert.That(inventory.Entries[0].Scope, Is.EqualTo("User"));
        });
    }

    [Test]
    public void DesktopParserIgnoresOtherSectionsAndAllowsDbusActivationWithoutExec()
    {
        using var files = new StartupFixture();
        files.Write("system", "dbus.desktop",
            "# comment\n\n[Desktop Action Other]\nName=Ignored\nExec=ignored\n" +
            "[Desktop Entry]\nType=Application\nName= D-Bus fixture \nDBusActivatable=true\nmalformed\n");
        var entry = LinuxStartupInventory.Scan(files.Environment()).Entries.Single();
        Assert.That(entry.Name, Is.EqualTo("D-Bus fixture"));
        Assert.That(entry.Command, Is.Empty);
        Assert.That(entry.State, Is.EqualTo(StartupState.Enabled));
    }

    [Test]
    public void DesktopAndTryExecDetermineEffectiveState()
    {
        using var files = new StartupFixture();
        files.Write("system", "gnome.desktop", "[Desktop Entry]\nType=Application\nName=Gnome Agent\nExec=gnome-agent\nOnlyShowIn=GNOME;\nTryExec=/bin/sh\n");
        files.Write("system", "kde.desktop", "[Desktop Entry]\nType=Application\nName=KDE Agent\nExec=kde-agent\nOnlyShowIn=KDE;\n");
        files.Write("system", "missing.desktop", "[Desktop Entry]\nType=Application\nName=Missing Agent\nExec=missing-agent\nTryExec=/no/such/command\n");
        var inventory = LinuxStartupInventory.Scan(files.Environment());
        Assert.Multiple(() =>
        {
            Assert.That(inventory.Entries.Single(entry => entry.Name == "Gnome Agent").State, Is.EqualTo(StartupState.Enabled));
            Assert.That(inventory.Entries.Single(entry => entry.Name == "KDE Agent").State, Is.EqualTo(StartupState.Disabled));
            Assert.That(inventory.Entries.Single(entry => entry.Name == "Missing Agent").State, Is.EqualTo(StartupState.Disabled));
        });
    }

    [Test]
    public void UnreadableEntryRemainsVisibleAndPreventsLowerPriorityFallback()
    {
        using var files = new StartupFixture();
        files.Write("system", "agent.desktop", "[Desktop Entry]\nType=Application\nName=System Agent\nExec=agent\n");
        files.Write("user", "agent.desktop", new string('x', 64 * 1024 + 1));
        var inventory = LinuxStartupInventory.Scan(files.Environment());
        Assert.Multiple(() =>
        {
            Assert.That(inventory.Complete, Is.False);
            Assert.That(inventory.UnreadableFiles, Is.EqualTo(1));
            Assert.That(inventory.Entries, Has.Count.EqualTo(1));
            Assert.That(inventory.Entries[0].State, Is.EqualTo(StartupState.Unknown));
        });
    }

    private sealed class StartupFixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "lnxmon-startup-" + Guid.NewGuid().ToString("N"));

        public StartupEnvironment Environment() => new(
            [Path.Combine(_root, "user"), Path.Combine(_root, "system")], ["GNOME"], []);

        public void Write(string scope, string name, string content)
        {
            var directory = Path.Combine(_root, scope, "autostart");
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, name), content);
        }

        public void Dispose()
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }
}
