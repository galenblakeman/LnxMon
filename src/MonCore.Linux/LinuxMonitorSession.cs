using MonCore.Monitoring;

namespace MonCore.Linux;

public static class LinuxMonitorSession
{
    public static MonitorSession Create(Func<LinuxMonitoringOptions> monitoring, Func<SamplingOptions> sampling,
        Action<Action> dispatch, Action<LinuxFrameSource>? sourceCreated = null, bool retainUsageHistory = false) =>
        new(() =>
        {
            var source = new LinuxFrameSource(monitoring);
            sourceCreated?.Invoke(source);
            return source;
        }, sampling, dispatch, identityPolicy: ProcessIdentityPolicy.ExactPaths,
            retainUsageHistory: retainUsageHistory, retainConnectionProcessSamples: false);
}
