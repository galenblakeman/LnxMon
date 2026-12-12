using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace LnxMon;

public partial class DialogTitleBar : UserControl
{
    public DialogTitleBar() => InitializeComponent();

    private void OnTitlePressed(object? sender, PointerPressedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window window ||
            !e.GetCurrentPoint(window).Properties.IsLeftButtonPressed) return;

        if (CanToggleMaximize(window, e.ClickCount))
            window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        else
            window.BeginMoveDrag(e);
        e.Handled = true;
    }

    private static bool CanToggleMaximize(Window window, int clickCount) =>
        clickCount == 2 && window.CanResize && window.CanMaximize;

    private void OnClose(object? sender, RoutedEventArgs e) => (TopLevel.GetTopLevel(this) as Window)?.Close();
}
