using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace TheOrder.WinUI.Views;

// Time and duration have different axes and input rules. They share the theme,
// the layout pass and the primitives used for labels and keyboard targets.
public abstract class StatisticsPlot : Grid
{
    protected Canvas Surface { get; } = new();
    protected bool HighContrast { get; private set; } = new AccessibilitySettings().HighContrast;
    public Style? TargetStyle { get; set; }

    protected StatisticsPlot()
    {
        Children.Add(Surface);
        ActualThemeChanged += (_, _) => InvalidateArrange();
    }

    public static readonly DependencyProperty GridlineProperty = BrushProperty(nameof(Gridline));
    public static readonly DependencyProperty LabelBrushProperty = BrushProperty(nameof(LabelBrush));
    public static readonly DependencyProperty InkProperty = BrushProperty(nameof(Ink));
    public static readonly DependencyProperty ReadoutBackgroundProperty = BrushProperty(nameof(ReadoutBackground));
    public static readonly DependencyProperty ReadoutBorderProperty = BrushProperty(nameof(ReadoutBorder));

    public Brush? Gridline
    {
        get => (Brush?)GetValue(GridlineProperty);
        set => SetValue(GridlineProperty, value);
    }

    public Brush? LabelBrush
    {
        get => (Brush?)GetValue(LabelBrushProperty);
        set => SetValue(LabelBrushProperty, value);
    }

    public Brush? Ink
    {
        get => (Brush?)GetValue(InkProperty);
        set => SetValue(InkProperty, value);
    }

    public Brush? ReadoutBackground
    {
        get => (Brush?)GetValue(ReadoutBackgroundProperty);
        set => SetValue(ReadoutBackgroundProperty, value);
    }

    public Brush? ReadoutBorder
    {
        get => (Brush?)GetValue(ReadoutBorderProperty);
        set => SetValue(ReadoutBorderProperty, value);
    }

    private static DependencyProperty BrushProperty(string name) => DependencyProperty.Register(
        name, typeof(Brush), typeof(StatisticsPlot),
        new PropertyMetadata(null, (d, _) => ((StatisticsPlot)d).InvalidatePlot()));

    internal void SetHighContrast(bool value)
    {
        if (HighContrast == value) return;
        HighContrast = value;
        InvalidatePlot();
    }

    // Several theme resources can change in one pass. Rebuild only at the final
    // arranged size; collapsed charts don't need a visual tree for a new series.
    private (Size, ElementTheme)? rendered;

    protected void InvalidatePlot()
    {
        rendered = null;
        InvalidateArrange();
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var layout = (finalSize, ActualTheme);
        if (rendered != layout)
        {
            rendered = layout;
            Draw(finalSize);
        }
        return base.ArrangeOverride(finalSize);
    }

    protected abstract void Draw(Size size);

    protected readonly record struct PlotArea(double Left, double Top, double Right, double Bottom)
    {
        public double Width => Right - Left;
        public double Height => Bottom - Top;
    }

    protected void DrawEmptyMessage(string text, double left, double top, double width) =>
        Position(new TextBlock
        {
            Text = text,
            Width = width,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Foreground = LabelBrush,
            FontSize = 13
        }, left, top);

    protected TextBlock CreateReadoutValue(double fontSize) => new()
    {
        Foreground = Ink,
        FontSize = fontSize,
        FontWeight = FontWeights.SemiBold,
        TextWrapping = TextWrapping.Wrap
    };

    protected Border CreateReadout(UIElement caption, TextBlock value, Thickness padding, double spacing) => new()
    {
        Background = ReadoutBackground,
        BorderBrush = HighContrast ? Ink : (ReadoutBorder ?? Gridline),
        BorderThickness = new(1),
        CornerRadius = new(8),
        Padding = padding,
        Child = new StackPanel { Spacing = spacing, Children = { caption, value } },
        Visibility = Visibility.Collapsed,
        IsHitTestVisible = false
    };

    protected TextBlock AxisLabel(string text)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 12,
            Foreground = LabelBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Typography.SetNumeralAlignment(label, FontNumeralAlignment.Tabular);
        return label;
    }

    protected Button PlotTarget(double width, double height) => new()
    {
        Style = TargetStyle,
        Width = width,
        Height = height,
        MinWidth = 0,
        MinHeight = 0,
        Padding = new(0)
    };

    protected void Position(UIElement element, double x, double y, Canvas? layer = null)
    {
        Canvas.SetLeft(element, x);
        Canvas.SetTop(element, y);
        (layer ?? Surface).Children.Add(element);
    }
}
