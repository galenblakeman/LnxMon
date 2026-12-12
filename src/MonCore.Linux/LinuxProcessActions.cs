using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using MonCore.Monitoring;

namespace MonCore.Linux;

public static class LinuxProcessActions
{
    public static string? Terminate(ProcessLifetimeIdentity identity)
    {
        if (!CanTerminate(identity))
            return "This process cannot be ended.";

        try
        {
            return TerminateVerifiedProcess(identity);
        }
        catch (EntryPointNotFoundException)
        {
            return "This Linux system does not provide process descriptors.";
        }
    }

    private static bool CanTerminate(ProcessLifetimeIdentity identity) =>
        OperatingSystem.IsLinux() && identity.Domain == ProcessLifetimeDomain.UnixMicroseconds &&
        identity.ProcessId > 1 && identity.ProcessId != Environment.ProcessId;

    private static string? TerminateVerifiedProcess(ProcessLifetimeIdentity identity)
    {
        var fd = OpenPidFd(identity.ProcessId, 0);
        if (fd < 0) return LastError();
        using var handle = new SafeFileHandle((nint)fd, ownsHandle: true);
        // The descriptor stays tied to the original process even if Linux later reuses its PID.
        if (LinuxProcReader.ReadStartMicroseconds("/proc", identity.ProcessId, LinuxFrameSource.ReadClockTicksPerSecond()) != identity.StartToken)
            return "The selected process has exited or changed.";
        const int sigterm = 15;
        return SendSignal(handle, sigterm, nint.Zero, 0) == 0 ? null : LastError();
    }

    private static bool HasPidFdSyscallNumbers =>
        RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;

    private static int OpenPidFd(int pid, uint flags)
    {
        try { return LibcOpenPidFd(pid, flags); }
        catch (EntryPointNotFoundException) when (HasPidFdSyscallNumbers)
        {
            return (int)SyscallOpenPidFd(434, pid, flags);
        }
    }

    private static int SendSignal(SafeFileHandle descriptor, int signal, nint info, uint flags)
    {
        try { return LibcSendSignal(descriptor, signal, info, flags); }
        catch (EntryPointNotFoundException) when (HasPidFdSyscallNumbers)
        {
            return (int)SyscallSendSignal(424, descriptor, signal, info, flags);
        }
    }

    private static string LastError() => new Win32Exception(Marshal.GetLastPInvokeError()).Message;

    [DllImport("libc", EntryPoint = "pidfd_open", SetLastError = true)]
    private static extern int LibcOpenPidFd(int pid, uint flags);

    [DllImport("libc", EntryPoint = "pidfd_send_signal", SetLastError = true)]
    private static extern int LibcSendSignal(SafeFileHandle descriptor, int signal, nint info, uint flags);

    // Older glibc versions may lack wrappers even when the kernel supports these syscalls.
    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern nint SyscallOpenPidFd(nint number, int pid, uint flags);

    [DllImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static extern nint SyscallSendSignal(nint number, SafeFileHandle descriptor, int signal, nint info, uint flags);
}
