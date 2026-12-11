using Avalonia.Controls;
using Avalonia.Interactivity;

namespace LnxMon;

internal enum GuideDestination { Chart, Process, History, Appearance, Devices, Captures, Hardware }

public partial class HelpWindow : Window
{
    private sealed record GuideTopic(string Title, string Description, GuideDestination Destination)
    {
        public string ActionName => $"Show {Title}";
    }

    private sealed record ShortcutRow(string Action, string Keys);
    private sealed record ShortcutGroup(string Title, ShortcutRow[] Rows);

    public HelpWindow() : this(shortcuts: false) { }

    internal HelpWindow(bool shortcuts, string globalShortcut = "Unavailable")
    {
        InitializeComponent();
        Title = Heading.Text = shortcuts ? "Keyboard shortcuts" : "LnxMon Guide";
        GuideTopics.IsVisible = !shortcuts;
        ShortcutGroups.IsVisible = shortcuts;
        if (shortcuts)
        {
            ShortcutGroups.ItemsSource = new ShortcutGroup[]
            {
                new("Global", [new("Show or hide LnxMon", globalShortcut)]),
                new("Main window", [
                    new("Open Guide", "F1"), new("Open History", "F7"),
                    new("Pause or resume the chart", "F8"), new("Search the current table", "Ctrl+F"),
                    new("Open an incident", "Ctrl+O"), new("Export CSV", "Ctrl+E"), new("Open Preferences", "Ctrl+P"),
                    new("Open Hardware Info", "Ctrl+Shift+I"), new("Toggle Compact view", "Ctrl+Alt+M"),
                    new("Next or previous activity tab", "Ctrl+Tab / Ctrl+Shift+Tab"),
                    new("Clear focused search or return to Live", "Esc"),
                    new("Return from Compact to Full view", "Esc")
                ]),
                new("History", [new("Open an incident", "Ctrl+O"), new("Save an incident", "Ctrl+S"), new("Close History", "Esc"),
                    new("Step events on the focused timeline", "Ctrl+Left / Ctrl+Right")]),
                new("Focused chart", [
                    new("Step samples", "Left / Right"), new("Earliest visible sample", "Home"),
                    new("Return to Live", "End"), new("Step capture markers", "Ctrl+Left / Ctrl+Right")
                ]),
                new("Preferences", [new("Next or previous section", "Ctrl+Tab / Ctrl+Shift+Tab")]),
                new("Activity tables", [
                    new("Move selection", "Up / Down"), new("Open selected row’s context menu", "Shift+F10")
                ])
            };
        }
        else
        {
            GuideTopics.ItemsSource = new GuideTopic[]
            {
                new("Read the live chart", "Choose a layout, use the cog to select resources, and pick a range. Pause holds the displayed chart while monitoring continues.", GuideDestination.Chart),
                new("Investigate activity", "Search or filter the active table. Select a row to see its actions, or right-click it to open its context menu.", GuideDestination.Process),
                new("Review History and Trends", "Inspect recent observations, open or save incidents, or switch to Trends for minute summaries.", GuideDestination.History),
                new("Customize appearance", "Preview a theme, a chart palette, or a gauge style before saving. The custom palette library accepts MacMon and WinMon palette files.", GuideDestination.Appearance),
                new("Choose monitored devices", "Select the disks and network interface in Preferences. Set the second disk to None to monitor one disk.", GuideDestination.Devices),
                new("Set up automatic captures", "Enable rules that save incidents after a resource stays above its threshold for the specified number of samples.", GuideDestination.Captures),
                new("Inspect hardware", "See the system and the available processor, memory, graphics, storage, and network readings.", GuideDestination.Hardware)
            };
        }
        CloseButton.Click += (_, _) => Close();
    }

    private void OnShowTopic(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: GuideTopic topic }) Close(topic.Destination);
    }
}
