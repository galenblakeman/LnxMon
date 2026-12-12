using MonCore.Monitoring;

namespace LnxMon;

internal sealed record AutomaticCaptureOption(CaptureMetric Metric, bool Enabled, double Threshold, int Seconds, string Target = "")
{
    internal CaptureRuleSetting Setting => new(Metric, Enabled, Threshold, Seconds) { Target = Target };
    internal double Minimum => Setting.IsNetwork ? 0.1 : 1;
    internal double Maximum => CaptureRuleSetting.MaximumThreshold(Metric);
    internal bool IsValid => IsValidThreshold() && Seconds is >= 1 and <= 300 && IsValidTarget();

    private bool IsValidThreshold() =>
        double.IsFinite(Threshold) && Threshold >= Minimum && Threshold <= Maximum;

    private bool IsValidTarget()
    {
        if (!Setting.IsTargeted) return true;
        if (Target is not { Length: > 0 and <= 512 }) return false;
        return Setting.IsService ? Target.EndsWith(".service", StringComparison.Ordinal) : Path.IsPathFullyQualified(Target);
    }
}

internal sealed record CaptureReportOptions(bool Enabled, int Cooldown = 300, string? Folder = null, bool Notify = false)
{
    internal static string DefaultFolder => MonCore.Linux.LinuxUsageArchiveStore.StatePath("captures");
    internal string SaveFolder => string.IsNullOrWhiteSpace(Folder) || !Path.IsPathFullyQualified(Folder) ? DefaultFolder : Folder;
}
