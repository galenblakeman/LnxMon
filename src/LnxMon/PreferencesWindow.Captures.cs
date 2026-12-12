using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Platform.Storage;
using MonCore.Monitoring;

namespace LnxMon;

public partial class PreferencesWindow
{
    internal static readonly (CaptureMetric Metric, string Name, string Unit, string? Accent)[] CaptureMetrics =
    [
        (CaptureMetric.Cpu, "CPU", "%", "MonitorCpu"), (CaptureMetric.Memory, "Memory", "%", "MonitorMemory"),
        (CaptureMetric.PrimaryDisk, "Disk 1", "%", "MonitorDisk"), (CaptureMetric.SecondaryDisk, "Disk 2", "%", "MonitorSecondDisk"),
        (CaptureMetric.Network, "Network", "MB/s", "MonitorNetwork"), (CaptureMetric.Gpu, "GPU", "%", "MonitorGpu"),
        (CaptureMetric.Process, "Any process", "% of one core", null),
        (CaptureMetric.CpuTemperature, "CPU temperature", "°C", "MonitorCpu"),
        (CaptureMetric.GpuTemperature, "GPU temperature", "°C", "MonitorGpu"),
        (CaptureMetric.PrimaryDiskTemperature, "Disk 1 temperature", "°C", "MonitorDisk"),
        (CaptureMetric.SecondaryDiskTemperature, "Disk 2 temperature", "°C", "MonitorSecondDisk"),
        (CaptureMetric.PrimaryDiskLatency, "Disk 1 latency", "ms", "MonitorDisk"),
        (CaptureMetric.SecondaryDiskLatency, "Disk 2 latency", "ms", "MonitorSecondDisk")
    ];

    private readonly List<(CaptureMetric Metric, CheckBox Enabled, NumericUpDown Threshold, NumericUpDown Duration)> _builtInRules = [];
    private readonly List<AutomaticCaptureOption> _targetRules = [];
    private int _targetIndex;
    private static readonly CaptureMetric[][] TargetMetrics =
    [
        [CaptureMetric.ApplicationCpu, CaptureMetric.ApplicationMemory, CaptureMetric.ApplicationNetwork],
        [CaptureMetric.ServiceCpu, CaptureMetric.ServiceMemory, CaptureMetric.ServiceNetwork]
    ];

    internal static bool IsTargetMetric(CaptureMetric metric) => TargetMetrics.Any(metrics => metrics.Contains(metric));

    private void InitializeCaptureEditor(IReadOnlyList<AutomaticCaptureOption> rules, CaptureReportOptions report)
    {
        EnableCaptures.IsChecked = report.Enabled;
        CaptureCooldown.Value = Math.Clamp(report.Cooldown, 1, 3600);
        CaptureFolder.Text = report.SaveFolder;
        NotifyCapture.IsChecked = report.Notify;
        NotifyCapture.IsEnabled = File.Exists("/usr/bin/notify-send");
        if (!NotifyCapture.IsEnabled) ToolTip.SetTip(NotifyCapture, "Desktop notifications require notify-send.");

        AddCell(new TextBlock { Text = "Rule" }, 0, 0);
        AddCell(new TextBlock { Text = "Above" }, 0, 1);
        AddCell(new TextBlock { Text = "For" }, 0, 3);
        foreach (var (metric, name, unit, accent) in CaptureMetrics)
        {
            var defaults = CaptureRuleSetting.Defaults.First(rule => rule.Metric == metric);
            var saved = rules.FirstOrDefault(rule => rule.Metric == metric) ??
                new AutomaticCaptureOption(metric, defaults.Enabled, defaults.Threshold, defaults.Seconds);
            var row = _builtInRules.Count + 1;
            var enabled = new CheckBox { Content = name, IsChecked = saved.Enabled };
            if (accent is not null) enabled[!ForegroundProperty] = new DynamicResourceExtension(accent);
            var threshold = new NumericUpDown { ShowButtonSpinner = false };
            SetThresholdBounds(threshold, metric);
            threshold.Value = (decimal)(saved.Threshold / Divisor(metric));
            AutomationProperties.SetName(threshold, $"{name} threshold in {unit}");
            var duration = new NumericUpDown { Minimum = 1, Maximum = 300, Value = saved.Seconds, ShowButtonSpinner = false };
            AutomationProperties.SetName(duration, $"{name} duration in seconds");
            AddCell(enabled, row, 0);
            AddCell(threshold, row, 1);
            AddCell(new TextBlock { Text = unit }, row, 2);
            AddCell(duration, row, 3);
            AddCell(new TextBlock { Text = "s" }, row, 4);
            _builtInRules.Add((metric, enabled, threshold, duration));
        }

        _targetRules.AddRange(rules.Where(rule => IsTargetMetric(rule.Metric) && rule.IsValid).Take(100));
        CaptureTargetType.ItemsSource = new[] { "Application", "Systemd job" };
        CaptureTargetMetric.ItemsSource = new[] { "CPU", "Memory", "TCP traffic" };
        CaptureTargetMetric.SelectionChanged += (_, _) => RefreshTargetThreshold();
        CaptureTargetType.SelectionChanged += (_, _) => RefreshTargetThreshold();
        AddCaptureTarget.Click += (_, _) => EditTarget(-1);
        ApplyCaptureTarget.Click += (_, _) => StoreTarget();
        DiscardCaptureTarget.Click += (_, _) => CaptureTargetForm.IsVisible = false;
        RemoveCaptureTarget.Click += (_, _) =>
        {
            if (_targetIndex >= 0) _targetRules.RemoveAt(_targetIndex);
            CaptureTargetForm.IsVisible = false;
            RefreshTargetRules();
        };
        RefreshTargetRules();

        ChangeCaptureFolder.Click += async (_, _) =>
        {
            var paths = await StorageProvider.OpenFolderPickerAsync(new() { Title = "Save captures to" });
            if (paths.FirstOrDefault()?.TryGetLocalPath() is { } path) CaptureFolder.Text = path;
        };
        ResetCaptureFolder.Click += (_, _) => CaptureFolder.Text = CaptureReportOptions.DefaultFolder;
        OpenCaptureFolder.Click += async (_, _) =>
        {
            try
            {
                if (CaptureFolder.Text is not { } folder) return;
                Directory.CreateDirectory(folder);
                if (!await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(folder)))
                    SaveStatus.Text = "The capture folder could not be opened.";
            }
            catch (Exception ex) when (IsPreferenceIoError(ex))
            { SaveStatus.Text = ex.Message; }
        };
    }

    private void AddCell(Control control, int row, int column)
    {
        if (column == 0) CaptureRulesGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        Grid.SetRow(control, row);
        Grid.SetColumn(control, column);
        control.VerticalAlignment = VerticalAlignment.Center;
        CaptureRulesGrid.Children.Add(control);
    }

    private static double Divisor(CaptureMetric metric) => new CaptureRuleSetting(metric, true, 1, 1).IsNetwork ? 8 : 1;
    private static void SetThresholdBounds(NumericUpDown box, CaptureMetric metric)
    {
        var divisor = Divisor(metric);
        box.Minimum = divisor == 8 ? 0.0125m : 1;
        box.Maximum = (decimal)(CaptureRuleSetting.MaximumThreshold(metric) / divisor);
        box.FormatString = "0.####";
    }

    private CaptureMetric TargetMetric => TargetMetrics[Math.Max(0, CaptureTargetType.SelectedIndex)][Math.Max(0, CaptureTargetMetric.SelectedIndex)];

    private void RefreshTargetThreshold()
    {
        var metric = TargetMetric;
        SetThresholdBounds(CaptureTargetThreshold, metric);
        CaptureTargetUnit.Text = CaptureTargetMetric.SelectedIndex switch { 1 => "MiB", 2 => "MB/s", _ => "% of one core" };
    }

    private void EditTarget(int index)
    {
        _targetIndex = index;
        if (index < 0)
            PopulateTargetForm(0, 0, null, 90, 10);
        else
            PopulateTargetForm(_targetRules[index]);
        RemoveCaptureTarget.IsVisible = index >= 0;
        CaptureTargetForm.IsVisible = true;
        CaptureTargetName.Focus();
    }

    private void PopulateTargetForm(AutomaticCaptureOption rule)
    {
        var type = rule.Setting.IsService ? 1 : 0;
        var metric = Array.IndexOf(TargetMetrics[type], rule.Metric);
        PopulateTargetForm(type, metric, rule.Target, (decimal)(rule.Threshold / Divisor(rule.Metric)), rule.Seconds);
    }

    private void PopulateTargetForm(int type, int metric, string? target, decimal threshold, int seconds)
    {
        CaptureTargetType.SelectedIndex = type;
        CaptureTargetMetric.SelectedIndex = metric;
        RefreshTargetThreshold();
        CaptureTargetName.Text = target;
        CaptureTargetThreshold.Value = threshold;
        CaptureTargetDuration.Value = seconds;
    }

    private void StoreTarget()
    {
        var rule = ReadTargetForm();
        if (!rule.IsValid || HasDuplicateTarget(rule))
        {
            SaveStatus.Text = "Enter a unique rule with an absolute executable path or a .service unit name.";
            return;
        }
        if (_targetIndex < 0) _targetRules.Add(rule);
        else _targetRules[_targetIndex] = rule;
        CaptureTargetForm.IsVisible = false;
        SaveStatus.Text = "";
        RefreshTargetRules();
    }

    private AutomaticCaptureOption ReadTargetForm()
    {
        var metric = TargetMetric;
        return new AutomaticCaptureOption(metric, _targetIndex < 0 || _targetRules[_targetIndex].Enabled,
            (double)(CaptureTargetThreshold.Value ?? 0) * Divisor(metric), (int)(CaptureTargetDuration.Value ?? 0),
            CaptureTargetName.Text is { } target ? target.Trim() : "");
    }

    private bool HasDuplicateTarget(AutomaticCaptureOption rule) =>
        _targetRules.Where((_, index) => index != _targetIndex)
            .Any(existing => existing.Metric == rule.Metric && existing.Target == rule.Target);

    private void RefreshTargetRules()
    {
        TargetRuleList.Children.Clear();
        AddCaptureTarget.IsEnabled = _targetRules.Count < 100;
        if (_targetRules.Count == 0) TargetRuleList.Children.Add(new TextBlock { Text = "No app or job rules yet." });
        for (var index = 0; index < _targetRules.Count; index++)
        {
            var target = index;
            var rule = _targetRules[index];
            var toggle = new CheckBox { IsChecked = rule.Enabled };
            AutomationProperties.SetName(toggle, $"Enable {rule.Target}");
            toggle.IsCheckedChanged += (_, _) => _targetRules[target] = _targetRules[target] with { Enabled = toggle.IsChecked == true };
            var unit = rule.Setting.IsNetwork ? "MB/s TCP" : rule.Setting.IsMemory ? "MiB resident" : "% CPU of one core";
            var description = new TextBlock { Text = $"{rule.Target} · {rule.Threshold / Divisor(rule.Metric):0.####} {unit} · {rule.Seconds} s",
                TextWrapping = Avalonia.Media.TextWrapping.Wrap };
            var edit = MonitorButton.Create(MonitorIcon.Edit, "Edit rule");
            edit.Click += (_, _) => EditTarget(target);
            Grid.SetColumn(description, 1);
            Grid.SetColumn(edit, 2);
            TargetRuleList.Children.Add(new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                ColumnSpacing = 8, Children = { toggle, description, edit } });
        }
    }

    private AutomaticCaptureOption[]? ReadCaptureRules()
    {
        if (CaptureTargetForm.IsVisible)
        {
            ShowSection(PreferenceSection.AutomaticCaptures);
            CaptureTabs.SelectedIndex = 1;
            SaveStatus.Text = "Apply or discard the open rule before saving Preferences.";
            return null;
        }

        return [.. _builtInRules.Select(row => new AutomaticCaptureOption(row.Metric, row.Enabled.IsChecked == true,
            (double)(row.Threshold.Value ?? row.Threshold.Minimum) * Divisor(row.Metric), (int)(row.Duration.Value ?? 1))), .. _targetRules];
    }
}
