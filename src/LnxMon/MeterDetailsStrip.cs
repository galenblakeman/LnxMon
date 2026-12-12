using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;

namespace LnxMon;

public sealed class MeterDetailsStrip : StackPanel
{
    internal const double ExpandedHeight = 72;
    private readonly Border _viewport = new() { Height = 0, ClipToBounds = true, IsVisible = false };
    private readonly UniformGrid _columns = new() { Columns = 5, Height = ExpandedHeight, VerticalAlignment = VerticalAlignment.Top };
    private readonly Border _grip;
    private readonly Border[] _cells = new Border[6];
    private readonly (TextBlock Label, TextBlock Value, Grid Row)[,] _readouts = new (TextBlock, TextBlock, Grid)[6, 3];
    private IPointer? _pointer;
    private double _startY;
    private double _startHeight;
    private bool _moved;

    internal double DetailsHeight => _viewport.Height;
    internal event Action<double, bool>? HeightRequested;

    public MeterDetailsStrip()
    {
        for (var column = 0; column < _cells.Length; column++)
        {
            var rows = new StackPanel();
            for (var index = 0; index < 3; index++)
            {
                var label = new TextBlock { FontSize = 11, Opacity = 0.78, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
                var value = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextAlignment = Avalonia.Media.TextAlignment.Right, TextTrimming = TextTrimming.CharacterEllipsis };
                var row = new Grid { Height = 24, ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 4 };
                Grid.SetColumn(value, 1);
                row.Children.Add(label);
                row.Children.Add(value);
                rows.Children.Add(row);
                _readouts[column, index] = (label, value, row);
            }

            var cell = new Border { Child = rows, Padding = new Thickness(6, 0), BorderThickness = new Thickness(0, 0, column == 5 ? 0 : 1, 0) };
            cell[!Border.BorderBrushProperty] = new DynamicResourceExtension("MonitorDivider");
            _cells[column] = cell;
            _columns.Children.Add(cell);
        }
        SetSecondDisk(false);
        _viewport.Child = _columns;
        Children.Add(_viewport);

        var line = new Border { Width = 32, Height = 3, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        line[!Border.BackgroundProperty] = new DynamicResourceExtension("MonitorDivider");
        _grip = new Border
        {
            Child = line, Height = 14, Focusable = true, Background = Avalonia.Media.Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.SizeNorthSouth)
        };
        AutomationProperties.SetName(_grip, "Meter details");
        ToolTip.SetTip(_grip, "Drag or click to show or hide meter details");
        _grip.GotFocus += (_, _) => line[!Border.BackgroundProperty] = new DynamicResourceExtension("MonitorText");
        _grip.LostFocus += (_, _) => line[!Border.BackgroundProperty] = new DynamicResourceExtension("MonitorDivider");
        _grip.PointerPressed += OnPressed;
        _grip.PointerMoved += OnMoved;
        _grip.PointerReleased += OnReleased;
        _grip.PointerCaptureLost += (_, _) =>
        {
            if (_pointer is null) return;
            _pointer = null;
            Request(_startHeight, true);
        };
        _grip.KeyDown += OnKeyDown;
        Children.Add(_grip);
    }

    internal void SetSecondDisk(bool enabled)
    {
        _columns.Columns = enabled ? 6 : 5;
        _cells[3].IsVisible = enabled;
    }

    internal void ShowHeight(double height)
    {
        _viewport.IsVisible = height > 0;
        _viewport.Height = height;
    }

    internal void SetRow(int column, int index, string label, string value, string? tip = null)
    {
        var row = _readouts[column, index];
        row.Label.Text = label;
        row.Value.Text = value;
        ToolTip.SetTip(row.Row, tip ?? $"{label}: {value}");
    }

    private double PointerY(PointerEventArgs args) => args.GetPosition(TopLevel.GetTopLevel(this)).Y;

    private void OnPressed(object? sender, PointerPressedEventArgs args)
    {
        if (!args.GetCurrentPoint(_grip).Properties.IsLeftButtonPressed) return;
        _startY = PointerY(args);
        _startHeight = DetailsHeight;
        _moved = false;
        _pointer = args.Pointer;
        _grip.Focus();
        args.Pointer.Capture(_grip);
        args.Handled = true;
    }

    private void OnMoved(object? sender, PointerEventArgs args)
    {
        if (_pointer != args.Pointer) return;
        var delta = PointerY(args) - _startY;
        _moved |= Math.Abs(delta) >= 3;
        if (_moved) Request(_startHeight + delta, false);
        args.Handled = true;
    }

    private void OnReleased(object? sender, PointerReleasedEventArgs args)
    {
        if (_pointer != args.Pointer) return;
        _pointer = null;
        args.Pointer.Capture(null);
        Request((_moved ? DetailsHeight >= ExpandedHeight / 2 : _startHeight == 0) ? ExpandedHeight : 0, true);
        args.Handled = true;
    }

    private void OnKeyDown(object? sender, KeyEventArgs args)
    {
        var height = args.Key is Key.Space or Key.Enter
            ? (DetailsHeight == 0 ? ExpandedHeight : 0)
            : EndpointHeight(args.Key);
        if (height < 0) return;
        Request(height, true);
        args.Handled = true;
    }

    private static double EndpointHeight(Key key) => key switch
    {
        Key.Up or Key.Home => 0,
        Key.Down or Key.End => ExpandedHeight,
        _ => -1
    };

    private void Request(double height, bool settled) => HeightRequested?.Invoke(Math.Clamp(height, 0, ExpandedHeight), settled);
}
