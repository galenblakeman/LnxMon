using MonCore.Linux;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

[TestFixture]
public sealed class LinuxStartupInventoryTests
{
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
