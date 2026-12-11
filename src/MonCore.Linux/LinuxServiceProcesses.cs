using MonCore.Monitoring;

namespace MonCore.Linux;

public enum LinuxServiceStatus { All, Running, NotRunning, Failed }

public static class LinuxServiceProcesses
{
    public static bool MatchesStatus(LinuxService service, LinuxServiceStatus status) => status switch
    {
        LinuxServiceStatus.Running => service.Sub == "running",
        LinuxServiceStatus.NotRunning => service.Active != "unknown" && service.Sub != "running",
        LinuxServiceStatus.Failed => service.Active == "failed",
        _ => true
    };

    public static ProcessUsage IncludeWorkers(ProcessUsage host, IReadOnlyList<ProcessUsage> observed)
    {
        var cpu = observed.Select(process => process.ObservedCpuPercent).Where(value => value.HasValue).ToArray();
        var memory = observed.Where(process => process.WorkingSetBytes.HasValue).ToArray();
        var io = observed.Select(process => process.IoBytesPerSecond).Where(value => value.HasValue).ToArray();
        return host with
        {
            CpuAvailable = cpu.Length > 0,
            CpuPercent = cpu.Sum() ?? 0,
            WorkingSetBytes = memory.Length == 0 ? null : memory.Aggregate(0UL,
                (total, process) => total + process.WorkingSetBytes.GetValueOrDefault()),
            IoBytesPerSecond = io.Length == 0 ? null : io.Sum()
        };
    }

    public static List<ProcessUsage> FindWorkers(ProcessUsage host, ILookup<int, ProcessUsage> workers, IReadOnlySet<int> hostPids)
    {
        var observed = new List<ProcessUsage> { host };
        var visited = new HashSet<int> { host.ProcessId };
        for (var index = 0; index < observed.Count; index++)
        {
            var parent = observed[index];
            observed.AddRange(workers[parent.ProcessId].Where(child => child.CreationTicks >= parent.CreationTicks &&
                !hostPids.Contains(child.ProcessId) && visited.Add(child.ProcessId)));
        }
        return observed;
    }
}
