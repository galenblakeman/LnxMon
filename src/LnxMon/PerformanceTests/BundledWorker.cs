namespace LnxMon.PerformanceTests;

internal static class BundledWorker
{
    public static readonly Lazy<string> Vulkan = new(() => Extract("VulkanWorker", "lnxmon-vulkan-worker"));
    public static readonly Lazy<string> Disk = new(() => Extract("DiskWorker", "lnxmon-disk-worker"));

    private static string Extract(string resourceName, string executable)
    {
        if (!OperatingSystem.IsLinux()) return "";
        using var resource = typeof(BundledWorker).Assembly.GetManifestResourceStream($"LnxMon.{resourceName}");
        if (resource is null)
            return System.IO.Path.Combine(AppContext.BaseDirectory, executable);

        var directory = Directory.CreateTempSubdirectory($"{executable}-");
        void Clean()
        {
            try { directory.Delete(recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }

        var path = System.IO.Path.Combine(directory.FullName, "worker");
        try
        {
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                resource.CopyTo(file);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Clean();
            return path;
        }
        catch
        {
            Clean();
            throw;
        }
    }
}
