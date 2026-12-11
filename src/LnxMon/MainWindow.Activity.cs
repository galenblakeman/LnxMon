using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using MonCore.Linux;
using MonCore.Monitoring;

namespace LnxMon;

public partial class MainWindow
{
    private bool _activityActionsCollapsed;
    private bool _animatingActivityActions;

    private enum ActivityTab { Process, Jobs, Connections, Usage, Startup }

    private static readonly string[] ProcessSorts = ["CPU", "Memory", "Disk I/O", "Name", "Threads", "GPU"];
    private static readonly int[] ActivityLimits = [25, 50, 100, 200, int.MaxValue];

    private static readonly string[] ActivitySearchHints =
    [
        "Name or PID", "Unit or process", "Process or IP",
        "App or path", "Entry or path"
    ];

    private int _processSort;
    private int _serviceManager;
    private int ActivityLimit => ActivityLimits[Math.Max(0, ActivityLimitBox.SelectedIndex)];
    private string ActivityQuery => ActivitySearchBox.Text?.Trim() ?? "";
    private int _connectionView;
    private int _usagePeriod;
    private int _startupSource;
    private bool _switchingActivity;
    private readonly Dictionary<ComboBox, bool> _sortAscending = [];
    private bool _replacingActivityRows;
    private readonly Dictionary<ListBox, object> _activitySelections = [];
    private ProcessRow? _selectedProcessRow;

    private object? SelectedActivityRow => ActiveActivityList == ProcessList
        ? ProcessList.SelectedItem ?? _selectedProcessRow
        : _activitySelections.GetValueOrDefault(ActiveActivityList);
    private (string Label, bool Enabled, bool InMore)[] _displayedActions = [];
    private ActivityTab CurrentActivity => (ActivityTab)Math.Clamp(MainTabs.SelectedIndex, 0, ActivitySearchHints.Length - 1);

    private void InitializeActivity()
    {
        ServiceActionStatus.PropertyChanged += (_, change) =>
        {
            if (change.Property == TextBlock.TextProperty)
                ServiceActionStatus.IsVisible = !string.IsNullOrEmpty(ServiceActionStatus.Text);
        };
        ToggleActivityActions.Click += async (_, _) => await ToggleActivityActionsAsync();
        UpdateActivityActionLayout();
        MainTabs.SelectionChanged += (_, args) =>
        {
            if (args.Source != MainTabs) return;
            ShowActivityToolbar();
            RefreshActivityRows(CurrentActivity);
        };
        ActivitySearchBox.TextChanged += (_, _) =>
        {
            if (_switchingActivity) return;
            RefreshActivityRows(CurrentActivity);
        };
        ActivityLimitBox.ItemsSource = new[] { "Top 25", "Top 50", "Top 100", "Top 200", "All" };
        ActivityLimitBox.SelectedIndex = 1;
        ActivityLimitBox.SelectionChanged += (_, _) =>
        {
            if (_switchingActivity || ActivityLimitBox.SelectedIndex < 0) return;
            RefreshActivityRows(CurrentActivity);
            SavePreferences();
        };
        ProcessSortBox.ItemsSource = ProcessSorts;
        JobSortBox.ItemsSource = new[] { "CPU", "Memory", "Disk I/O", "Name", "Status" };
        JobSourceBox.ItemsSource = new[] { "System", "Current user", "System queued", "User queued" };
        JobStateBox.ItemsSource = new[] { "All states", "Running", "Not running", "Failed" };
        ConnectionSortBox.ItemsSource = new[] { "Endpoints", "TCP", "UDP", "Name", "Last seen",
            "Sent rate", "Received rate", "Sent total", "Received total" };
        EndpointSortBox.ItemsSource = new[] { "Process", "Protocol", "Local endpoint", "Remote endpoint", "State" };
        ConnectionPeriodBox.ItemsSource = new[] { "Current", "Last minute", "Last 5 min" };
        ConnectionViewBox.ItemsSource = new[] { "By process", "By app", "Endpoints" };
        ConnectionProtocolBox.ItemsSource = new[] { "Protocols", "TCP", "UDP" };
        UsageSortBox.ItemsSource = new[] { "CPU time", "Disk I/O", "Last active", "Name", "Share", "Processes", "GPU time", "GPU share" };
        UsagePeriodBox.ItemsSource = new[] { "Session", "Day", "7 days" };
        StartupSourceBox.ItemsSource = new[] { "Desktop entries", "System units", "User units" };
        StartupStateBox.ItemsSource = new[] { "All states", "Enabled", "Other states" };
        StartupSortBox.ItemsSource = new[] { "Entry", "State", "Scope", "Command / details" };
        foreach (var box in new[] { ProcessSortBox, JobSortBox, JobSourceBox, JobStateBox, ConnectionSortBox,
                     ConnectionPeriodBox, ConnectionViewBox, ConnectionProtocolBox, EndpointSortBox, UsageSortBox, UsagePeriodBox,
                     StartupSourceBox, StartupStateBox, StartupSortBox })
            box.SelectedIndex = 0;
        foreach (var sort in new[] { ProcessSortBox, JobSortBox, ConnectionSortBox, EndpointSortBox, UsageSortBox, StartupSortBox })
        {
            _sortAscending[sort] = IsTextSort(sort, sort.SelectedIndex);
            sort.SelectionChanged += (_, _) => OnActivitySortChanged(sort);
        }
        IndividualProcessesButton.Click += (_, _) =>
        {
            GroupProcessesBox.IsChecked = false;
            IndividualProcessesButton.IsChecked = true;
        };
        GroupProcessesBox.Click += (_, _) => GroupProcessesBox.IsChecked = true;
        GroupProcessesBox.IsCheckedChanged += (_, _) => IndividualProcessesButton.IsChecked = GroupProcessesBox.IsChecked != true;
        ProcessAppsOnlyBox.IsCheckedChanged += (_, _) => ShowProcesses();
        JobSourceBox.SelectionChanged += (_, _) =>
        {
            if (JobSourceBox.SelectedIndex < 0) return;
            if (_serviceManager != JobSourceBox.SelectedIndex % 2) _serviceReadings.Clear();
            _serviceManager = JobSourceBox.SelectedIndex % 2;
            ClearActivityRows(ServicesList);
            ServiceActionStatus.Text = "";
            UpdateJobSourceControls();
            if (_selectedMoment is null) UseLiveServiceManager();
            ShowServices();
        };
        JobWorkersBox.IsCheckedChanged += (_, _) => ShowServices();
        JobPinsOnlyBox.IsCheckedChanged += (_, _) => ShowServices();
        JobStateBox.SelectionChanged += (_, _) => ShowServices();
        ConnectionViewBox.SelectionChanged += (_, _) =>
        {
            if (_switchingActivity || ConnectionViewBox.SelectedIndex < 0) return;
            _connectionDrilldown = null;
            _connectionView = ConnectionViewBox.SelectedIndex;
            ShowConnections();
        };
        ConnectionPeriodBox.SelectionChanged += (_, _) => ShowConnections();
        ConnectionProtocolBox.SelectionChanged += (_, _) => ShowConnections();
        ConnectionAppsOnlyBox.IsCheckedChanged += (_, _) => ShowConnections();
        ConnectionPinsOnlyBox.IsCheckedChanged += (_, _) => ShowConnections();
        UsageAppsOnlyBox.IsCheckedChanged += (_, _) => ShowUsage();
        UsagePeriodBox.SelectionChanged += (_, _) =>
        {
            _usagePeriod = Math.Max(0, UsagePeriodBox.SelectedIndex);
            ResetUsageButton.IsEnabled = _usagePeriod == 0;
            UsageDatePicker.IsVisible = _usagePeriod != 0;
            UpdateUsageCalendar();
            ShowUsage();
        };
        UsageDatePicker.SelectedDateChanged += (_, _) => ShowUsage();
        CopyUsageButton.Click += async (_, _) => await CopyUsageAsync();
        ResetUsageButton.Click += (_, _) =>
        {
            if (_session is null || _usagePeriod != 0) return;
            _session.Usage.Reset(DateTimeOffset.Now);
            ShowUsage();
        };
        StartupSourceBox.SelectionChanged += async (_, _) =>
        {
            if (StartupSourceBox.SelectedIndex < 0) return;
            _startupSource = StartupSourceBox.SelectedIndex;
            _startupUnits = null;
            ClearActivityRows(StartupList);
            await RefreshStartupAsync();
        };
        ClearConnectionDrilldown.Click += (_, _) =>
        {
            _connectionDrilldown = null;
            ShowConnections();
        };
        StartupStateBox.SelectionChanged += (_, _) => ShowStartup();
        PinnedProcessesBox.IsCheckedChanged += (_, _) => ShowProcesses();

        foreach (var list in new[] { ProcessList, ServicesList, ConnectionsList, ConnectionSummaryList, UsageList, StartupList })
        {
            list.SelectionChanged += (_, _) =>
            {
                if (_replacingActivityRows) return;
                if (list != ProcessList && list.SelectedItem is { } row) _activitySelections[list] = row;
                RefreshActivityActions();
            };
            list.ContextRequested += OnActivityContextRequested;
        }
        ShowActivityToolbar();
    }

    private void ShowActivityToolbar()
    {
        var tab = CurrentActivity;
        var index = (int)tab;
        _switchingActivity = true;
        try
        {
            var limitName = tab == ActivityTab.Process ? "Maximum unpinned process rows" : "Maximum table rows";
            AutomationProperties.SetName(ActivityLimitBox, limitName);
            ToolTip.SetTip(ActivityLimitBox, tab == ActivityTab.Process ? "Matching pinned processes remain visible." : limitName);
            ProcessSortBox.SelectedIndex = _processSort;
            ConnectionViewBox.SelectedIndex = _connectionView;
            ActivitySearchBox.PlaceholderText = ActivitySearchHints[index];
        }
        finally { _switchingActivity = false; }
        UpdateSortHeaders();
        RefreshActivityActions();
    }

    private void RefreshActivityRows(ActivityTab tab)
    {
        switch (tab)
        {
            case ActivityTab.Process: ShowProcesses(); break;
            case ActivityTab.Jobs: ShowServices(); break;
            case ActivityTab.Connections: ShowConnections(); break;
            case ActivityTab.Usage: ShowUsage(); break;
            case ActivityTab.Startup: ShowStartup(); break;
        }
    }

    private ListBox ActiveActivityList => CurrentActivity switch
    {
        ActivityTab.Process => ProcessList,
        ActivityTab.Jobs => ServicesList,
        ActivityTab.Connections => _connectionView == 2 ? ConnectionsList : ConnectionSummaryList,
        ActivityTab.Usage => UsageList,
        _ => StartupList
    };

    private sealed record RowAction(string Label, Action Invoke, bool Enabled = true, bool InMore = false);

    private void OnActivityContextRequested(object? sender, ContextRequestedEventArgs args)
    {
        if (sender is not ListBox list || list != ActiveActivityList) return;
        var origin = args.Source as Visual;
        var container = origin as ListBoxItem ?? origin?.FindAncestorOfType<ListBoxItem>();
        if (container?.DataContext is { } row && list.Items.Contains(row))
            list.SelectedItem = row;
        else if (args.TryGetPosition(list, out _))
            return;

        if ((list.SelectedItem ?? SelectedActivityRow) is not { } selected) return;
        var actions = ActivityActions(selected);
        var menu = new ContextMenu
        {
            Placement = args.TryGetPosition(list, out _) ? PlacementMode.Pointer : PlacementMode.Bottom,
            ItemsSource = actions.Select(action =>
            {
                var item = new MenuItem { Header = action.Label, IsEnabled = action.Enabled };
                item.Click += (_, _) => action.Invoke();
                return item;
            }).ToArray()
        };
        menu.Open(list);
        args.Handled = true;
    }

    private void RefreshActivityActions()
    {
        if (_replacingActivityRows || ActivitySelectionText is null) return;
        var row = SelectedActivityRow;
        var details = row is null ? [] : ActivityDetails(row).Split('\n', 3);
        ActivitySelectionTitle.Text = row is null
            ? $"Select a {CurrentActivity switch { ActivityTab.Process => "process", ActivityTab.Jobs => "job", ActivityTab.Connections => "connection", ActivityTab.Usage => "usage entry", _ => "startup entry" }}"
            : details[0];
        ActivitySelectionText.Text = row switch
        {
            ProcessRow process => process.Subtitle,
            ServiceRow service => $"{service.State} · {service.Subtitle}",
            ConnectionSummary connection => $"{connection.Subtitle} · {connection.Tcp} TCP · {connection.Udp} UDP",
            _ => details.ElementAtOrDefault(1)
        };
        ActivitySelectionText.IsVisible = !string.IsNullOrEmpty(ActivitySelectionText.Text);
        ActivitySelectionState.Text = row is ProcessRow processRow
            ? processRow.State is { } state && state != PinnedProcessState.Present
                ? state.ToString() : _selectedMoment is null ? "Live" : "Capture" : "";
        ActivitySelectionStateBadge.IsVisible = !_activityActionsCollapsed && row is ProcessRow;
        var actions = row is null ? [] : ActivityActions(row);
        var signature = actions.Select(action => (action.Label, action.Enabled, action.InMore)).ToArray();
        if (_displayedActions.SequenceEqual(signature)) return;

        _displayedActions = signature;
        ActivityActionButtons.Children.Clear();
        var more = new MenuFlyout { Placement = PlacementMode.Top };
        for (var index = 0; index < actions.Length; index++)
        {
            var actionIndex = index;
            var action = actions[index];
            if (action.InMore)
            {
                if (more.Items.Count == 0)
                {
                    var moreButton = MakeActivityButton("More ▾");
                    moreButton.Flyout = more;
                    ActivityActionButtons.Children.Add(moreButton);
                }
                var item = new MenuItem { Header = action.Label, IsEnabled = action.Enabled };
                item.Click += (_, _) => InvokeDisplayedAction(actionIndex);
                more.Items.Add(item);
                continue;
            }
            if (action.Label == "End process…")
                ActivityActionButtons.Children.Add(new Border { Classes = { "activityActionDivider" } });
            var button = MakeActivityButton(action.Label);
            button.IsEnabled = action.Enabled;
            button.Click += (_, _) => InvokeDisplayedAction(actionIndex);
            ActivityActionButtons.Children.Add(button);
        }
        ArrangeActivityActions();
    }

    private static Button MakeActivityButton(string label)
    {
        var icon = label switch
        {
            "Properties" => MonitorIcon.Information,
            "Copy details" => MonitorIcon.Copy,
            "More ▾" => MonitorIcon.More,
            "End process…" => MonitorIcon.Close,
            "Start" => MonitorIcon.Play,
            "Stop" => MonitorIcon.Stop,
            "Restart" => MonitorIcon.Refresh,
            "Open file location" => MonitorIcon.Open,
            "Endpoints" => MonitorIcon.Network,
            "Show in Processes" => MonitorIcon.Information,
            _ => MonitorIcon.None
        };
        var button = MonitorButton.Create(icon, label, danger: label == "End process…");
        button.Classes.Add("activityAction");
        return button;
    }

    private void InvokeDisplayedAction(int index)
    {
        if (SelectedActivityRow is not { } current) return;
        var actions = ActivityActions(current);
        if (index < actions.Length && actions[index].Enabled) actions[index].Invoke();
    }

    private ComboBox? SortBox(string key) => key switch
    {
        "process" => ProcessSortBox,
        "jobs" => JobSortBox,
        "connections" => ConnectionSortBox,
        "endpoints" => EndpointSortBox,
        "usage" => UsageSortBox,
        "startup" => StartupSortBox,
        _ => null
    };

    private (ComboBox Box, int Index)? SortTarget(string? tag)
    {
        var parts = tag?.Split(':', 2);
        return parts is { Length: 2 } && int.TryParse(parts[1], out var index) && SortBox(parts[0]) is { } box
            ? (box, index) : null;
    }

    // Text sorts can reverse direction. Numeric rankings keep their highest-first order.
    private bool IsTextSort(ComboBox box, int index) =>
        box == EndpointSortBox || box == StartupSortBox || index == 3 ||
        (box == JobSortBox && index == 4);

    private bool SortAscending(ComboBox box) => _sortAscending.GetValueOrDefault(box);

    private void OnActivityColumnSortClick(object? sender, RoutedEventArgs args)
    {
        if (sender is not ActivitySortHeader { Tag: string tag } || SortTarget(tag) is not { } target) return;
        var (box, index) = target;
        if (box.SelectedIndex != index)
        {
            box.SelectedIndex = index;
            return;
        }
        if (!IsTextSort(box, index)) return;
        _sortAscending[box] = !SortAscending(box);
        ApplyActivitySort();
    }

    private void OnActivitySortChanged(ComboBox box)
    {
        if (_switchingActivity || box.SelectedIndex < 0) return;
        _sortAscending[box] = IsTextSort(box, box.SelectedIndex);
        if (box == ProcessSortBox) _processSort = box.SelectedIndex;
        ApplyActivitySort();
    }

    private void ApplyActivitySort()
    {
        UpdateSortHeaders();
        RefreshActivityRows(CurrentActivity);
        if (CurrentActivity == ActivityTab.Process) SavePreferences();
    }

    private void UpdateSortHeaders()
    {
        if (MainTabs.SelectedItem is not TabItem { Content: Control content }) return;
        foreach (var header in content.GetLogicalDescendants().OfType<ActivitySortHeader>())
        {
            if (SortTarget(header.Tag as string) is not { } target) continue;
            var active = target.Box.SelectedIndex == target.Index;
            header.ShowDirection(active ? SortAscending(target.Box) : null);
        }
    }

    private async Task ToggleActivityActionsAsync()
    {
        if (_animatingActivityActions) return;
        _animatingActivityActions = true;
        var collapsing = !_activityActionsCollapsed;
        try
        {
            if (collapsing) await SlideActivityActionsAsync(0, ActivityActionsLayout.Bounds.Height, 140);
            if (_stopping.IsCancellationRequested) return;
            _activityActionsCollapsed = collapsing;
            UpdateActivityActionLayout();
            SavePreferences();
            if (!collapsing && ToggleActivityActions.IsFocused)
                ActivityActionButtons.Children.OfType<Button>().FirstOrDefault(button => button.IsEnabled)?.Focus();
            await SlideActivityActionsAsync(collapsing ? 26 : 54, 0, collapsing ? 100 : 140);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        finally
        {
            ActivityActionsLayout.RenderTransform = null;
            _animatingActivityActions = false;
        }
    }

    private Task SlideActivityActionsAsync(double from, double to, int milliseconds)
    {
        ActivityActionsLayout.RenderTransform = new TranslateTransform(0, from);
        var animation = new Animation
        {
            Duration = TimeSpan.FromMilliseconds(milliseconds),
            Easing = new CubicEaseOut(),
            Children =
            {
                new KeyFrame { Cue = new Cue(0), Setters = { new Setter(TranslateTransform.YProperty, from) } },
                new KeyFrame { Cue = new Cue(1), Setters = { new Setter(TranslateTransform.YProperty, to) } }
            }
        };
        return animation.RunAsync(ActivityActionsLayout, _stopping.Token);
    }

    private void UpdateActivityActionLayout()
    {
        ActivityActionsLayout.Classes.Set("collapsedActions", _activityActionsCollapsed);
        ActivitySelectionStateBadge.IsVisible = !_activityActionsCollapsed && SelectedActivityRow is ProcessRow;
        ActivityActionButtons.IsVisible = !_activityActionsCollapsed;
        ActivityCollapseDivider.IsVisible = !_activityActionsCollapsed;
        ToggleActivityActions.Classes.Set("iconControl", !_activityActionsCollapsed);
        var label = _activityActionsCollapsed ? "Show actions" : "Hide actions";
        ToggleActivityActions.Content = _activityActionsCollapsed
            ? MonitorButton.Label(MonitorIcon.Up, label) : MonitorButton.Label(MonitorIcon.Down);
        AutomationProperties.SetName(ToggleActivityActions, label);
        ToolTip.SetTip(ToggleActivityActions, label);
        ArrangeActivityActions();
    }

    private void OnActivityActionsSizeChanged(object? sender, SizeChangedEventArgs args) => ArrangeActivityActions();

    private void ArrangeActivityActions()
    {
        ActivityActionButtons.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var stacked = !_activityActionsCollapsed && ActivityActionButtons.Children.Count > 0 &&
            ActivityActionsLayout.Bounds.Width < ActivityActionButtons.DesiredSize.Width + 280;
        ActivityActionsLayout.Classes.Set("stackedActions", stacked);
        ActivityActionsLayout.RowDefinitions[0].MinHeight = _activityActionsCollapsed ? 26 : stacked ? 42 : 54;
        UpdateDashboardMinimumHeights();
    }

    private RowAction[] ActivityActions(object row)
    {
        var details = new RowAction("Properties", async () => await ShowActivityTextAsync("Row properties", ActivityDetails(row)));
        var copy = new RowAction("Copy details", async () => await CopyActivityDetailsAsync(row), Clipboard is not null);
        return row switch
        {
            ProcessRow process =>
            [
                details, copy,
                new(process.Pinned ? "Unpin" : "Pin", () => ToggleProcessPin(process), InMore: true),
                new("Show in Connections", () => ShowActivityPath(ActivityTab.Connections, process.Usage.ImagePath),
                    (_openedIncident is null || _openedConnections.Length > 0) && process.Usage.ImagePath.Length > 0, InMore: true),
                new("Show in Usage", () => ShowActivityPath(ActivityTab.Usage, process.Usage.ImagePath),
                    process.Usage.ImagePath.Length > 0, InMore: true),
                RevealAction(process.Usage.ImagePath, inMore: true),
                new("End process…", async () => await EndProcessAsync(process), CanEndProcess(process))
            ],
            ConnectionSummary summary =>
            [
                details, copy,
                new("Show in Processes", () => ShowActivityProcess(summary.Owner), summary.Owner is not null),
                new("Endpoints", () => OpenConnectionEndpoints(summary)),
                new(summary.Pinned ? "Unpin" : "Pin", () => ToggleConnectionPin(summary), summary.CanPin, InMore: true)
            ],
            ConnectionRow endpoint =>
            [
                details, copy,
                new("Show in Processes", () => ShowActivityProcess(endpoint.Owner), endpoint.Owner is not null)
            ],
            ServiceRow { Worker: not null } worker =>
            [
                details, copy,
                new("Show in Processes", () => ShowActivityProcess(worker.Worker))
            ],
            ServiceRow service when service.Service is not null =>
            [
                details, copy,
                new("Start", async () => await RunServiceActionAsync(LinuxServiceAction.Start, service), CanControlService(service)),
                new("Stop", async () => await RunServiceActionAsync(LinuxServiceAction.Stop, service), CanControlService(service)),
                new("Restart", async () => await RunServiceActionAsync(LinuxServiceAction.Restart, service), CanControlService(service)),
                new(service.Pinned ? "Unpin" : "Pin", () => ToggleServicePin(service), InMore: true),
                new(service.Expanded ? "Collapse workers" : "Expand workers", () => ToggleServiceWorkers(service), service.HasWorkers, InMore: true),
                new("Show in Processes", () => ShowActivityProcess(service.Process), service.Process is not null, InMore: true)
            ],
            UsageRow usage =>
            [
                details, copy, RevealAction(usage.Path, inMore: false),
                new("Show in Processes", () => ShowActivityPath(ActivityTab.Process, usage.Path), usage.Path.Length > 0, InMore: true)
            ],
            StartupRow startup =>
            [
                details, copy, RevealAction(startup.Path, inMore: false),
                new("Copy command", async () => await CopyActivityTextAsync(startup.Command), Clipboard is not null && startup.Command.Length > 0, InMore: true)
            ],
            _ => [details, copy]
        };
    }

    private bool CanEndProcess(ProcessRow row) =>
        OperatingSystem.IsLinux() && _selectedMoment is null && _openedIncident is null &&
        GroupProcessesBox.IsChecked != true && row.Usage.ProcessId > 1 &&
        row.Usage.ProcessId != Environment.ProcessId && row.State is null or PinnedProcessState.Present;

    private async Task EndProcessAsync(ProcessRow row)
    {
        if (!CanEndProcess(row)) return;
        var cancel = MonitorButton.Create(MonitorIcon.Close, "Cancel");
        cancel.IsCancel = cancel.IsDefault = true;
        var end = MonitorButton.Create(MonitorIcon.Close, "End process", danger: true);
        var dialog = new Window
        {
            Classes = { "monitorDialog" },
            Title = "End process",
            Width = 380,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin = new Thickness(16), Spacing = 14,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"Send a termination signal to {row.Usage.Name} (PID {row.Usage.ProcessId})?",
                        TextWrapping = Avalonia.Media.TextWrapping.Wrap
                    },
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Spacing = 8, Children = { cancel, end }
                    }
                }
            }
        };
        cancel.Click += (_, _) => dialog.Close(false);
        end.Click += (_, _) => dialog.Close(true);
        if (await dialog.ShowDialog<bool>(this) && CanEndProcess(row) &&
            LinuxProcessActions.Terminate(row.Usage.Identity) is { } error)
            await ShowActivityTextAsync("Could not end process", error);
    }

    private RowAction RevealAction(string path, bool inMore) =>
        new("Open file location", async () =>
        {
            try
            {
                if (Path.GetDirectoryName(path) is { } parent && Directory.Exists(parent) &&
                    await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(parent))) return;
                await ShowActivityTextAsync("Open file location", "The containing folder is unavailable.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                await ShowActivityTextAsync("Open file location", ex.Message);
            }
        }, Path.IsPathFullyQualified(path), inMore);

    private void ShowActivityPath(ActivityTab tab, string path)
    {
        if (path.Length == 0) return;
        if (tab == ActivityTab.Connections)
        {
            _connectionView = 1;
            _connectionDrilldown = null;
        }
        NavigateToActivity(tab, path);
    }

    private void ShowActivityProcess(ProcessUsage? process)
    {
        if (process is null) return;
        GroupProcessesBox.IsChecked = false;
        NavigateToActivity(ActivityTab.Process, process.ProcessId.ToString());
        ProcessList.SelectedItem = ProcessList.Items.OfType<ProcessRow>()
            .FirstOrDefault(row => row.Usage.Identity == process.Identity);
    }

    private void NavigateToActivity(ActivityTab tab, string query)
    {
        _switchingActivity = true;
        try { ActivitySearchBox.Text = query; }
        finally { _switchingActivity = false; }

        if (CurrentActivity != tab) MainTabs.SelectedIndex = (int)tab;
        else
        {
            ShowActivityToolbar();
            RefreshActivityRows(tab);
        }
    }

    private static string ActivityDetails(object row) => row switch
    {
        ProcessRow p => $"{p.Usage.Name}\n{p.Subtitle} · CPU {p.Cpu} · GPU {p.Gpu} · Memory {p.Memory} · I/O {p.Io} · Threads {p.Threads}\n{p.Usage.ImagePath}",
        ServiceRow { Worker: { } worker } j => $"{j.Name}\n{j.Subtitle}\n{j.Unit}\nCPU {j.Cpu} · Memory {j.Memory} · I/O {j.Io}\n{worker.ImagePath}",
        ServiceRow j => $"{j.Unit}\n{j.State} · {j.Kind}\n{j.Subtitle}\n{j.Description}\nCPU {j.Cpu} · Memory {j.Memory} · I/O {j.Io}",
        ConnectionRow c => $"{c.Process} · PID {c.Pid}\n{c.Protocol} · {c.Local} → {c.Remote} · {c.State}",
        ConnectionSummary c => $"{c.Name}\n{c.Subtitle}\n{c.Tcp} TCP · {c.Udp} UDP observed endpoints · Last seen {c.LastSeen}\nTCP sent {c.SentRate} · {c.SentTotal} observed\nTCP received {c.ReceivedRate} · {c.ReceivedTotal} observed",
        UsageRow u => $"{u.Name}\n{u.Path}\nCPU time {u.Cpu} · Share {u.Share} · GPU engine time {u.GpuTime} · GPU share {u.GpuShare} · I/O {u.Io}\nProcesses {u.Processes} · Last active {u.LastActive}",
        StartupRow s => $"{s.Name}\n{s.State} · {s.Scope}\n{s.Details}\n{s.Command}\n{s.Path}",
        _ => ""
    };

    private void ClearActivityRows(ListBox list)
    {
        _activitySelections.Remove(list);
        list.ItemsSource = null;
        RefreshActivityActions();
    }

    private void ReplaceActivityRows<T, TKey>(ListBox list, T[] rows, Func<T, TKey> key,
        IEnumerable<T> available) where T : class
    {
        var selected = _activitySelections.GetValueOrDefault(list) as T;
        var visible = selected is null ? null : rows.FirstOrDefault(MatchesSelection);
        var resolved = visible ?? (selected is null ? null : available.FirstOrDefault(MatchesSelection));
        if (resolved is null) _activitySelections.Remove(list);
        else _activitySelections[list] = resolved;

        _replacingActivityRows = true;
        try
        {
            list.ItemsSource = rows;
            list.SelectedItem = visible;
        }
        finally { _replacingActivityRows = false; }
        RefreshActivityActions();

        bool MatchesSelection(T row) => EqualityComparer<TKey>.Default.Equals(key(row), key(selected!));
    }

    private async Task CopyUsageAsync()
    {
        if (Clipboard is not { } clipboard) return;
        var headings = new List<string>();
        if (_usagePeriod != 0 && UsageDatePicker.SelectedDate is { } end)
        {
            var start = end.AddDays(_usagePeriod == 2 ? -6 : 0);
            headings.Add($"Usage · {start:d} – {end:d} · {UsageStatusText.Text}");
        }
        headings.Add("App\tCPU time\tShare\tI/O\tProcesses\tLast active\tGPU engine time\tGPU share\tPath");
        var rows = UsageList.Items.OfType<UsageRow>().Select(row =>
            string.Join('	', row.Name, row.Cpu, row.Share, row.Io, row.Processes, row.LastActive, row.GpuTime, row.GpuShare, row.Path));
        try
        {
            await clipboard.SetTextAsync(string.Join(Environment.NewLine,
                new[] { "App	CPU time	Share	I/O	Processes	Last active	GPU engine time	GPU share	Path" }.Concat(rows)));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            UsageStatusText.Text = $"Could not copy usage: {ex.Message}";
        }
    }

    private Task CopyActivityDetailsAsync(object row) => CopyActivityTextAsync(ActivityDetails(row));

    private async Task CopyActivityTextAsync(string text)
    {
        try
        {
            if (Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            StatusText.Text = $"Could not copy row details: {ex.Message}";
        }
    }

    private async Task ShowActivityTextAsync(string title, string text)
    {
        var close = MonitorButton.Create(MonitorIcon.Close, "Close");
        close.IsDefault = close.IsCancel = true;
        var dialog = new Window
        {
            Classes = { "monitorDialog" },
            Title = title,
            Width = 560,
            Height = 340,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new DockPanel
            {
                Margin = new Thickness(16),
                Children =
                {
                    close,
                    new ScrollViewer
                    {
                        Content = new SelectableTextBlock
                        {
                            Text = text,
                            TextWrapping = Avalonia.Media.TextWrapping.Wrap
                        }
                    }
                }
            }
        };
        DockPanel.SetDock(close, Dock.Bottom);
        close.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
    }
}
