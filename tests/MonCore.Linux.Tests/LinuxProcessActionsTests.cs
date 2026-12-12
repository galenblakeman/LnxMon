using System.Diagnostics;
using MonCore.Linux;
using MonCore.Monitoring;
using NUnit.Framework;

namespace MonCore.Linux.Tests;

[Platform(Include = "Linux")]
public sealed class LinuxProcessActionsTests
{
    [Test]
    public void RejectsInitSelfAndForeignIdentities()
    {
        const string expected = "This process cannot be ended.";
        Assert.That(LinuxProcessActions.Terminate(new(1, 1, ProcessLifetimeDomain.UnixMicroseconds)), Is.EqualTo(expected));
        Assert.That(LinuxProcessActions.Terminate(new(Environment.ProcessId, 1, ProcessLifetimeDomain.UnixMicroseconds)), Is.EqualTo(expected));
        Assert.That(LinuxProcessActions.Terminate(new(2, 1, ProcessLifetimeDomain.WindowsFileTime)), Is.EqualTo(expected));
    }

    [Test]
    public async Task OnlySignalsAChildWithTheMatchingStartToken()
    {
        using var child = Process.Start(new ProcessStartInfo("/bin/sleep", "30") { UseShellExecute = false })!;
        try
        {
            var token = LinuxProcReader.ReadStartMicroseconds("/proc", child.Id, LinuxFrameSource.ReadClockTicksPerSecond());
            Assert.That(token, Is.Not.Null);
            var mismatch = new ProcessLifetimeIdentity(child.Id, token!.Value + 1, ProcessLifetimeDomain.UnixMicroseconds);
            var result = LinuxProcessActions.Terminate(mismatch);
            if (result == "This Linux system does not provide process descriptors.")
                Assert.Ignore(result);
            Assert.That(result, Is.EqualTo("The selected process has exited or changed."));
            Assert.That(child.HasExited, Is.False);

            var matching = new ProcessLifetimeIdentity(child.Id, token.Value, ProcessLifetimeDomain.UnixMicroseconds);
            Assert.That(LinuxProcessActions.Terminate(matching), Is.Null);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await child.WaitForExitAsync(timeout.Token);
            Assert.That(LinuxProcessActions.Terminate(matching), Is.Not.Null);
        }
        finally
        {
            if (!child.HasExited) child.Kill();
            await child.WaitForExitAsync();
        }
    }
}
