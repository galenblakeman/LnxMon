using System.Globalization;
using System.Text.Json;
using MonCore.Linux;
using MonCore.Monitoring;

internal sealed record WatchPreferences(int Tab = 0, int Sort = 0, int Top = 0, bool Group = false,
    bool PinnedOnly = false, string? BootId = null, SavedProcessPin[]? Pins = null, string[]? Filters = null, int[]? TabSorts = null,
    bool[]? AppsOnly = null, bool ServiceWorkers = false, LinuxServiceStatus ServiceStatus = LinuxServiceStatus.All, int TrafficSeconds = 0);

internal sealed record WatchOptions(bool Color, bool Ascii, bool IncludeEndpoints, bool Traffic, bool Sensors,
    SamplingOptions Devices, string? SettingsPath, bool SaveSettings, WatchPreferences Preferences,
    string? RecordDirectory, int RetentionSeconds, int CheckpointSeconds)
{
    public const string DefaultSettings = "cli/preferences.json";
    internal const int ConnectionsTab = 2;
    internal const int ReceiveRateSort = 3;
    internal static readonly int[] TrafficPeriods = [0, 60, 300, 1800];
    private const int LegacyTrafficTab = 5;
    public static readonly string[] Views = ["Processes", "Services", "Connections", "Usage", "Hardware"];
    public static readonly string[] Sorts = ["cpu", "memory", "io", "gpu", "threads", "handles"];
    internal static bool SupportsAppsOnly(int tab) => tab is 0 or ConnectionsTab or 3;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static WatchOptions Parse(string[] args, bool color, bool ascii)
    {
        var values = ParseArguments(args);
        var path = values.ContainsKey("--no-settings") ? null :
            Path.GetFullPath(values.GetValueOrDefault("--settings") ?? LinuxUsageArchiveStore.StatePath(DefaultSettings));
        var preferences = ReadPreferences(path);
        var trafficAlias = values.GetValueOrDefault("--tab")?.Equals("traffic", StringComparison.OrdinalIgnoreCase) == true;
        var legacyTraffic = preferences.Tab == LegacyTrafficTab;
        var tab = trafficAlias ? ConnectionsTab : Index("--tab", Views, legacyTraffic ? ConnectionsTab : preferences.Tab);
        var (filters, appsOnly, tabSorts) = RestoreTabPreferences(preferences, legacyTraffic);
        if (trafficAlias) tabSorts[ConnectionsTab] = ReceiveRateSort;
        if (values.ContainsKey("--apps-only"))
        {
            if (!SupportsAppsOnly(tab)) throw new ArgumentException("--apps-only requires Processes, Connections, or Usage.");
            appsOnly[tab] = true;
        }
        if (values.TryGetValue("--filter", out var filter)) filters[tab] = filter[..Math.Min(filter.Length, 128)];
        var recording = values.GetValueOrDefault("--record-directory");
        if (recording is null && (values.ContainsKey("--record-retention") || values.ContainsKey("--checkpoint-interval")))
            throw new ArgumentException("Recording options require --record-directory.");
        return new(color, ascii, values.ContainsKey("--include-endpoints"),
            values.ContainsKey("--traffic") || trafficAlias,
            values.ContainsKey("--sensors"),
            new SamplingOptions(PrimaryDrive: values.GetValueOrDefault("--disk"), SecondaryDrive: values.GetValueOrDefault("--secondary-disk"),
                NetworkInterfaceId: values.GetValueOrDefault("--interface")) { GpuDeviceId = values.GetValueOrDefault("--gpu") },
            path, path is not null && !values.ContainsKey("--no-save"), preferences with
            {
                Tab = tab, Sort = Index("--sort", Sorts, preferences.Sort),
                Top = Number("--top", preferences.Top, 0, 1000),
                Group = preferences.Group || values.ContainsKey("--group") || values.ContainsKey("--grouped"),
                PinnedOnly = preferences.PinnedOnly || values.ContainsKey("--pinned-only"),
                Filters = filters, AppsOnly = appsOnly, TabSorts = tabSorts,
                ServiceStatus = Enum.IsDefined(preferences.ServiceStatus) ? preferences.ServiceStatus : LinuxServiceStatus.All,
                TrafficSeconds = TrafficPeriods.Contains(preferences.TrafficSeconds) ? preferences.TrafficSeconds : 0
            }, recording, Number("--record-retention", 1800, 60, 3600), Number("--checkpoint-interval", 30, 5, 300));

        int Index(string key, string[] choices, int existing)
        {
            if (!values.TryGetValue(key, out var value)) return Math.Clamp(existing, 0, choices.Length - 1);
            var index = Array.FindIndex(choices, choice => choice.Equals(value, StringComparison.OrdinalIgnoreCase));
            return index >= 0 ? index : throw new ArgumentException($"{key} accepts {string.Join(", ", choices)}.");
        }

        int Number(string key, int existing, int minimum, int maximum)
        {
            if (!values.TryGetValue(key, out var value)) return Math.Clamp(existing, minimum, maximum);
            if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
                number >= minimum && number <= maximum) return number;
            throw new ArgumentException($"{key} must be an integer from {minimum} to {maximum}.");
        }
    }

    private static Dictionary<string, string> ParseArguments(string[] args)
    {
        var flags = new HashSet<string>(StringComparer.Ordinal)
        {
            "--group", "--grouped", "--pinned-only", "--include-endpoints", "--traffic", "--sensors",
            "--no-settings", "--no-save", "--apps-only"
        };
        var valueOptions = new HashSet<string>(StringComparer.Ordinal)
        {
            "--tab", "--sort", "--top", "--filter", "--settings", "--disk", "--secondary-disk", "--interface", "--gpu",
            "--record-directory", "--record-retention", "--checkpoint-interval"
        };
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = args.Length == 0 ? 0 : 1; i < args.Length; i++)
        {
            var key = args[i];
            var value = flags.Contains(key) ? "" : valueOptions.Contains(key) && i + 1 < args.Length &&
                !args[i + 1].StartsWith("--", StringComparison.Ordinal)
                ? args[++i] : throw new ArgumentException($"Unknown watch option or missing value: {key}.");
            if (!values.TryAdd(key, value)) throw new ArgumentException($"Duplicate option {key}.");
        }

        return values;
    }

    private static (string[] Filters, bool[] AppsOnly, int[] Sorts) RestoreTabPreferences(
        WatchPreferences preferences, bool legacyTraffic)
    {
        var filters = new string[Views.Length];
        if (preferences.Filters is { } savedFilters)
            Array.Copy(savedFilters, filters, Math.Min(filters.Length, savedFilters.Length));
        var appsOnly = new bool[Views.Length];
        if (preferences.AppsOnly is { } savedAppsOnly)
            Array.Copy(savedAppsOnly, appsOnly, Math.Min(appsOnly.Length, savedAppsOnly.Length));
        // Keep saved settings from the former Traffic tab when it was the preferred view.
        var tabSorts = new int[Views.Length];
        if (preferences.TabSorts is { } savedSorts)
            Array.Copy(savedSorts, tabSorts, Math.Min(tabSorts.Length, savedSorts.Length));
        if (legacyTraffic)
        {
            if (preferences.Filters is { Length: > LegacyTrafficTab } legacyFilters)
                filters[ConnectionsTab] = legacyFilters[LegacyTrafficTab];
            if (preferences.AppsOnly is { Length: > LegacyTrafficTab } legacyAppsOnly)
                appsOnly[ConnectionsTab] = legacyAppsOnly[LegacyTrafficTab];
            var legacySort = preferences.TabSorts is { Length: > LegacyTrafficTab } legacySorts
                ? Math.Clamp(legacySorts[LegacyTrafficTab], 0, 3) : 0;
            tabSorts[ConnectionsTab] = ReceiveRateSort + legacySort;
        }
        return (filters, appsOnly, tabSorts);
    }

    private static WatchPreferences ReadPreferences(string? path)
    {
        if (path is null || !File.Exists(path)) return new();
        try
        {
            using var file = File.OpenRead(path);
            if (file.Length > 1_048_576) throw new InvalidDataException("CLI settings exceed 1 MiB.");
            return JsonSerializer.Deserialize<WatchPreferences>(file, Json) ?? new();
        }
        catch (JsonException ex) { throw new InvalidDataException("CLI settings are invalid. Use --no-settings to start with defaults.", ex); }
    }

    public void Save(WatchPreferences preferences)
    {
        if (!SaveSettings || SettingsPath is not { } path) return;
        var dir = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(dir);
        var temp = Path.Combine(dir, $".lnxmon-cli-{Guid.NewGuid():N}.tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (OperatingSystem.IsLinux()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temp, options))
                JsonSerializer.Serialize(file, preferences, Json);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
