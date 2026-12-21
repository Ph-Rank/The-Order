using System.Collections.Immutable;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using TheOrder.Presentation;
using Windows.Foundation;
using Windows.UI;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace TheOrder.WinUI.Views;

public sealed class StatisticsTrendChart : StatisticsPlot
{
    private readonly StatisticsChartMotion motion;
    private ImmutableArray<StatisticsBucket> data = [];
    private SolidColorBrush? observedAccent;
    private long accentToken;
    private GradientStop[] areaStops = [];

    public bool Bars { get; set; }
    public static readonly DependencyProperty AccentProperty = DependencyProperty.Register(
        nameof(Accent), typeof(Brush), typeof(StatisticsTrendChart),
        new PropertyMetadata(null, (d, _) => ((StatisticsTrendChart)d).InvalidatePlot()));

    public Brush? Accent
    {
        get => (Brush?)GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    public StatisticsTrendChart()
    {
        motion = new(this);
        Loaded += (_, _) => ObserveAccent(Accent as SolidColorBrush);
        Unloaded += (_, _) => ObserveAccent(null);
    }

    public void SetData(ImmutableArray<StatisticsBucket> value)
    {
        if (data.SequenceEqual(value)) return;
        data = value;
        if (Visibility == Visibility.Collapsed) ClearPlot();
        motion.DataChanged();
        InvalidatePlot();
    }

    private void ObserveAccent(SolidColorBrush? accent)
    {
        if (ReferenceEquals(accent, observedAccent)) return;
        observedAccent?.UnregisterPropertyChangedCallback(SolidColorBrush.ColorProperty, accentToken);
        observedAccent = accent;
        if (accent is not null)
            accentToken = accent.RegisterPropertyChangedCallback(SolidColorBrush.ColorProperty, (_, _) =>
            {
                if (Bars)
                    InvalidatePlot();
                else UpdateAreaColors();
            });
    }

    private void UpdateAreaColors()
    {
        if (Accent is not SolidColorBrush accent || areaStops.Length == 0) return;
        var color = accent.Color;
        areaStops[0].Color = Color.FromArgb(66, color.R, color.G, color.B);
        areaStops[1].Color = Color.FromArgb(0, color.R, color.G, color.B);
        areaStops[2].Color = areaStops[0].Color;
    }

    private void ClearPlot()
    {
        motion.Prepared(null);
        Surface.Children.Clear();
        areaStops = [];
    }

    protected override void Draw(Size size)
    {
        ClearPlot();
        double width = size.Width, height = size.Height;
        if (!double.IsFinite(width) || width < 100 || height < 90) return;
        if (data.IsEmpty) return;
        if (IsLoaded) ObserveAccent(Accent as SolidColorBrush);

        var scale = StatisticsChartScale.For(data.Select(x => x.Seconds));
        var ticks = scale.Ticks();
        var labels = ticks.Select(value => AxisLabel(scale.TickText(value))).ToArray();
        foreach (var label in labels) label.Measure(new Size(88, 32));

        double axisWidth = labels.Max(x => x.DesiredSize.Width);
        double xLabelWidth = data.Any(x => x.Label.Length > 5) ? 86 : 52;
        double halfLabel = Bars ? 0 : xLabelWidth / 2;
        var plot = new PlotArea(Math.Max(axisWidth + 13, halfLabel), 12, width - (Bars ? 6 : halfLabel), height - 24);
        if (plot.Width < 48) return;

        double slot = plot.Width / data.Length;
        double Y(double seconds) => plot.Bottom - (seconds - scale.Minimum) / (scale.Maximum - scale.Minimum) * plot.Height;
        double X(int index) => Bars ? plot.Left + (index + .5) * slot : data.Length == 1
            ? (plot.Left + plot.Right) / 2 : plot.Left + index * plot.Width / (data.Length - 1);

        double zero = Y(0);
        var points = data.Select((bucket, i) => new Point(X(i), Y(bucket.Seconds))).ToArray();
        for (int i = 0; i < ticks.Length; i++)
            DrawTick(plot, Y(ticks[i]), zero, labels[i], axisWidth);

        if (scale.PeakIndex is not int peak)
            DrawEmptyMessage("当前区间暂无游玩时长", plot.Left, (plot.Top + plot.Bottom) / 2 - 9, plot.Width);
        else if (Bars)
            DrawBars(points, zero, Math.Min(42, slot * .48), Math.Abs((double)data[peak].Seconds));
        else
            DrawTrend(size, points, zero, scale, points[peak]);

        DrawDates(plot, points, xLabelWidth, slot);
        AddReadouts(points, plot, width);
        AutomationProperties.SetName(this, $"{(Bars ? "星期时长" : "游玩趋势")}，{data.Length} 个区间，可用 Tab 查看数值。");
    }

    private void DrawTick(PlotArea plot, double y, double zero, TextBlock label, double axisWidth)
    {
        bool baseline = Math.Abs(y - zero) < .01;
        var guide = new Line
        {
            X1 = plot.Left,
            X2 = Bars && !baseline && !HighContrast ? plot.Left + 4 : plot.Right,
            Y1 = y,
            Y2 = y,
            Stroke = baseline ? LabelBrush : Gridline,
            StrokeThickness = 1,
            Opacity = HighContrast ? 1 : baseline ? .44 : .68
        };
        if (!Bars && !baseline && !HighContrast)
            guide.StrokeDashArray = new DoubleCollection { 3, 4 };
        Surface.Children.Add(guide);
        label.Width = axisWidth;
        label.TextAlignment = TextAlignment.Right;
        Position(label, 0, y - label.DesiredSize.Height / 2);
    }

    private void DrawTrend(Size size, Point[] points, double zero, StatisticsChartScale scale, Point topPoint)
    {
        double width = size.Width, height = size.Height;
        var series = new Canvas { Width = width, Height = height, IsHitTestVisible = false };
        // A curve that touches zero still has a centered stroke. Clip its paint on the
        // one-sided axis, while keeping the whole range when real data crosses zero.
        double clipTop = scale.Maximum == 0 ? zero : 0;
        double clipBottom = scale.Minimum == 0 ? zero : height;
        var plotClip = new RectangleGeometry { Rect = new Rect(0, clipTop, width, clipBottom - clipTop) };
        series.Clip = plotClip;
        Surface.Children.Add(series);
        if (points.Length > 1) DrawLine(series, points, zero);
        var peak = new Grid { Width = 16, Height = 16 };
        if (!HighContrast) peak.Children.Add(new Ellipse { Fill = Accent, Opacity = .18 });
        peak.Children.Add(new Ellipse
        {
            Width = 9,
            Height = 9,
            Fill = Accent,
            Stroke = ReadoutBackground,
            StrokeThickness = 1.5
        });
        Canvas.SetLeft(peak, topPoint.X - peak.Width / 2);
        Canvas.SetTop(peak, topPoint.Y - peak.Height / 2);
        series.Children.Add(peak);

        if (HighContrast) return;
        motion.Prepared(() =>
        {
            var sweep = new ScaleTransform { CenterX = points[0].X };
            plotClip.Transform = sweep;
            var sequence = new Storyboard();
            StatisticsChartMotion.Add(sequence, sweep, nameof(ScaleTransform.ScaleX),
                .015, 1, 310, dependent: true);
            return sequence;
        });
    }

    private void DrawDates(PlotArea plot, Point[] points, double xLabelWidth, double slot)
    {
        int last = data.Length - 1;
        int labelStep = Math.Max(1, (int)Math.Ceiling(last * (xLabelWidth + 8) / plot.Width));
        for (int i = 0; i < data.Length; i++)
        {
            if (!Bars && i != 0 && i != last && (i % labelStep != 0 || i + labelStep > last)) continue;
            var label = AxisLabel(data[i].Label);
            label.Width = Bars ? slot : xLabelWidth;
            label.TextAlignment = TextAlignment.Center;
            Position(label, points[i].X - label.Width / 2, plot.Bottom + 6);
        }
    }

    private void DrawBars(Point[] points, double zero, double width, double peak)
    {
        var marks = new List<(Border Shape, bool Positive)>();
        for (int i = 0; i < points.Length; i++)
        {
            long seconds = data[i].Seconds;
            if (seconds == 0) continue;
            var point = points[i];
            double height = Math.Abs(point.Y - zero);
            double radius = Math.Min(6, Math.Min(width * .22, height * .34));
            bool positive = seconds > 0;
            var bar = new Border
            {
                Width = width,
                Height = height,
                IsHitTestVisible = false,
                Opacity = HighContrast ? 1 : .74 + .26 * Math.Abs((double)seconds) / peak
            };
            bar.Background = Accent;
            bar.CornerRadius = positive ? new(radius, radius, 0, 0) : new(0, 0, radius, radius);
            Position(bar, point.X - width / 2, Math.Min(point.Y, zero));
            marks.Add((bar, positive));
        }
        if (HighContrast) return;
        motion.Prepared(() =>
        {
            var sequence = new Storyboard();
            foreach (var (bar, positive) in marks)
            {
                var growth = new ScaleTransform
                {
                    CenterX = bar.Width / 2,
                    CenterY = positive ? bar.Height : 0
                };
                bar.RenderTransform = growth;
                StatisticsChartMotion.Add(sequence, growth, nameof(ScaleTransform.ScaleY), .06, 1, 280);
            }
            return sequence;
        });
    }

    private void DrawLine(Canvas series, Point[] points, double zero)
    {
        // Tangents are in per-bucket units because the plotted dates are equally spaced.
        // The harmonic mean flattens extrema and keeps every segment within its two values.
        var tangents = new double[points.Length];
        tangents[0] = points[1].Y - points[0].Y;
        tangents[^1] = points[^1].Y - points[^2].Y;
        for (int i = 1; i < points.Length - 1; i++)
        {
            double incoming = points[i].Y - points[i - 1].Y;
            double outgoing = points[i + 1].Y - points[i].Y;
            if (incoming * outgoing > 0) tangents[i] = 2 * incoming * outgoing / (incoming + outgoing);
        }

        if (!HighContrast && Accent is SolidColorBrush)
        {
            // Fade toward the actual zero, even when adjustments put part of the chart below it.
            var area = new PathFigure { StartPoint = new(points[0].X, zero), IsClosed = true };
            area.Segments.Add(new LineSegment { Point = points[0] });
            AppendCurve(area, points, tangents);
            area.Segments.Add(new LineSegment { Point = new(points[^1].X, zero) });
            var gradient = new LinearGradientBrush { StartPoint = new(0, 0), EndPoint = new(0, 1) };
            double top = Math.Min(zero, points.Min(x => x.Y)), bottom = Math.Max(zero, points.Max(x => x.Y));
            areaStops = [new() { Offset = 0 }, new() { Offset = (zero - top) / (bottom - top) }, new() { Offset = 1 }];
            UpdateAreaColors();
            // For one-sided data the transparent stop replaces the corresponding edge stop.
            foreach (var stop in areaStops)
                if (stop == areaStops[1] || stop.Offset != areaStops[1].Offset)
                    gradient.GradientStops.Add(stop);
            var areaGeometry = new PathGeometry();
            areaGeometry.Figures.Add(area);
            series.Children.Add(new Path { Data = areaGeometry, Fill = gradient });
        }

        var curve = new PathFigure { StartPoint = points[0] };
        AppendCurve(curve, points, tangents);
        var geometry = new PathGeometry { Figures = { curve } };
        series.Children.Add(new Path
        {
            Data = geometry,
            Stroke = Accent,
            StrokeThickness = 2.5,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        });
    }

    private static void AppendCurve(PathFigure figure, Point[] points, double[] tangents)
    {
        for (int i = 1; i < points.Length; i++)
        {
            var start = points[i - 1];
            var end = points[i];
            double handle = (end.X - start.X) / 3;
            figure.Segments.Add(new BezierSegment
            {
                Point1 = new(start.X + handle, start.Y + tangents[i - 1] / 3),
                Point2 = new(end.X - handle, end.Y - tangents[i] / 3),
                Point3 = end
            });
        }
    }

    private void AddReadouts(Point[] points, PlotArea plot, double width)
    {
        var (left, top, right, bottom) = plot;
        var series = data;
        var guide = Bars ? null : new Line
        {
            Stroke = LabelBrush,
            StrokeThickness = 1,
            Opacity = HighContrast ? 1 : .55,
            IsHitTestVisible = false
        };
        var marker = Bars ? null : new Ellipse
        {
            Width = 9,
            Height = 9,
            Fill = Accent,
            Stroke = ReadoutBackground,
            StrokeThickness = 1.5,
            IsHitTestVisible = false
        };
        var column = Bars ? new Border
        {
            Width = (right - left) / points.Length * .88,
            Height = bottom - top,
            CornerRadius = new(5),
            Background = HighContrast ? null : Ink,
            BorderBrush = HighContrast ? LabelBrush : null,
            BorderThickness = new(HighContrast ? 1 : 0),
            Opacity = HighContrast ? 1 : .075,
            IsHitTestVisible = false
        } : null;
        if (column is not null)
        {
            Canvas.SetTop(column, top);
            Surface.Children.Insert(0, column);
        }
        var date = AxisLabel("");
        var value = CreateReadoutValue(14);
        Typography.SetNumeralAlignment(value, FontNumeralAlignment.Tabular);
        var readout = CreateReadout(date, value, new(11, 7, 11, 8), spacing: 2);
        readout.MaxWidth = Math.Min(248, width - 4);

        int? focused = null, hovered = null;
        void Show(int? index)
        {
            var visibility = VisibilityFor.When(index.HasValue);
            readout.Visibility = visibility;
            if (column is not null) column.Visibility = visibility;
            if (guide is not null && marker is not null)
                guide.Visibility = marker.Visibility = visibility;
            if (index is not { } i) return;
            var point = points[i];
            if (column is not null) Canvas.SetLeft(column, point.X - column.Width / 2);
            if (guide is not null && marker is not null)
            {
                guide.X1 = guide.X2 = point.X;
                guide.Y1 = top;
                guide.Y2 = bottom;
                Canvas.SetLeft(marker, point.X - marker.Width / 2);
                Canvas.SetTop(marker, point.Y - marker.Height / 2);
            }
            date.Text = BucketDate(series[i]);
            value.Text = StatisticsPage.Hours(series[i].Seconds);
            PlaceReadout(readout, point, bottom);
        }

        for (int i = 0; i < points.Length; i++)
        {
            int index = i;
            double start = i == 0 ? left : (points[i - 1].X + points[i].X) / 2;
            double end = i == points.Length - 1 ? right : (points[i].X + points[i + 1].X) / 2;
            var target = PlotTarget(end - start, bottom - top);
            AutomationProperties.SetName(target,
                $"{BucketDate(series[i])} · {StatisticsPage.Hours(series[i].Seconds)}");
            target.GotFocus += (_, _) =>
            {
                focused = target.FocusState == FocusState.Keyboard ? index : null;
                Show(index);
            };
            target.LostFocus += (_, _) =>
            {
                focused = null;
                Show(hovered);
            };
            target.PointerEntered += (_, _) =>
            {
                hovered = index;
                Show(index);
            };
            target.PointerExited += (_, _) =>
            {
                hovered = null;
                Show(focused);
            };
            target.Click += (_, _) => Show(index);
            Position(target, start, top);
        }

        Show(null);
        if (guide is not null && marker is not null)
        {
            Surface.Children.Add(guide);
            Surface.Children.Add(marker);
        }
        Surface.Children.Add(readout);
    }

    private void PlaceReadout(Border readout, Point anchor, double bottom)
    {
        readout.Measure(new Size(readout.MaxWidth, bottom));
        var size = readout.DesiredSize;
        double x = anchor.X + size.Width + 16 < ActualWidth ? anchor.X + 13 : anchor.X - size.Width - 13;
        Canvas.SetLeft(readout, Math.Clamp(x, 2, Math.Max(2, ActualWidth - size.Width - 2)));
        Canvas.SetTop(readout, Math.Clamp(anchor.Y - size.Height / 2, 0, Math.Max(0, bottom - size.Height)));
    }

    private string BucketDate(StatisticsBucket bucket) => Bars ? bucket.Label
        : bucket.Start == bucket.End
            ? bucket.Start.ToString("yyyy-MM-dd")
            : $"{bucket.Start:yyyy-MM-dd} — {bucket.End:yyyy-MM-dd}";
}
