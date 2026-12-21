using System.Globalization;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using TheOrder.Presentation;
using Windows.Foundation;
using Windows.UI;

namespace TheOrder.WinUI.Views;

public sealed class StatisticsSessionChart : StatisticsPlot
{
    private static readonly uint[] LightSessionColors =
    [
        0x4F52C8, 0x0079A8, 0x0D8A6A, 0xC85A17,
        0xB83B74, 0x6B7D12, 0x8C47AE, 0xC93B49,
        0x2A6FD6, 0x00868D, 0xA36B00, 0x9E4B5A
    ];

    private static readonly uint[] DarkSessionColors =
    [
        0x8F8CFF, 0x4CC2FF, 0x3CD4AE, 0xFBA465,
        0xF484B8, 0xBCD254, 0xCA97F2, 0xFF7C84,
        0x6CA8FF, 0x4ED6DC, 0xF2C55C, 0xE38E9D
    ];

    private StatisticsSessionTimelineData sessionTimeline = StatisticsSessionTimelineData.Empty;
    private Brush[] sessionBrushes = [];
    private readonly List<SessionMarkEntry> sessionMarks = [];
    private Action<SessionMarkEntry?>? showSessionMark;

    public StatisticsSessionChart()
    {
        Surface.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        Surface.PointerMoved += SessionPointer;
        Surface.PointerExited += (_, _) => ShowSessionMark(null);
        Unloaded += (_, _) => ShowSessionMark(null);
    }

    internal StatisticsSessionAxis? SessionAxis => sessionTimeline.Axis;

    internal void ShowSessionMark(Border? mark) =>
        showSessionMark?.Invoke(mark is null ? null : sessionMarks.Find(m => m.Visual == mark));

    internal Border? HitTestSessionMark(Point point) => FindEntryAt(point)?.Visual;

    private void SessionPointer(object sender, PointerRoutedEventArgs args)
    {
        if (args.Pointer.PointerDeviceType != PointerDeviceType.Touch)
            showSessionMark?.Invoke(FindEntryAt(args.GetCurrentPoint(Surface).Position));
    }

    public void SetSessionTimeline(StatisticsSessionTimelineData value)
    {
        if (ReferenceEquals(sessionTimeline, value)) return;
        sessionTimeline = value;
        if (Visibility == Visibility.Collapsed) ClearPlot();
        InvalidatePlot();
    }

    internal static string FormatAxisRange(StatisticsSessionAxis axis)
    {
        string start = ClockText(axis.StartSecond % StatisticsSessionAxis.SecondsPerDay);
        string endClock = axis.EndSecond == StatisticsSessionAxis.SecondsPerDay
            ? "24:00"
            : ClockText(axis.EndSecond % StatisticsSessionAxis.SecondsPerDay);
        return axis.CrossesMidnight ? $"{start} – 次日 {endClock}" : $"{start} – {endClock}";
    }

    private static SolidColorBrush BrushFor(uint rgb)
        => new(Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));

    private Brush SessionBrush(int colorIndex)
    {
        if (HighContrast && Ink is { } ink) return ink;
        int idx = ((colorIndex % sessionBrushes.Length) + sessionBrushes.Length) % sessionBrushes.Length;
        return sessionBrushes[idx];
    }

    private sealed record SessionColumn(double Left, bool MultiDay, Action Open);

    private sealed record SessionMarkEntry(
        Border Visual,
        StatisticsSessionSpan Span,
        Rect CanvasBounds,
        Rect HitBounds,
        double CornerRadius,
        double RestOpacity,
        SessionColumn Column);

    private void ClearPlot()
    {
        showSessionMark = null;
        sessionMarks.Clear();
        Surface.Children.Clear();
    }

    protected override void Draw(Size size)
    {
        ClearPlot();
        double width = size.Width, height = size.Height;
        if (!double.IsFinite(width) || width < 100 || height < 90) return;
        if (sessionTimeline.Buckets.IsEmpty) return;

        const double top = 12;
        double bottom = height - 26;
        if (sessionTimeline.Axis is not { } axis)
        {
            DrawEmptyMessage("当前区间暂无带起止时间的游玩记录", 0, (top + bottom) / 2 - 10, width);
            AutomationProperties.SetName(this, "游玩时段，当前区间暂无记录");
            return;
        }

        var ticks = axis.GetTicks().Select(second => MeasureTick(axis, second)).ToArray();
        double axisWidth = ticks.Max(item => item.Width);
        var plot = new PlotArea(axisWidth + 12, top, width - 8, bottom);
        if (plot.Width < 48 || plot.Height < 48) return;

        var palette = ActualTheme == ElementTheme.Dark ? DarkSessionColors : LightSessionColors;
        sessionBrushes = [.. palette.Select(BrushFor)];
        DrawTimeAxis(plot, axis, ticks, axisWidth, height);
        DrawSessionColumns(plot, axis, size);
    }

    private readonly record struct TimeTick(int Second, bool IsMidnight, TextBlock Label, double Width, double Height);

    private TimeTick MeasureTick(StatisticsSessionAxis axis, int second)
    {
        bool isMidnight = axis.CrossesMidnight && second == StatisticsSessionAxis.SecondsPerDay;
        string text = !axis.CrossesMidnight && second == StatisticsSessionAxis.SecondsPerDay
            ? "24:00"
            : ClockText(second % StatisticsSessionAxis.SecondsPerDay);
        var label = AxisLabel(text);
        if (isMidnight)
        {
            label.FontWeight = FontWeights.SemiBold;
            label.Foreground = Ink;
        }
        label.Measure(new Size(64, 30));
        double measuredW = Math.Max(34, label.DesiredSize.Width);
        double measuredH = Math.Max(16, label.DesiredSize.Height);
        return new(second, isMidnight, label, measuredW, measuredH);
    }

    private void DrawTimeAxis(PlotArea plot, StatisticsSessionAxis axis, TimeTick[] tickLabels,
        double axisWidth, double height)
    {
        var (left, top, right, bottom) = plot;
        double TimeY(int second) => top + plot.Height * (second - axis.StartSecond) / axis.SpanSeconds;

        DrawFrame(plot, axis.CrossesMidnight ? TimeY(StatisticsSessionAxis.SecondsPerDay) : null);
        for (int t = 0; t < tickLabels.Length; t++)
        {
            var (second, isMidnight, label, _, labelHeight) = tickLabels[t];
            double y = TimeY(second);
            bool atBoundary = y <= top + 0.5 || y >= bottom - 0.5;
            var line = new Line
            {
                X1 = left,
                X2 = right,
                Y1 = y,
                Y2 = y,
                Stroke = isMidnight ? (HighContrast ? Ink : LabelBrush) : (HighContrast ? LabelBrush : Gridline),
                StrokeThickness = 1,
                Opacity = HighContrast ? 1 : (isMidnight ? 0.48 : 0.62),
                IsHitTestVisible = false
            };
            if (isMidnight)
                line.StrokeDashArray = new DoubleCollection { 4, 3 };
            else if (!atBoundary && !HighContrast) line.StrokeDashArray = new DoubleCollection { 2, 3 };
            Surface.Children.Add(line);

            label.Width = axisWidth;
            label.TextAlignment = TextAlignment.Right;
            double labelY = Math.Clamp(y - labelHeight / 2, 0, Math.Max(0, height - labelHeight));
            Position(label, 0, labelY);

            if (isMidnight)
            {
                double nextTickTop = t + 1 < tickLabels.Length
                    ? TimeY(tickLabels[t + 1].Second) - tickLabels[t + 1].Height / 2
                    : bottom + 4;
                DrawNextDayLabel(axisWidth, labelY + labelHeight, nextTickTop);
            }
        }
    }

    private void DrawFrame(PlotArea plot, double? midnightYPosition)
    {
        var (left, top, right, bottom) = plot;
        // Tint the part of the axis that belongs to the next day.
        if (midnightYPosition is double midnight && !HighContrast)
        {
            double midnightY = Math.Clamp(midnight, top, bottom);
            if (bottom - midnightY >= 4)
            {
                bool light = ActualTheme == ElementTheme.Light;
                var twilight = new Rectangle
                {
                    Width = plot.Width,
                    Height = bottom - midnightY,
                    Fill = new SolidColorBrush(Color.FromArgb(light ? (byte)9 : (byte)15, 112, 130, 198)),
                    IsHitTestVisible = false
                };
                Position(twilight, left, midnightY);
            }
        }

        // The first or last tick can be inside the visible plot.
        foreach (double frameY in new[] { top, bottom })
        {
            Surface.Children.Add(new Line
            {
                X1 = left,
                X2 = right,
                Y1 = frameY,
                Y2 = frameY,
                Stroke = HighContrast ? LabelBrush : Gridline,
                StrokeThickness = 1,
                Opacity = HighContrast ? 0.85 : 0.45,
                IsHitTestVisible = false
            });
        }
    }

    private void DrawNextDayLabel(double axisWidth, double tagY, double nextTickTop)
    {
        var nextDayTag = new TextBlock
        {
            Text = "次日",
            FontSize = 10,
            Foreground = LabelBrush,
            Opacity = HighContrast ? 1 : 0.82,
            Width = axisWidth,
            TextAlignment = TextAlignment.Right,
            IsHitTestVisible = false
        };
        AutomationProperties.SetAutomationId(nextDayTag, "StatisticsSessionMidnightLabel");
        nextDayTag.Measure(new Size(axisWidth, 20));
        double tagH = Math.Max(13, nextDayTag.DesiredSize.Height);
        if (tagY + tagH <= nextTickTop)
            Position(nextDayTag, 0, tagY);
        else
            Position(nextDayTag, 0, Math.Max(tagY - 1, nextTickTop - tagH));
    }

    private void DrawSessionColumns(PlotArea plot, StatisticsSessionAxis axis, Size size)
    {
        var (left, top, _, bottom) = plot;
        var buckets = sessionTimeline.Buckets;
        double slot = plot.Width / buckets.Length;
        var tint = new Border
        {
            Width = Math.Max(2, slot - 2),
            Height = plot.Height,
            CornerRadius = new(4),
            Background = Ink,
            Opacity = 0,
            IsHitTestVisible = false
        };
        Position(tint, left, top);
        var targets = new Canvas { Width = size.Width, Height = size.Height };
        var marks = new Canvas { Width = size.Width, Height = size.Height };
        Surface.Children.Add(targets);
        Surface.Children.Add(marks);
        var focus = new Border
        {
            Width = slot,
            Height = plot.Height,
            CornerRadius = new(4),
            BorderBrush = LabelBrush,
            BorderThickness = new(1),
            Opacity = 0,
            IsHitTestVisible = false
        };
        Position(focus, left, top);

        // Wide overlapping lanes can extend over the next column. Route taps by
        // the actual mark, not the date under the pointer or its hover tolerance.
        marks.PointerEntered += SessionPointer;
        marks.Tapped += (_, args) =>
        {
            if (args.OriginalSource is not Border mark || sessionMarks.Find(m => m.Visual == mark) is not { } entry)
                return;
            args.Handled = true;
            entry.Column.Open();
        };

        DrawDateLabels(plot, slot);
        for (int i = 0; i < buckets.Length; i++)
        {
            var bucket = buckets[i];
            if (bucket.Sessions.IsEmpty) continue;

            double columnLeft = left + i * slot;
            var target = PlotTarget(slot, plot.Height);
            Position(target, columnLeft, top, targets);
            var column = BindSessionColumn(bucket, target, focus, columnLeft);
            DrawBucketMarks(bucket, axis, column, top, slot, plot.Height, marks);
        }

        if (sessionMarks.Count > 0) AddSessionHover(left, bottom, size.Height, tint);
    }

    private void DrawDateLabels(PlotArea plot, double slot)
    {
        var buckets = sessionTimeline.Buckets;
        var dateLabels = buckets.Select(bucket => AxisLabel(bucket.Label)).ToArray();
        foreach (var label in dateLabels) label.Measure(new Size(86, 30));

        int last = buckets.Length - 1;
        double maxLabelWidth = Math.Min(dateLabels.Max(label => label.DesiredSize.Width),
            last == 0 ? plot.Width : plot.Width / 2);
        int stride = Math.Max(1, (int)Math.Ceiling((maxLabelWidth + 10) / slot));

        double lastShownLabelRight = double.NegativeInfinity;
        for (int i = 0; i < buckets.Length; i++)
        {
            if (i != 0 && i != last && (i % stride != 0 || last - i < stride)) continue;
            double colCenter = plot.Left + i * slot + slot / 2;
            var label = dateLabels[i];
            double width = Math.Max(label.DesiredSize.Width, Math.Min(maxLabelWidth, slot));
            double x = Math.Clamp(colCenter - width / 2, plot.Left, Math.Max(plot.Left, plot.Right - width));
            if (i == last && x < lastShownLabelRight + 4) continue;
            label.Width = width;
            label.TextAlignment = TextAlignment.Center;
            Position(label, x, plot.Bottom + 6);
            lastShownLabelRight = x + width;

            if (HighContrast) continue;
            Surface.Children.Add(new Line
            {
                X1 = colCenter,
                X2 = colCenter,
                Y1 = plot.Top,
                Y2 = plot.Bottom,
                Stroke = Gridline,
                StrokeThickness = 1,
                Opacity = 0.38,
                StrokeDashArray = new DoubleCollection { 2, 3 },
                IsHitTestVisible = false
            });
        }
    }

    private void DrawBucketMarks(StatisticsSessionBucket bucket, StatisticsSessionAxis axis,
        SessionColumn column, double top, double slot, double height, Canvas layer)
    {
        double opacity = column.MultiDay && !HighContrast ? 0.88 : 1;

        void Add(StatisticsSessionMark placement, double x, double width)
        {
            var span = placement.Span;
            var bounds = new Rect(x, top + placement.Top, width, placement.Height);
            double radius = Math.Min(3, Math.Min(bounds.Width, bounds.Height) * 0.35);
            var mark = new Border
            {
                Width = bounds.Width,
                Height = bounds.Height,
                UseLayoutRounding = false,
                Background = SessionBrush(span.ColorIndex),
                CornerRadius = new(radius),
                Opacity = opacity,
                Tag = span
            };
            AutomationProperties.SetName(mark, SessionAccessibleText(span, column.MultiDay));
            Position(mark, bounds.X, bounds.Y, layer);
            double dx = bounds.Width < 8 ? 1.5 : 0;
            double dy = bounds.Height < 10 ? 2.5 : 0;
            var hit = new Rect(bounds.X - dx, bounds.Y - dy, bounds.Width + dx * 2, bounds.Height + dy * 2);
            sessionMarks.Add(new(mark, span, bounds, hit, radius, opacity, column));
        }

        if (!column.MultiDay)
        {
            double maxWidth = Math.Clamp(slot * 0.66, 6, 26);
            foreach (var mark in StatisticsSessionLayout.ArrangeDay(bucket.Sessions, axis, height))
            {
                double total = mark.LaneCount == 1 ? maxWidth : Math.Min(slot - 2, Math.Max(maxWidth, slot * 0.8));
                double lane = total / mark.LaneCount;
                double gap = mark.LaneCount > 1 ? Math.Clamp(lane * 0.16, 1.5, 3) : 0;
                Add(mark, column.Left + (slot - total) / 2 + mark.Lane * lane + gap / 2, Math.Max(2.5, lane - gap));
            }
            return;
        }

        int days = bucket.End.DayNumber - bucket.Start.DayNumber + 1;
        double pad = Math.Min(4, slot * 0.08);
        double inner = Math.Max(4, slot - 2 * pad);
        double pill = Math.Clamp(inner / days * 0.88, 2.2, 8);
        foreach (var day in bucket.Sessions.GroupBy(span => span.CycleDate))
        {
            int offset = Math.Clamp(day.Key.DayNumber - bucket.Start.DayNumber, 0, days - 1);
            double center = column.Left + pad + (offset + 0.5) / days * inner;
            foreach (var mark in StatisticsSessionLayout.ArrangeDay(day, axis, height))
            {
                double width = mark.LaneCount == 1 ? pill : Math.Max(3, Math.Min(pill * 0.78, inner / mark.LaneCount));
                double gap = mark.LaneCount > 1 ? 1.2 : 0;
                double total = mark.LaneCount * width + (mark.LaneCount - 1) * gap;
                double left = Math.Clamp(center - total / 2, column.Left + 1,
                    Math.Max(column.Left + 1, column.Left + slot - total - 1));
                Add(mark, left + mark.Lane * (width + gap), width);
            }
        }
    }

    private SessionColumn BindSessionColumn(StatisticsSessionBucket bucket, Button target, Border focus, double left)
    {
        bool multiDay = bucket.Start < bucket.End;
        string dateHeading = multiDay ? $"{bucket.Start:M/d} – {bucket.End:M/d}" : $"{bucket.Start:M月d日}";
        var sessions = bucket.Sessions.DistinctBy(span => span.SessionKey, StringComparer.Ordinal).ToArray();
        string Description(StatisticsSessionSpan span) => SessionAccessibleText(span, multiDay);

        var preview = string.Join("，", sessions.Take(4).Select(Description));
        AutomationProperties.SetName(target, $"{dateHeading}，{preview}，共 {sessions.Length} 次会话，打开详情");
        AutomationProperties.SetAutomationId(target, $"StatisticsSessions:{bucket.Start:yyyy-MM-dd}");
        target.GotFocus += (_, _) =>
        {
            Canvas.SetLeft(focus, left);
            focus.Opacity = target.FocusState == FocusState.Keyboard ? 1 : 0;
        };
        target.LostFocus += (_, _) => focus.Opacity = 0;

        void OpenFlyout()
        {
            ShowSessionMark(null);
            var list = new ListView
            {
                SelectionMode = ListViewSelectionMode.None,
                MaxHeight = 228,
                ItemsSource = sessions.Select(Description).ToArray()
            };
            var heading = new TextBlock { Text = dateHeading, FontWeight = FontWeights.SemiBold };
            new Flyout
            {
                Content = new StackPanel { Width = 296, Spacing = 6, Children = { heading, list } }
            }.ShowAt(target);
        }

        target.Click += (_, _) => OpenFlyout();
        return new(left, multiDay, OpenFlyout);
    }

    private void AddSessionHover(double plotLeft, double plotBottom, double chartHeight, Border tint)
    {
        const double dimmedOpacity = 0.25;

        var highlightLayer = new Canvas { IsHitTestVisible = false };
        var primaryOutline = new Border
        {
            BorderBrush = Ink,
            BorderThickness = new(1.5),
            CornerRadius = new(4),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false
        };
        AutomationProperties.SetAutomationId(primaryOutline, "StatisticsSessionHighlight");
        highlightLayer.Children.Add(primaryOutline);

        var swatch = new Border
        {
            Width = 8,
            Height = 8,
            CornerRadius = new(4),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new(0, 1, 0, 0)
        };
        var titleBlock = CreateReadoutValue(13.5);
        titleBlock.MaxLines = 2;
        titleBlock.TextTrimming = TextTrimming.CharacterEllipsis;
        var titleRow = new Grid { ColumnSpacing = 7 };
        titleRow.DefineColumns(GridLength.Auto, ResponsiveGrid.Star);
        titleRow.Children.Add(swatch);
        Grid.SetColumn(titleBlock, 1);
        titleRow.Children.Add(titleBlock);

        var timeBlock = AxisLabel("");
        timeBlock.TextWrapping = TextWrapping.Wrap;

        var readout = CreateReadout(titleRow, timeBlock, new(11, 8, 11, 9), spacing: 3);
        AutomationProperties.SetAutomationId(readout, "StatisticsSessionReadout");

        Surface.Children.Add(highlightLayer);
        Surface.Children.Add(readout);

        SessionMarkEntry? hovered = null;

        void Outline(Border frame, SessionMarkEntry entry)
        {
            var bounds = entry.CanvasBounds;
            frame.Width = bounds.Width + 4;
            frame.Height = bounds.Height + 4;
            frame.CornerRadius = new(Math.Min(4.5, entry.CornerRadius + 1.5));
            Canvas.SetLeft(frame, bounds.Left - 2);
            Canvas.SetTop(frame, bounds.Top - 2);
        }

        showSessionMark = active =>
        {
            if (ReferenceEquals(hovered, active)) return;
            tint.Opacity = 0;
            var previous = hovered?.Span.SessionKey;
            hovered = active;
            while (highlightLayer.Children.Count > 1) highlightLayer.Children.RemoveAt(1);

            // Entering and leaving changes all marks. While moving, only the two
            // affected sessions need COM property writes (possibly across days).
            foreach (var entry in sessionMarks)
            {
                bool match = active is not null && entry.Span.SessionKey == active.Span.SessionKey;
                if (active is not null && previous is not null && !match && entry.Span.SessionKey != previous)
                    continue;
                if (!HighContrast)
                    entry.Visual.Opacity = active is null ? entry.RestOpacity : match ? 1 : dimmedOpacity;
                Canvas.SetZIndex(entry.Visual, match ? 10 : 0);
                if (!match || ReferenceEquals(entry, active)) continue;
                var peer = new Border { BorderBrush = Ink, BorderThickness = new(1.5), IsHitTestVisible = false };
                Outline(peer, entry);
                highlightLayer.Children.Add(peer);
            }
            primaryOutline.Visibility = readout.Visibility = VisibilityFor.When(active is not null);
            if (active is null) return;
            if (!HighContrast && !active.Column.MultiDay)
            {
                Canvas.SetLeft(tint, active.Column.Left + 1);
                tint.Opacity = 0.045;
            }
            Outline(primaryOutline, active);
            swatch.Background = SessionBrush(active.Span.ColorIndex);
            titleBlock.Text = active.Span.GameName;
            timeBlock.Text = FormatSessionRange(active.Span, active.Column.MultiDay);
            PlaceSessionReadout(readout, active.CanvasBounds, plotLeft, plotBottom, chartHeight);
        };
    }

    private SessionMarkEntry? FindEntryAt(Point point)
    {
        // A direct hit always wins over the expanded touch area of a very small mark.
        // Keep the first mark in drawing order on ties.
        SessionMarkEntry? best = null;
        bool exact = false;
        double score = double.PositiveInfinity;
        foreach (var entry in sessionMarks)
        {
            if (!entry.HitBounds.Contains(point)) continue;
            var b = entry.CanvasBounds;
            bool inside = b.Contains(point);
            if (exact && !inside) continue;
            double x = point.X - (b.X + b.Width / 2), y = point.Y - (b.Y + b.Height / 2);
            double distance = x * x + y * y + (inside ? b.Width * b.Height * 0.01 : 0);
            if (inside == exact && distance >= score) continue;
            best = entry;
            score = distance;
            exact = inside;
        }
        return best;
    }

    private void PlaceSessionReadout(Border readout, Rect anchor, double plotLeft, double plotBottom,
        double chartHeight)
    {
        const double gap = 10, pad = 4;
        double width = ActualWidth;
        double left = anchor.Left - pad - gap;
        double right = width - anchor.Right - pad - gap;
        bool beside = Math.Max(left, right) >= 136;
        bool placeRight = right >= 220 || right >= anchor.Left - plotLeft - gap;
        double available = beside ? (placeRight ? right : left) : width - 2 * pad;

        readout.MaxWidth = Math.Clamp(available, 120, beside ? Math.Min(256, width - 2 * pad) : 256);
        readout.Measure(new Size(readout.MaxWidth, chartHeight));
        var size = readout.DesiredSize;
        double x, y;
        if (beside)
        {
            x = placeRight ? anchor.Right + gap : anchor.Left - size.Width - gap;
            y = anchor.Top + (anchor.Height - size.Height) / 2;
        }
        else
        {
            // In a narrow chart try above, then below; otherwise prefer the larger gap.
            x = anchor.Left + (anchor.Width - size.Width) / 2;
            double above = anchor.Top - gap, below = chartHeight - anchor.Bottom - gap;
            if (above >= size.Height)
                y = above - size.Height;
            else if (below >= size.Height)
                y = anchor.Bottom + gap;
            else y = above >= below ? 2 : chartHeight - size.Height - 2;
        }
        double bottom = beside ? plotBottom : chartHeight - 2;
        Canvas.SetLeft(readout, Math.Clamp(x, pad, Math.Max(pad, width - size.Width - pad)));
        Canvas.SetTop(readout, Math.Clamp(y, 2, Math.Max(2, bottom - size.Height)));
    }

    internal static string FormatSessionRange(StatisticsSessionSpan span, bool includeDate)
    {
        var start = span.ActualStartLocal;
        var end = span.ActualEndLocal;
        bool endsAtExactMidnight = end.TimeOfDay == TimeSpan.Zero && end.Date > start.Date;
        string startClock = FormatLocalClock(start);
        string endClock = endsAtExactMidnight ? "24:00" : FormatLocalClock(end);

        if (!span.CrossesMidnight)
            return includeDate ? $"{start:M/d} {startClock}–{endClock}" : $"{startClock}–{endClock}";

        var last = end.AddTicks(-1).Date;
        if (!includeDate && (last - start.Date).Days == 1) return $"{startClock}–次日 {endClock}";
        return $"{start:M/d} {startClock}–{last:M/d} {endClock}";
    }

    private static string SessionAccessibleText(StatisticsSessionSpan span, bool multiDay)
        => $"{span.GameName}  {FormatSessionRange(span, multiDay)}";

    private static string FormatLocalClock(DateTime local)
        => local.Second == 0
            ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
            : local.ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    private static string ClockText(int seconds)
        => seconds % 60 == 0
            ? $"{seconds / 3600:00}:{seconds / 60 % 60:00}"
            : $"{seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}";
}
