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
    private readonly Dictionary<string, ComboBox> _activitySortBoxes = new(StringComparer.Ordinal);
    private readonly Dictionary<ActivityTab, (ListBox Rows, Action Refresh)> _activityViews = [];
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
        _activityViews.Add(ActivityTab.Process, (ProcessList, ShowProcesses));
        _activityViews.Add(ActivityTab.Jobs, (ServicesList, ShowServices));
        _activityViews.Add(ActivityTab.Connections, (ConnectionSummaryList, ShowConnections));
        _activityViews.Add(ActivityTab.Usage, (UsageList, ShowUsage));
        _activityViews.Add(ActivityTab.Startup, (StartupList, ShowStartup));
        _activitySortBoxes.Add("process", ProcessSortBox);
        _activitySortBoxes.Add("jobs", JobSortBox);
        _activitySortBoxes.Add("connections", ConnectionSortBox);
        _activitySortBoxes.Add("endpoints", EndpointSortBox);
        _activitySortBoxes.Add("usage", UsageSortBox);
        _activitySortBoxes.Add("startup", StartupSortBox);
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
        foreach (var sort in _activitySortBoxes.Values)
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
        if (_activityViews.TryGetValue(tab, out var view)) view.Refresh();
    }

    private ListBox ActiveActivityList
    {
        get
        {
            var tab = CurrentActivity;
            if (tab == ActivityTab.Connections && _connectionView == 2) return ConnectionsList;
            return _activityViews.TryGetValue(tab, out var view) ? view.Rows : StartupList;
        }
    }

    private sealed record RowAction(string Label, Action Invoke, bool Enabled = true, bool InMore = false);

    private void OnActivityContextRequested(object? sender, ContextRequestedEventArgs args)
    {
        if (sender is not ListBox list || list != ActiveActivityList) return;
        if (SelectActivityContextRow(list, args) is not { } selected) return;

        var placement = args.TryGetPosition(list, out _) ? PlacementMode.Pointer : PlacementMode.Bottom;
        CreateActivityContextMenu(selected, placement).Open(list);
        args.Handled = true;
    }

    private object? SelectActivityContextRow(ListBox list, ContextRequestedEventArgs args)
    {
        var origin = args.Source as Visual;
        var container = FindActivityRowContainer(origin);
        if (ActivityRowInList(list, container) is { } row)
            list.SelectedItem = row;
        else if (args.TryGetPosition(list, out _))
            return null;

        return list.SelectedItem ?? SelectedActivityRow;
    }

    private static object? ActivityRowInList(ListBox list, ListBoxItem? container) =>
        container?.DataContext is { } row && list.Items.Contains(row) ? row : null;

    private static ListBoxItem? FindActivityRowContainer(Visual? origin) =>
        origin as ListBoxItem ?? origin?.FindAncestorOfType<ListBoxItem>();

    private ContextMenu CreateActivityContextMenu(object selected, PlacementMode placement) => new()
    {
        Placement = placement,
        ItemsSource = ActivityActions(selected).Select(CreateActivityMenuItem).ToArray()
    };

    private static MenuItem CreateActivityMenuItem(RowAction action)
    {
        var item = new MenuItem { Header = action.Label, IsEnabled = action.Enabled };
        item.Click += (_, _) => action.Invoke();
        return item;
    }

    private void RefreshActivityActions()
    {
        if (_replacingActivityRows || ActivitySelectionText is null) return;
        var row = SelectedActivityRow;
        UpdateActivitySelection(row);
        RebuildActivityActions(row is null ? [] : ActivityActions(row));
    }

    private void UpdateActivitySelection(object? row)
    {
        var details = row is null ? [] : ActivityDetails(row).Split('\n', 3);
        ActivitySelectionTitle.Text = row is null ? ActivitySelectionPrompt() : details[0];
        ActivitySelectionText.Text = ActivitySelectionSubtitle(row, details);
        ActivitySelectionText.IsVisible = !string.IsNullOrEmpty(ActivitySelectionText.Text);
        ActivitySelectionState.Text = ActivityRowState(row);
        ActivitySelectionStateBadge.IsVisible = !_activityActionsCollapsed && row is ProcessRow;
    }

    private string ActivitySelectionPrompt() => CurrentActivity switch
    {
        ActivityTab.Process => "Select a process",
        ActivityTab.Jobs => "Select a job",
        ActivityTab.Connections => _connectionEmptyMessage ?? "Select a connection",
        ActivityTab.Usage => "Select a usage entry",
        _ => "Select a startup entry"
    };

    private static string? ActivitySelectionSubtitle(object? row, string[] details) => row switch
    {
        ProcessRow process => process.Subtitle,
        ServiceRow service => $"{service.State} · {service.Subtitle}",
        ConnectionSummary connection => $"{connection.Subtitle} · {connection.Tcp} TCP · {connection.Udp} UDP",
        _ => details.ElementAtOrDefault(1)
    };

    private string ActivityRowState(object? row)
    {
        if (row is not ProcessRow process) return "";
        if (process.State is { } state && state != PinnedProcessState.Present) return state.ToString();
        return _selectedMoment is null ? "Live" : "Capture";
    }

    private void RebuildActivityActions(RowAction[] actions)
    {
        var signature = actions.Select(action => (action.Label, action.Enabled, action.InMore)).ToArray();
        if (_displayedActions.SequenceEqual(signature)) return;

        _displayedActions = signature;
        ActivityActionButtons.Children.Clear();
        var more = new MenuFlyout { Placement = PlacementMode.Top };
        for (var index = 0; index < actions.Length; index++)
        {
            var action = actions[index];
            if (action.InMore)
                AddOverflowActivityAction(more, action, index);
            else
                AddInlineActivityAction(action, index);
        }
        ArrangeActivityActions();
    }

    private void AddOverflowActivityAction(MenuFlyout more, RowAction action, int index)
    {
        if (more.Items.Count == 0)
        {
            var moreButton = MakeActivityButton("More ▾");
            moreButton.Flyout = more;
            ActivityActionButtons.Children.Add(moreButton);
        }
        var item = new MenuItem { Header = action.Label, IsEnabled = action.Enabled };
        item.Click += (_, _) => InvokeDisplayedAction(index);
        more.Items.Add(item);
    }

    private void AddInlineActivityAction(RowAction action, int index)
    {
        if (action.Label == "End process…")
            ActivityActionButtons.Children.Add(new Border { Classes = { "activityActionDivider" } });
        var button = MakeActivityButton(action.Label);
        button.IsEnabled = action.Enabled;
        button.Click += (_, _) => InvokeDisplayedAction(index);
        ActivityActionButtons.Children.Add(button);
    }

    private static readonly Dictionary<string, MonitorIcon> ActivityIcons = new(StringComparer.Ordinal)
    {
        ["Properties"] = MonitorIcon.Information,
        ["Copy details"] = MonitorIcon.Copy,
        ["More ▾"] = MonitorIcon.More,
        ["End process…"] = MonitorIcon.Close,
        ["Start"] = MonitorIcon.Play,
        ["Stop"] = MonitorIcon.Stop,
        ["Restart"] = MonitorIcon.Refresh,
        ["Open file location"] = MonitorIcon.Open,
        ["Endpoints"] = MonitorIcon.Network,
        ["Show in Processes"] = MonitorIcon.Information,
    };

    private static Button MakeActivityButton(string label)
    {
        var icon = ActivityIcons.GetValueOrDefault(label, MonitorIcon.None);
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

    private (ComboBox Box, int Index)? SortTarget(string? tag)
    {
        var parts = tag?.Split(':', 2);
        return parts is { Length: 2 } && int.TryParse(parts[1], out var index) && _activitySortBoxes.TryGetValue(parts[0], out var box)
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
        try { await AnimateActivityActionsAsync(collapsing); }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        finally
        {
            ActivityActionsLayout.RenderTransform = null;
            _animatingActivityActions = false;
        }
    }

    private async Task AnimateActivityActionsAsync(bool collapsing)
    {
        if (collapsing) await SlideActivityActionsAsync(0, ActivityActionsLayout.Bounds.Height, 140);
        if (_stopping.IsCancellationRequested) return;

        _activityActionsCollapsed = collapsing;
        UpdateActivityActionLayout();
        SavePreferences();
        RestoreExpandedActionFocus(collapsing);
        await SlideActivityActionsAsync(collapsing ? 26 : 54, 0, collapsing ? 100 : 140);
    }

    private void RestoreExpandedActionFocus(bool collapsing)
    {
        if (!collapsing && ToggleActivityActions.IsFocused)
            ActivityActionButtons.Children.OfType<Button>().FirstOrDefault(button => button.IsEnabled)?.Focus();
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
        return [details, copy, .. RowSpecificActions(row)];
    }

    private RowAction[] RowSpecificActions(object row)
    {
        if (row is ProcessRow process) return ProcessActions(process);
        if (row is ServiceRow service) return ServiceActions(service);
        if (row is ConnectionSummary summary) return ConnectionSummaryActions(summary);
        return OtherRowActions(row);
    }

    private RowAction[] OtherRowActions(object row) => row switch
    {
        ConnectionRow endpoint => [ShowProcessAction(endpoint.Owner)],
        UsageRow usage =>
        [
            RevealAction(usage.Path, inMore: false),
            new("Show in Processes", () => ShowActivityPath(ActivityTab.Process, usage.Path), usage.Path.Length > 0, InMore: true)
        ],
        StartupRow startup =>
        [
            RevealAction(startup.Path, inMore: false),
            new("Copy command", async () => await CopyActivityTextAsync(startup.Command), Clipboard is not null && startup.Command.Length > 0, InMore: true)
        ],
        _ => []
    };

    private RowAction[] ProcessActions(ProcessRow process)
    {
        var path = process.Usage.ImagePath;
        return
        [
            new(PinActionLabel(process.Pinned), () => ToggleProcessPin(process), InMore: true),
            new("Show in Connections", () => ShowActivityPath(ActivityTab.Connections, path), CanShowProcessConnections(path), InMore: true),
            new("Show in Usage", () => ShowActivityPath(ActivityTab.Usage, path), path.Length > 0, InMore: true),
            RevealAction(path, inMore: true),
            new("End process…", async () => await EndProcessAsync(process), CanEndProcess(process))
        ];
    }

    private bool CanShowProcessConnections(string path) =>
        (_openedIncident is null || _openedConnections.Length > 0) && path.Length > 0;

    private RowAction[] ConnectionSummaryActions(ConnectionSummary summary) =>
    [
        ShowProcessAction(summary.Owner),
        new("Endpoints", () => OpenConnectionEndpoints(summary)),
        new(PinActionLabel(summary.Pinned), () => ToggleConnectionPin(summary), summary.CanPin, InMore: true)
    ];

    private RowAction[] ServiceActions(ServiceRow service)
    {
        if (service.Worker is { } worker) return [ShowProcessAction(worker)];
        if (service.Service is null) return [];

        return
        [
            SystemdAction("Start", LinuxServiceAction.Start, service),
            SystemdAction("Stop", LinuxServiceAction.Stop, service),
            SystemdAction("Restart", LinuxServiceAction.Restart, service),
            new(PinActionLabel(service.Pinned), () => ToggleServicePin(service), InMore: true),
            new(service.Expanded ? "Collapse workers" : "Expand workers", () => ToggleServiceWorkers(service), service.HasWorkers, InMore: true),
            ShowProcessAction(service.Process, inMore: true)
        ];
    }

    private RowAction ShowProcessAction(ProcessUsage? process, bool inMore = false) =>
        new("Show in Processes", () => ShowActivityProcess(process), process is not null, InMore: inMore);

    private RowAction SystemdAction(string label, LinuxServiceAction action, ServiceRow service) =>
        new(label, async () => await RunServiceActionAsync(action, service), CanControlService(service));

    private static string PinActionLabel(bool pinned) => pinned ? "Unpin" : "Pin";

    private bool CanEndProcess(ProcessRow row) =>
        OperatingSystem.IsLinux() && IsLiveIndividualProcessView() && CanEndProcessRow(row);

    private bool IsLiveIndividualProcessView() =>
        _selectedMoment is null && _openedIncident is null && GroupProcessesBox.IsChecked != true;

    private static bool CanEndProcessRow(ProcessRow row) =>
        row.Usage.ProcessId > 1 && row.Usage.ProcessId != Environment.ProcessId &&
        row.State is null or PinnedProcessState.Present;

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
        new("Open file location", async () => await RevealFolderAsync(path), Path.IsPathFullyQualified(path), inMore);

    private async Task RevealFolderAsync(string path)
    {
        try
        {
            if (await TryOpenContainingFolderAsync(path)) return;
            await ShowActivityTextAsync("Open file location", "The containing folder is unavailable.");
        }
        catch (Exception ex) when (IsRevealFolderError(ex))
        {
            await ShowActivityTextAsync("Open file location", ex.Message);
        }
    }

    private async Task<bool> TryOpenContainingFolderAsync(string path) =>
        Path.GetDirectoryName(path) is { } parent && Directory.Exists(parent) &&
        await Launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(parent));

    private static bool IsRevealFolderError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidOperationException;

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
        ServiceRow job => ServiceDetails(job),
        UsageRow u => $"{u.Name}\n{u.Path}\nCPU time {u.Cpu} · Share {u.Share} · GPU engine time {u.GpuTime} · GPU share {u.GpuShare} · I/O {u.Io}\nProcesses {u.Processes} · Last active {u.LastActive}",
        StartupRow s => $"{s.Name}\n{s.State} · {s.Scope}\n{s.Details}\n{s.Command}\n{s.Path}",
        _ => ConnectionDetails(row)
    };

    private static string ServiceDetails(ServiceRow row) => row switch
    {
        ServiceRow { Worker: { } worker } j => $"{j.Name}\n{j.Subtitle}\n{j.Unit}\nCPU {j.Cpu} · Memory {j.Memory} · I/O {j.Io}\n{worker.ImagePath}",
        var j => $"{j.Unit}\n{j.State} · {j.Kind}\n{j.Subtitle}\n{j.Description}\nCPU {j.Cpu} · Memory {j.Memory} · I/O {j.Io}",
    };

    private static string ConnectionDetails(object row) => row switch
    {
        ConnectionRow c => $"{c.Process} · PID {c.Pid}\n{c.Protocol} · {c.Local} → {c.Remote} · {c.State}",
        ConnectionSummary c => $"{c.Name}\n{c.Subtitle}\n{c.Tcp} TCP · {c.Udp} UDP observed endpoints · Last seen {c.LastSeen}\nTCP sent {c.SentRate} · {c.SentTotal} observed\nTCP received {c.ReceivedRate} · {c.ReceivedTotal} observed",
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
        try
        {
            await clipboard.SetTextAsync(UsageClipboardText());
        }
        catch (Exception ex) when (IsClipboardError(ex))
        {
            UsageStatusText.Text = $"Could not copy usage: {ex.Message}";
        }
    }

    private string UsageClipboardText()
    {
        const string header = "App\tCPU time\tShare\tI/O\tProcesses\tLast active\tGPU engine time\tGPU share\tPath";
        var rows = UsageList.Items.OfType<UsageRow>().Select(row =>
            string.Join('\t', row.Name, row.Cpu, row.Share, row.Io, row.Processes, row.LastActive, row.GpuTime, row.GpuShare, row.Path));
        return string.Join(Environment.NewLine, rows.Prepend(header));
    }

    private Task CopyActivityDetailsAsync(object row) => CopyActivityTextAsync(ActivityDetails(row));

    private async Task CopyActivityTextAsync(string text)
    {
        try
        {
            if (Clipboard is { } clipboard) await clipboard.SetTextAsync(text);
        }
        catch (Exception ex) when (IsClipboardError(ex))
        {
            StatusText.Text = $"Could not copy row details: {ex.Message}";
        }
    }

    private static bool IsClipboardError(Exception error) =>
        error is IOException or InvalidOperationException or TimeoutException;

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
