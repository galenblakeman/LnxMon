using MonCore.Linux;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

public sealed class DesktopApplicationsTests
{
    [Test]
    public void CatalogRespectsOverridesAndFiltersDesktopEntries()
    {
        var root = Directory.CreateTempSubdirectory("lnxmon-apps-");
        try
        {
            var user = root.CreateSubdirectory("user");
            var system = root.CreateSubdirectory("system");
            var userApps = user.CreateSubdirectory("applications");
            var systemApps = system.CreateSubdirectory("applications");
            WriteEntry(userApps, "masked", "Type=Application\nHidden=true\nExec=masked-user");
            WriteEntry(systemApps, "masked", "Type=Application\nExec=masked-system");
            WriteEntry(systemApps, "ordinary", "Type=application\nExec=ordinary --option");
            WriteEntry(systemApps, "preferred", "Type=Application\nExec=fallback\nTryExec=preferred");
            WriteEntry(systemApps, "wrapper", "Type=Application\nExec=/usr/bin/env wrapper");
            WriteEntry(systemApps, "flatpak", "Type=Application\nExec=flatpak run example");
            WriteEntry(systemApps, "link", "Type=Link\nExec=link");
            WriteEntry(systemApps, "other-group", "Type=Application\n[Other]\nExec=other-group");
            WriteEntry(systemApps, "empty", "Type=Application\nExec=  ");

            var catalog = DesktopApplications.ReadExecutables([user.FullName, system.FullName]);
            Assert.That(catalog, Is.EquivalentTo(new[] { "ordinary", "preferred" }));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Test]
    public void CatalogIncludesBothQuotedSymlinkAndFinalTarget()
    {
        var root = Directory.CreateTempSubdirectory("lnxmon-app-links-");
        try
        {
            var applications = root.CreateSubdirectory("applications");
            var target = Path.Combine(root.FullName, "target");
            File.WriteAllText(target, "");
            var alias = Path.Combine(root.FullName, "alias with spaces");
            File.CreateSymbolicLink(alias, target);
            WriteEntry(applications, "quoted", $"Type=Application\nExec=\"{alias}\" --arg");

            var catalog = DesktopApplications.ReadExecutables([root.FullName]);
            Assert.That(catalog, Is.EquivalentTo(new[] { alias, target }));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static void WriteEntry(DirectoryInfo directory, string id, string body) =>
        File.WriteAllText(Path.Combine(directory.FullName, $"{id}.desktop"), "[Desktop Entry]\n" + body);
}
