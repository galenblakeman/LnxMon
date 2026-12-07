namespace MonCore.Linux;

internal sealed class LinuxDiskCapacity(string procRoot, string sysRoot)
{
    private (string? Primary, string? Secondary) _devices;
    private long _nextRead;
    private (VolumeCapacity? Primary, VolumeCapacity? Secondary) _last;

    public (VolumeCapacity? Primary, VolumeCapacity? Secondary) Read(string? primary, string? secondary)
    {
        var devices = (primary, secondary);
        var now = Environment.TickCount64;
        if (now < _nextRead && devices == _devices) return _last;
        _devices = devices;
        _nextRead = now + 15_000;
        if (primary is null && secondary is null) return _last = default;
        try
        {
            var mounts = File.ReadLines(Path.Combine(procRoot, "self", "mountinfo")).Select(ParseMount)
                .OfType<Mount>().OrderBy(mount => mount.Path.Length).ThenBy(mount => mount.Path, StringComparer.Ordinal)
                .ToArray();
            return _last = (ReadVolume(primary, mounts), ReadVolume(secondary, mounts));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return _last = default;
        }
    }

    private VolumeCapacity? ReadVolume(string? device, IEnumerable<Mount> mounts)
    {
        if (device is null) return null;
        foreach (var mount in mounts)
        {
            try
            {
                var target = new DirectoryInfo(Path.Combine(sysRoot, "dev", "block", mount.DeviceNumber))
                    .ResolveLinkTarget(returnFinalTarget: true);
                if (target is null) continue;
                var partition = File.Exists(Path.Combine(target.FullName, "partition"));
                if (target.Name != device && (!partition || Path.GetFileName(Path.GetDirectoryName(target.FullName)) != device))
                    continue;
                var volume = new DriveInfo(mount.Path);
                if (volume.TotalSize > 0)
                    return new VolumeCapacity((ulong)volume.TotalSize, (ulong)Math.Max(0, volume.AvailableFreeSpace));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return null;
    }

    internal static Mount? ParseMount(string line)
    {
        var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 7 || fields[3] != "/" || !fields[4].StartsWith('/')) return null;
        var numbers = fields[2].Split(':');
        if (numbers.Length != 2 || !uint.TryParse(numbers[0], out _) || !uint.TryParse(numbers[1], out _))
            return null;
        var path = fields[4].Replace("\\040", " ").Replace("\\011", "\t").Replace("\\012", "\n").Replace("\\134", "\\");
        return new Mount(fields[2], path);
    }

    internal sealed record Mount(string DeviceNumber, string Path);
    internal sealed record VolumeCapacity(ulong Total, ulong Available);
}
