namespace LnxMon.PerformanceTests;

internal static class VulkanWorker
{
    private static readonly Lazy<string> Executable = new(Extract);
    public static string Path => Executable.Value;

    private static string Extract()
    {
        if (!OperatingSystem.IsLinux()) return "";
        using var resource = typeof(VulkanWorker).Assembly.GetManifestResourceStream("LnxMon.VulkanWorker");
        if (resource is null)
            return System.IO.Path.Combine(AppContext.BaseDirectory, "lnxmon-vulkan-worker");

        var directory = Directory.CreateTempSubdirectory("lnxmon-vulkan-");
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
