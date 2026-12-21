using System.Collections.Immutable;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using TheOrder.Presentation;
using Windows.Foundation;
using Windows.UI;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace TheOrder.WinUI.Views;

public sealed class StatisticsStatusChart : Grid
{
    private const double StartAngle = -Math.PI / 2;
    private readonly Canvas canvas = new() { IsHitTestVisible = false };
    private readonly Canvas joins = new() { IsHitTestVisible = false };
    private readonly Canvas surface = new() { IsHitTestVisible = false };
    private readonly Canvas highlights = new() { IsHitTestVisible = false };
    private readonly Dictionary<string, Canvas> highlightArcs = new(StringComparer.Ordinal);
    private readonly List<(string Key, double Start, double End)> hitArcs = [];
    private double ringCenter, ringRadius, ringHalfThickness;
    private ImmutableArray<StatisticsStatus> data = [];
    private string? active;
    private bool highContrast;
    public static readonly DependencyProperty TrackProperty = DependencyProperty.Register(
        nameof(Track), typeof(Brush), typeof(StatisticsStatusChart),
        new PropertyMetadata(null, (d, _) => ((StatisticsStatusChart)d).Draw()));
    public static readonly DependencyProperty LabelBrushProperty = DependencyProperty.Register(
        nameof(LabelBrush), typeof(Brush), typeof(StatisticsStatusChart),
        new PropertyMetadata(null, (d, _) => ((StatisticsStatusChart)d).UpdatePalette()));

    public Brush? Track
    {
        get => (Brush?)GetValue(TrackProperty);
        set => SetValue(TrackProperty, value);
    }

    public Brush? LabelBrush
    {
        get => (Brush?)GetValue(LabelBrushProperty);
        set => SetValue(LabelBrushProperty, value);
    }

    internal event EventHandler? PaletteChanged;
    internal event Action<string>? HoverChanged;
    internal event Action<string>? StatusInvoked;

    public StatisticsStatusChart()
    {
        // The whole ring shares one pointer surface; its paths only draw the slices.
        Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Children.Add(canvas);
        SizeChanged += (_, _) => Draw();
        ActualThemeChanged += (_, _) => UpdatePalette();
        PointerEntered += OnStatusPointer;
        PointerMoved += OnStatusPointer;
        Tapped += (_, args) =>
        {
            if (StatusAt(args.GetPosition(this)) is not { } key) return;
            args.Handled = true;
            StatusInvoked?.Invoke(key);
        };
    }

    private void OnStatusPointer(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Touch)
            PreviewAt(args.GetCurrentPoint(this).Position);
    }

    internal void PreviewAt(Point point)
    {
        if (StatusAt(point) is { } key) HoverChanged?.Invoke(key);
    }

    internal string? StatusAt(Point point)
    {
        double x = point.X - ringCenter, y = point.Y - ringCenter;
        double distance = Math.Sqrt(x * x + y * y);
        if (Math.Abs(distance - ringRadius) > ringHalfThickness) return null;

        double angle = Math.Atan2(y, x);
        if (angle < StartAngle) angle += Math.Tau;
        foreach (var arc in hitArcs)
            if (angle >= arc.Start && angle < arc.End) return arc.Key;
        return null;
    }

    internal void SetHighContrast(bool value)
    {
        if (highContrast == value) return;
        highContrast = value;
        UpdatePalette();
    }

    internal bool SetData(ImmutableArray<StatisticsStatus> value)
    {
        if (data.SequenceEqual(value)) return false;
        data = value;
        Draw();
        return true;
    }

    internal void Highlight(string? key)
    {
        if (active == key) return;
        active = key;
        bool animate = InteractionMotion.Enabled;
        foreach (var (status, highlight) in highlightArcs)
        {
            highlight.OpacityTransition = animate
                ? highlight.OpacityTransition ?? new() { Duration = TimeSpan.FromMilliseconds(125) }
                : null;
            highlight.Opacity = key == status ? 1 : 0;
        }
    }

    internal Brush? ColorFor(string key) => highContrast ? LabelBrush : new SolidColorBrush(StatusColor(key));

    private Color StatusColor(string key)
    {
        (int light, int dark) = key switch
        {
            "completed" => (0x2E87FF, 0x5A6AF3),
            "playing" => (0x0AC484, 0x3CC486),
            "wish" => (0xFFC225, 0xE6C049),
            "paused" => (0xFF812C, 0xEB8A4E),
            "dropped" => (0xFF4965, 0xDD5873),
            _ => (0xA56BFF, 0x6944C4)
        };
        int rgb = ActualTheme == ElementTheme.Light ? light : dark;
        return Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    }

    private void UpdatePalette()
    {
        Draw();
        PaletteChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Draw()
    {
        highlightArcs.Clear();
        hitArcs.Clear();
        canvas.Children.Clear();
        joins.Children.Clear();
        surface.Children.Clear();
        highlights.Children.Clear();
        double size = Math.Min(ActualWidth, ActualHeight);
        if (!double.IsFinite(size) || size < 30) return;

        double thickness = highContrast ? 11 : 14;
        double center = ringCenter = size / 2;
        double radius = ringRadius = center - thickness / 2 - 3;
        ringHalfThickness = thickness / 2;
        var slices = data.Where(row => row.Count > 0).ToArray();
        int total = slices.Sum(row => row.Count);
        double angle = StartAngle;
        if (total == 0)
            canvas.Children.Add(new Path
            {
                Data = Arc(center, radius, angle, Math.Tau),
                Stroke = Track,
                StrokeThickness = thickness
            });

        for (int i = 0; i < slices.Length; i++)
        {
            var row = slices[i];
            double end = i == slices.Length - 1 ? StartAngle + Math.Tau : angle + (double)row.Count / total * Math.Tau;
            double sweep = end - angle;
            double gap = highContrast && slices.Length > 1 ? Math.Min(1.65 / radius, sweep * .12) : 0;
            hitArcs.Add((row.Key, angle + gap, end - gap));
            canvas.Children.Add(new Path
            {
                Data = Arc(center, radius, angle + gap, sweep - 2 * gap),
                Stroke = ColorFor(row.Key),
                StrokeThickness = thickness
            });
            if (!highContrast)
            {
                DrawHighlight(row.Key, center, radius + thickness / 2 - 2.1, angle, sweep);
                if (slices.Length > 1)
                {
                    var previous = slices[(i + slices.Length - 1) % slices.Length];
                    double previousSweep = (double)previous.Count / total * Math.Tau;
                    // Leave most of even a short slice in its own color.
                    double span = Math.Min(9 / radius, Math.Min(sweep, previousSweep) * .22);
                    if (span * radius >= 1)
                        joins.Children.Add(GradientArc(center, radius, thickness, angle - span, 2 * span,
                            StatusColor(previous.Key), StatusColor(row.Key)));
                }
            }
            angle = end;
        }

        if (total > 0 && !highContrast)
        {
            DrawSurface(center, radius, thickness);
            canvas.Children.Add(joins);
            canvas.Children.Add(surface);
            canvas.Children.Add(highlights);
        }
        AutomationProperties.SetName(this, "书架状态：" + string.Join("，", data.Select(x => $"{x.Name} {x.Count} 部")));
    }

    private void DrawHighlight(string key, double center, double radius, double angle, double sweep)
    {
        // A separate sheen keeps the color joins and the surface intact during inspection.
        const double thickness = 1.55;
        double feather = sweep >= Math.Tau ? 0 : Math.Min(8 / radius, sweep / 3);
        var sheen = Color.FromArgb(ActualTheme == ElementTheme.Light ? (byte)164 : (byte)207, 255, 255, 255);
        var highlight = new Canvas { Opacity = active == key ? 1 : 0 };
        highlight.Children.Add(new Path
        {
            Data = Arc(center, radius, angle + feather, sweep - 2 * feather),
            Stroke = new SolidColorBrush(sheen),
            StrokeThickness = thickness
        });
        if (feather > 0)
        {
            var transparent = Color.FromArgb(0, 255, 255, 255);
            highlight.Children.Add(GradientArc(center, radius, thickness, angle, feather, transparent, sheen));
            highlight.Children.Add(GradientArc(center, radius, thickness, angle + sweep - feather,
                feather, sheen, transparent));
        }
        highlightArcs.Add(key, highlight);
        highlights.Children.Add(highlight);
    }

    private static Path GradientArc(double center, double radius, double thickness, double angle,
        double sweep, Color from, Color to)
    {
        // Rotate the brush with the stroke so the color runs along the local tangent.
        const double top = -Math.PI / 2;
        double halfSweep = sweep / 2;
        var brush = new LinearGradientBrush
        {
            StartPoint = new(0, .5),
            EndPoint = new(1, .5),
            GradientStops = { new() { Offset = .11, Color = from }, new() { Offset = .89, Color = to } }
        };
        return new Path
        {
            Data = Arc(center, radius, top - halfSweep, sweep),
            Stroke = brush,
            StrokeThickness = thickness,
            RenderTransform = new RotateTransform
            {
                CenterX = center,
                CenterY = center,
                Angle = (angle + halfSweep - top) * 180 / Math.PI
            }
        };
    }

    private void DrawSurface(double center, double radius, double thickness)
    {
        bool light = ActualTheme == ElementTheme.Light;
        var shade = new LinearGradientBrush
        {
            StartPoint = new(.22, .02),
            EndPoint = new(.87, .91),
            GradientStops =
            {
                new() { Offset = .22, Color = Color.FromArgb(0, 29, 41, 90) },
                new() { Offset = 1, Color = Color.FromArgb(light ? (byte)9 : (byte)23, 29, 41, 90) }
            }
        };
        // Keep the finish subtle even when one status spans most of the ring.
        var coolLight = SoftGlow(new(.67, .11), .52, .44,
            Color.FromArgb(light ? (byte)25 : (byte)36, 170, 186, 255));
        var pearl = SoftGlow(new(.10, .68), .40, .44,
            Color.FromArgb(light ? (byte)25 : (byte)40, 255, 236, 220));
        foreach (var brush in new Brush[] { shade, coolLight, pearl })
        {
            surface.Children.Add(new Path
            {
                Data = Arc(center, radius, 0, Math.Tau),
                Stroke = brush,
                StrokeThickness = thickness
            });
        }

        var scatter = new Random(307);
        var specks = new GeometryGroup();
        var glint = SoftGlow(new(.5, .5), .5, .5,
            Color.FromArgb(light ? (byte)178 : (byte)226, 255, 248, 255));
        int count = Math.Clamp((int)(Math.Tau * radius / 20), 6, 22);
        for (int i = 0; i < count; i++)
        {
            double position = (i + .12 + scatter.NextDouble() * .76) / count * Math.Tau;
            var point = At(center, radius + (scatter.NextDouble() - .5) * (thickness - 5), position);
            double variation = scatter.NextDouble();
            if (i % 4 == 1)
            {
                double glowRadius = 1.35 + variation * .65;
                var dot = new Ellipse { Width = 2 * glowRadius, Height = 2 * glowRadius, Fill = glint };
                Canvas.SetLeft(dot, point.X - glowRadius);
                Canvas.SetTop(dot, point.Y - glowRadius);
                surface.Children.Add(dot);
            }
            else
            {
                double dotRadius = .33 + variation * .31;
                specks.Children.Add(new EllipseGeometry { Center = point, RadiusX = dotRadius, RadiusY = dotRadius });
            }
        }
        surface.Children.Add(new Path
        {
            Data = specks,
            Fill = new SolidColorBrush(Color.FromArgb(light ? (byte)71 : (byte)102, 247, 240, 255))
        });
    }

    private static RadialGradientBrush SoftGlow(Point center, double radiusX, double radiusY, Color tint)
    {
        return new RadialGradientBrush
        {
            Center = center,
            GradientOrigin = center,
            RadiusX = radiusX,
            RadiusY = radiusY,
            GradientStops =
            {
                new() { Offset = 0, Color = tint },
                new() { Offset = .28, Color = Color.FromArgb((byte)(tint.A * .80), tint.R, tint.G, tint.B) },
                new() { Offset = .65, Color = Color.FromArgb((byte)(tint.A * .25), tint.R, tint.G, tint.B) },
                new() { Offset = 1, Color = Color.FromArgb(0, tint.R, tint.G, tint.B) }
            }
        };
    }

    private static Point At(double center, double radius, double angle) =>
        new(center + Math.Cos(angle) * radius, center + Math.Sin(angle) * radius);

    private static Geometry Arc(double center, double radius, double start, double sweep)
    {
        if (sweep >= Math.Tau)
            return new EllipseGeometry { Center = new(center, center), RadiusX = radius, RadiusY = radius };
        var figure = new PathFigure { StartPoint = At(center, radius, start) };
        figure.Segments.Add(new ArcSegment
        {
            Point = At(center, radius, start + sweep),
            Size = new(radius, radius),
            IsLargeArc = sweep > Math.PI,
            SweepDirection = SweepDirection.Clockwise
        });
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }
}
