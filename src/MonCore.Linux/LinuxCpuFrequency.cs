using System.Globalization;

namespace MonCore.Linux;

public sealed record CpuFrequencyReading(double Gigahertz, string Source);

internal static class LinuxCpuFrequency
{
    internal static CpuFrequencyReading? Read(string sysRoot, string procRoot)
    {
        double weightedKilohertz = 0;
        var totalCpus = 0;
        foreach (var policy in LinuxHardwareReader.Directories(Path.Combine(sysRoot, "devices/system/cpu/cpufreq"), "policy*"))
        {
            if ((PositiveNumber(LinuxHardwareReader.Text(policy, "cpuinfo_cur_freq")) ??
                 PositiveNumber(LinuxHardwareReader.Text(policy, "scaling_cur_freq"))) is not { } kilohertz) continue;
            var cpus = LinuxHardwareReader.Text(policy, "affected_cpus")?
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length ?? 1;
            if (cpus == 0) continue;
            weightedKilohertz += kilohertz * cpus;
            totalCpus += cpus;
        }
        if (totalCpus > 0)
            return new CpuFrequencyReading(weightedKilohertz / totalCpus / 1e6, "Average of online CPUs reported by Linux CPUFreq");

        var info = LinuxHardwareReader.Text(procRoot, "cpuinfo");
        double megahertz = 0;
        var count = 0;
        foreach (var line in (info ?? "").Split('\n'))
        {
            var colon = line.IndexOf(':');
            if (colon < 0 || line[..colon].Trim() != "cpu MHz" || PositiveNumber(line[(colon + 1)..]) is not { } mhz)
                continue;
            megahertz += mhz;
            count++;
        }
        return count == 0 ? null : new CpuFrequencyReading(megahertz / count / 1000, "Average of CPU frequencies reported by /proc/cpuinfo");
    }

    private static double? PositiveNumber(string? value) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var reading) &&
        reading > 0 && double.IsFinite(reading) ? reading : null;
}
