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
        if (_reading != value)
        {
            _reading = value;
            var space = value.LastIndexOf(' ');
            var separator = space >= 0 ? space : value.EndsWith('%') ? value.Length - 1 : -1;
            _numberText = separator < 0 ? value : value[..separator];
            _unitText = separator < 0 ? "" : " " + value[separator..].Trim();
            FitReadout();
        }
        _detail.Text = detail;
        if (_peakLabel != peakLabel)
        {
            _peakLabel = peakLabel;
            FitPeak();
        }
        _lastPeak = peak;
        _lastSample = sample;
        var description = $"{Title}: {value}" + (detail.Length == 0 ? "" : $" · {detail}") +
            (peak is null ? "" : $" · Peak over {peak.Minutes} min: {peak.Reading}");
        AutomationProperties.SetName(this, description);
        if (_toolTip is not null && ToolTip.GetIsOpen(this)) RefreshDetails();
    }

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

    private void BuildLayout()
    {
        _layout.Children.Clear();
        var arc = _style.IsArc();
        var left = _style == GaugePresentation.LeftBar;
        var lower = _style is GaugePresentation.BottomBar or GaugePresentation.SegmentedBar;
        var needle = _style == GaugePresentation.Needle;
        _layout.ColumnDefinitions = new ColumnDefinitions(left ? "18,*" : "*");
        _layout.RowDefinitions = new RowDefinitions(needle ? "20,*,23,17" :
            arc ? "20,*,17" : lower ? "20,*,19,8" : "20,*,23");
        _value.HorizontalAlignment = arc ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        _value.VerticalAlignment = arc && !needle ? VerticalAlignment.Bottom : VerticalAlignment.Center;
        _value.Margin = arc && !needle ? new Thickness(0, 0, 0, 4) : default;
        _detail.TextAlignment = arc ? TextAlignment.Center : TextAlignment.Left;
        _detail.FontSize = _compact ? 11 : arc ? 12 : 13;
        Add(_heading, 0, left ? 1 : 0);
        if (_style != GaugePresentation.None)
        {
            Add(_marks, lower ? 3 : left ? 0 : 1, 0);
            Grid.SetRowSpan(_marks, left ? 3 : 1);
        }
        Add(_value, needle ? 2 : 1, left ? 1 : 0);
        Add(_detail, needle ? 3 : 2, left ? 1 : 0);
    }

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
        var size = _compact ? 20 : _style.IsArc() || width < 145 ? 22 : 27;
        const double unitSize = 13;
        var scale = 1d;
        if (available > 0)
        {
            var face = new Typeface(_value.FontFamily, _value.FontStyle, _value.FontWeight);
            double Width(string text, double fontSize) => new FormattedText(text, CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, face, fontSize, Accent ?? Brushes.Gray).Width;
            var desired = Width(_numberText, size) + Width(_unitText, unitSize);
            if (desired > 0) scale = Math.Min(1, available / desired);
        }
        _number.Text = _numberText;
        _number.FontSize = size * scale;
        _unit.Text = _unitText;
        _unit.FontSize = unitSize * scale;
        FitPeak();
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
        var label = _peakLabel!.Replace(" ", "", StringComparison.Ordinal);
        if (_peak.MaxWidth < 43)
        {
            label = label.Replace("KiB/s", "K", StringComparison.Ordinal)
                .Replace("MiB/s", "M", StringComparison.Ordinal)
                .Replace("GiB/s", "G", StringComparison.Ordinal);
        }
        _peak.Text = label;
    }
}
