using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;

namespace LnxMon;

public enum ActivityColumns { Process, Jobs, Connections, Endpoints, Usage, Startup }

public sealed class ActivityTableGrid : Grid
{
    private const double Inset = 8;

    public static readonly StyledProperty<ActivityColumns> LayoutProperty =
        AvaloniaProperty.Register<ActivityTableGrid, ActivityColumns>(nameof(Layout));
    public static readonly StyledProperty<ListBox?> RowsProperty =
        AvaloniaProperty.Register<ActivityTableGrid, ListBox?>(nameof(Rows));

    private ListBox? _rows;
    private ScrollViewer? _scrollViewer;

    public ActivityTableGrid()
    {
        Margin = new Thickness(Inset, 0);
        ApplyColumns();
    }

    public ActivityColumns Layout
    {
        get => GetValue(LayoutProperty);
        set => SetValue(LayoutProperty, value);
    }

    public ListBox? Rows
    {
        get => GetValue(RowsProperty);
        set => SetValue(RowsProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == LayoutProperty) ApplyColumns();
        if (change.Property == RowsProperty && this.IsAttachedToVisualTree()) ObserveRows(Rows);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ObserveRows(Rows);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ObserveRows(null);
        base.OnDetachedFromVisualTree(e);
    }

    private static readonly Dictionary<ActivityColumns, (string Widths, int Spacing)> ColumnLayouts = new()
    {
        [ActivityColumns.Jobs] = ("35,*,100,95,62,80,77", 5),
        [ActivityColumns.Connections] = ("29,*,72,72,32,32,67,88,88", 4),
        [ActivityColumns.Endpoints] = ("1.1*,70,1.4*,1.4*,110", 8),
        [ActivityColumns.Usage] = ("*,85,53,78,75,99,71,64", 6),
        [ActivityColumns.Startup] = ("1.2*,105,95,1.5*", 8)
    };

    private void ApplyColumns()
    {
        var (widths, spacing) = ColumnLayouts.GetValueOrDefault(Layout, ("36,*,78,59,78,78,56,58", 6));
        ColumnDefinitions = new ColumnDefinitions(widths);
        ColumnSpacing = spacing;
    }

    private void ObserveRows(ListBox? rows)
    {
        if (_rows is not null) _rows.PropertyChanged -= OnRowsPropertyChanged;
        _rows = rows;
        if (_rows is not null) _rows.PropertyChanged += OnRowsPropertyChanged;
        ObserveScrollViewer();
    }

    private void OnRowsPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == ListBox.ScrollProperty) ObserveScrollViewer();
    }

    private void ObserveScrollViewer()
    {
        if (_scrollViewer is not null) _scrollViewer.PropertyChanged -= OnScrollPropertyChanged;
        _scrollViewer = _rows?.Scroll as ScrollViewer;
        if (_scrollViewer is not null) _scrollViewer.PropertyChanged += OnScrollPropertyChanged;
        AlignToViewport();
    }

    private void OnScrollPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == ScrollViewer.ViewportProperty) AlignToViewport();
    }

    private void AlignToViewport()
    {
        var width = _scrollViewer?.Viewport.Width ?? 0;
        HorizontalAlignment = width > 2 * Inset ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        Width = width > 2 * Inset ? width - 2 * Inset : double.NaN;
    }
}
