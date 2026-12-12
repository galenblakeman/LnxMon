using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Input;
using MonCore.Monitoring;
using Avalonia.Media;

namespace LnxMon;

/// <summary>Shared dashboard and preview layout for resource meter styles.</summary>
public sealed class MeterGauge : Border
{
    public static readonly StyledProperty<string> TitleProperty =
        AvaloniaProperty.Register<MeterGauge, string>(nameof(Title), "");
    public static readonly StyledProperty<IBrush?> AccentProperty =
        AvaloniaProperty.Register<MeterGauge, IBrush?>(nameof(Accent));

    private readonly TextBlock _name = new() { FontSize = 14, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _peak = new() { FontSize = 10, Opacity = 0.82, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _value = new() { FontWeight = FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _detail = new() { VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ResourceGauge _marks = new() { IsHitTestVisible = false };
    private readonly Grid _layout = new() { RowSpacing = 2, ColumnSpacing = 6 };
    private readonly Grid _heading = new() { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 2 };
    private readonly ContentControl _peakIcon = new()
    {
        Content = MonitorButton.Label(MonitorIcon.Peak, iconSize: 11),
        VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
        IsVisible = false
    };
    private readonly Run _number = new();
    private readonly Run _unit = new();
    private GaugePresentation _style;
    private bool _compact;
    private string _reading = "—";
    private string _numberText = "—";
    private string _unitText = "";
    private string? _peakLabel;
    private MeterPeak? _lastPeak;
    private MonitorSample? _lastSample;
    private MeterToolTip? _toolTip;
    private Func<MonitorSample, MeterDetails>? _detailsProvider;

    public string Title { get => GetValue(TitleProperty); set => SetValue(TitleProperty, value); }
    public IBrush? Accent { get => GetValue(AccentProperty); set => SetValue(AccentProperty, value); }

    public MeterGauge()
    {
        Height = 98;
        Background = Brushes.Transparent;
        Padding = new Thickness(6, 0);
        _value.Inlines = new InlineCollection { _number, _unit };
        Grid.SetColumn(_peakIcon, 1);
        Grid.SetColumn(_peak, 2);
        _heading.Children.Add(_name);
        _heading.Children.Add(_peakIcon);
        _heading.Children.Add(_peak);
        Child = _layout;
        SizeChanged += (_, _) => FitReadout();
        BuildLayout();
        Update(null, null, "—", "", null, null);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TitleProperty)
        {
            _name.Text = Title;
            FitPeak();
        }
        if (change.Property == AccentProperty) _marks.Accent = _name.Foreground = _value.Foreground = Accent;
    }

    internal void SetPresentation(GaugePresentation style, bool compact)
    {
        if (_style == style && _compact == compact) return;
        _style = style;
        _compact = compact;
        _marks.SetPresentation(style);
        BuildLayout();
        FitReadout();
    }

    internal void Update(double? fraction, double? peakFraction, string value, string detail, string? peakLabel, MeterPeak? peak, MonitorSample? sample = null)
    {
        _marks.SetValue(fraction, peakFraction);
        UpdateReading(value);
        _detail.Text = detail;
        UpdatePeakLabel(peakLabel);
        _lastPeak = peak;
        _lastSample = sample;
        AutomationProperties.SetName(this, ReadingDescription(value, detail, peak));
        if (_toolTip is not null && ToolTip.GetIsOpen(this)) RefreshDetails();
    }

    private void UpdateReading(string value)
    {
        if (_reading == value) return;

        _reading = value;
        var separator = ReadoutSeparator(value);
        _numberText = separator < 0 ? value : value[..separator];
        _unitText = separator < 0 ? "" : " " + value[separator..].Trim();
        FitReadout();
    }

    private static int ReadoutSeparator(string value)
    {
        var space = value.LastIndexOf(' ');
        return space >= 0 ? space : value.EndsWith('%') ? value.Length - 1 : -1;
    }

    private void UpdatePeakLabel(string? peakLabel)
    {
        if (_peakLabel == peakLabel) return;
        _peakLabel = peakLabel;
        FitPeak();
    }

    private string ReadingDescription(string value, string detail, MeterPeak? peak) =>
        $"{Title}: {value}" + (detail.Length == 0 ? "" : $" · {detail}") +
        (peak is null ? "" : $" · Peak over {peak.Minutes} min: {peak.Reading}");

    internal void EnableDetails(string definition, Func<MonitorSample, MeterDetails> provider)
    {
        _detailsProvider = provider;
        _toolTip = new MeterToolTip(definition);
        Focusable = true;
        ToolTip.SetTip(this, _toolTip);
        ToolTip.SetShowDelay(this, 350);
        ToolTip.SetPlacement(this, PlacementMode.Bottom);
        ToolTip.AddToolTipOpeningHandler(this, (_, _) => RefreshDetails());
        GotFocus += (_, args) =>
        {
            if (args.NavigationMethod is not (NavigationMethod.Tab or NavigationMethod.Directional)) return;
            RefreshDetails();
            ToolTip.SetIsOpen(this, true);
        };
        LostFocus += (_, _) => ToolTip.SetIsOpen(this, false);
        KeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape || !ToolTip.GetIsOpen(this)) return;
            ToolTip.SetIsOpen(this, false);
            args.Handled = true;
        };
    }

    private void RefreshDetails()
    {
        var details = _lastSample is { IsGap: false } sample && _detailsProvider is not null
            ? _detailsProvider(sample) : new MeterDetails(null, []);
        _toolTip?.Show(Title, Accent, _reading, details, _lastPeak);
    }

    private sealed record GaugeLayout(string Rows, int ValueRow, int? MarkRow, int TextColumn = 0, int MarkSpan = 1);

    private static readonly GaugeLayout StandardLayout = new("20,*,23", 1, 1);
    private static readonly GaugeLayout ArcLayout = new("20,*,17", 1, 1);
    private static readonly GaugeLayout LowerBarLayout = new("20,*,19,8", 1, 3);
    private static readonly Dictionary<GaugePresentation, GaugeLayout> Layouts = new()
    {
        [GaugePresentation.Bowl] = ArcLayout,
        [GaugePresentation.SegmentedArc] = ArcLayout,
        [GaugePresentation.Needle] = new("20,*,23,17", 2, 1),
        [GaugePresentation.LeftBar] = new("20,*,23", 1, 0, TextColumn: 1, MarkSpan: 3),
        [GaugePresentation.BottomBar] = LowerBarLayout,
        [GaugePresentation.SegmentedBar] = LowerBarLayout,
        [GaugePresentation.None] = new("20,*,23", 1, null)
    };

    private void BuildLayout()
    {
        _layout.Children.Clear();
        var layout = Layouts.GetValueOrDefault(_style, StandardLayout);
        _layout.ColumnDefinitions = new ColumnDefinitions(layout.TextColumn == 0 ? "*" : "18,*");
        _layout.RowDefinitions = new RowDefinitions(layout.Rows);
        ApplyTextAlignment();
        Add(_heading, 0, layout.TextColumn);
        if (layout.MarkRow is { } markRow)
        {
            Add(_marks, markRow, 0);
            Grid.SetRowSpan(_marks, layout.MarkSpan);
        }
        Add(_value, layout.ValueRow, layout.TextColumn);
        Add(_detail, layout.ValueRow + 1, layout.TextColumn);
    }

    private void ApplyTextAlignment()
    {
        var arc = _style.IsArc();
        var dropValue = arc && _style != GaugePresentation.Needle;
        _value.HorizontalAlignment = arc ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        ApplyValueVerticalAlignment(dropValue);
        _detail.TextAlignment = arc ? TextAlignment.Center : TextAlignment.Left;
        _detail.FontSize = DetailFontSize(arc);
    }

    private void ApplyValueVerticalAlignment(bool dropValue)
    {
        _value.VerticalAlignment = dropValue ? VerticalAlignment.Bottom : VerticalAlignment.Center;
        _value.Margin = dropValue ? new Thickness(0, 0, 0, 4) : default;
    }

    private int DetailFontSize(bool arc) => _compact ? 11 : arc ? 12 : 13;

    private void Add(Control control, int row, int column)
    {
        Grid.SetRow(control, row);
        Grid.SetColumn(control, column);
        _layout.Children.Add(control);
    }

    private void FitReadout()
    {
        var width = Bounds.Width - Padding.Left - Padding.Right;
        var available = width - (_style == GaugePresentation.LeftBar ? 24 : 0);
        var size = ReadoutFontSize(width);
        const double unitSize = 13;
        var scale = ReadoutScale(available, size, unitSize);
        _number.Text = _numberText;
        _number.FontSize = size * scale;
        _unit.Text = _unitText;
        _unit.FontSize = unitSize * scale;
        FitPeak();
    }

    private int ReadoutFontSize(double width) => _compact ? 20 : _style.IsArc() || width < 145 ? 22 : 27;

    private double ReadoutScale(double available, double size, double unitSize)
    {
        if (!(available > 0)) return 1d;

        var face = new Typeface(_value.FontFamily, _value.FontStyle, _value.FontWeight);
        double Width(string text, double fontSize) => new FormattedText(text, CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight, face, fontSize, Accent ?? Brushes.Gray).Width;
        var desired = Width(_numberText, size) + Width(_unitText, unitSize);
        return desired > 0 ? Math.Min(1, available / desired) : 1d;
    }

    private void FitPeak()
    {
        _peakIcon.IsVisible = _style.IsArc() && _peakLabel is not null;
        _peak.IsVisible = _peakIcon.IsVisible;
        if (!_peak.IsVisible) return;

        var width = Bounds.Width - Padding.Left - Padding.Right;
        var title = new FormattedText(Title, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            new Typeface(_name.FontFamily), _name.FontSize, Accent ?? Brushes.Gray).Width;
        _peak.MaxWidth = Math.Max(8, Math.Min(width * 0.48, width - title - 17));
        _peak.FontSize = width < 114 ? 9 : 10;
        _peak.Text = PeakText(_peakLabel!, _peak.MaxWidth);
    }

    private static string PeakText(string label, double width)
    {
        var text = label.Replace(" ", "", StringComparison.Ordinal);
        if (!(width < 43)) return text;

        return text.Replace("KiB/s", "K", StringComparison.Ordinal)
            .Replace("MiB/s", "M", StringComparison.Ordinal)
            .Replace("GiB/s", "G", StringComparison.Ordinal);
    }
}
