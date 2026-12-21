using System.Collections.Immutable;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Controls.Primitives;
using TheOrder.Domain;
using TheOrder.Presentation;
using static TheOrder.WinUI.ShellDialog;

namespace TheOrder.WinUI.Views;

internal sealed partial class GameToolsView
{
    private readonly StackPanel records = Panel(), chart = Panel(), sessionRows = Panel(), correctionRows = Panel();
    private readonly ScrollPageFooter historyPageFooter = new();
    private int visibleRecords = 20;

    private StackPanel TimePage()
    {
        var date = new CalendarDatePicker
        {
            CornerRadius = new(8),
            MinHeight = 34,
            Header = "日期",
            Date = DateTimeOffset.Now,
            MaxDate = DateTimeOffset.Now,
            MinDate = new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.Zero)
        };
        var hours = new NumberBox
        {
            Header = "小时",
            Minimum = 0,
            Maximum = 8784,
            Value = 1,
            SmallChange = .5,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
        };
        var mode = new SelectedFirstComboBox { Header = "方式", OptionIndex = 0 };
        mode.Options.Add("补记时长");
        mode.Options.Add("将当天时长修正为");
        var note = new TextBox { Header = "备注（可选）", MaxLength = 2000 };
        var correction = Panel(date, mode, hours, note, Command("保存时长", async () =>
        {
            if (date.Date is not { } selected || !double.IsFinite(hours.Value))
                throw new InvalidDataException("请选择日期和有效时长。");
            await Commit((d, token) => library.AddManualTimeAsync(d, DateOnly.FromDateTime(selected.DateTime),
                checked((long)Math.Round(hours.Value * 3600)), note.Text, mode.OptionIndex == 1, token));
        }, "SaveManualPlaytime"));
        var correctionSection = new SmoothExpander
        {
            Header = "补记或修正时长",
            Content = correction,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        AutomationProperties.SetAutomationId(correctionSection, "ManualPlaytimeEditor");
        return Panel(DialogSection(chart), records, historyPageFooter, correctionSection);
    }

    public async Task RefreshTimeAsync()
    {
        var entry = details.Entry;
        try
        {
            // The dialog opens on the guide or assistant, never the history tab.
            var (report, recorded) = await Task.Run(() =>
                (PlaytimeStatistics.Build([entry], TimeZoneInfo.Local, cancellation),
                    entry.RecordedSessions), cancellation);
            if (cancellation.IsCancellationRequested || !ReferenceEquals(entry, details.Entry)) return;
            chart.Children.Clear();
            DrawStatistics(chart, report, false);
            DrawHistory(recorded, 0);
            historyPageFooter.LoadNext = () =>
            {
                if (cancellation.IsCancellationRequested || !ReferenceEquals(entry, details.Entry))
                    return Task.CompletedTask;
                var start = visibleRecords;
                visibleRecords += 20;
                DrawHistory(recorded, start);
                return Task.CompletedTask;
            };
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
    }

    private void DrawHistory(ImmutableArray<PlaySession> recorded, int start)
    {
        if (start == 0)
        {
            records.Children.Clear();
            sessionRows.Children.Clear();
            correctionRows.Children.Clear();
            if (!recorded.IsEmpty)
            {
                records.Children.Add(Label("最近游玩", 16));
                records.Children.Add(sessionRows);
            }
            if (!details.Entry.ManualPlaytime.IsEmpty)
            {
                records.Children.Add(Label("时长修正", 16));
                records.Children.Add(correctionRows);
            }
            if (records.Children.Count == 0) records.Children.Add(Label("还没有游玩记录。"));
        }
        for (int i = start; i < visibleRecords && i < recorded.Length; i++)
        {
            var session = recorded[recorded.Length - 1 - i];
            var started = DateTimeOffset.TryParse(session.StartedAt, out var stamp)
                ? stamp.ToLocalTime().ToString("yyyy-MM-dd  HH:mm")
                : "日期未记录";
            var row = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 7, 0, 7) };
            row.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.Children.Add(Label(started));
            var duration = Label(StatisticsPage.Hours(session.Seconds));
            Grid.SetColumn(duration, 1);
            row.Children.Add(duration);
            sessionRows.Children.Add(row);
            if (start > 0) InteractionMotion.RevealContent(row, .72f);
        }
        var corrections = details.Entry.ManualPlaytime;
        for (int i = start; i < visibleRecords && i < corrections.Length; i++)
        {
            var row = corrections[corrections.Length - 1 - i];
            var line = Label(
                $"{row.Date} · {row.Seconds / 3600d:+0.##;-0.##;0} 小时 · {row.Note}" + (row.Undone ? "（已撤回）" : ""));
            var panel = Panel(line);
            if (!row.Undone)
                panel.Children.Add(Command("撤回这条修正", () => Commit((d, token) =>
                    library.UndoManualTimeAsync(d, row.Id, token)), "UndoManual:" + row.Id));
            correctionRows.Children.Add(panel);
            if (start > 0) InteractionMotion.RevealContent(panel, .72f);
        }
        historyPageFooter.Update(visibleRecords < Math.Max(corrections.Length, recorded.Length)
            ? visibleRecords
            : (int?)null);
    }

    internal static void DrawStatistics(StackPanel target, PlaytimeReport report, bool weeks)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        int count = weeks ? 12 : 30;
        var start = weeks ? today.AddDays(-((int)today.DayOfWeek + 6) % 7).AddDays(-77) : today.AddDays(-29);
        int stride = weeks ? 7 : 1;
        var totals = new long[count];
        foreach (var day in report.Days)
        {
            int offset = day.Date.DayNumber - start.DayNumber;
            if (offset >= 0 && offset < count * stride)
                totals[offset / stride] = checked(totals[offset / stride] + day.Seconds);
        }
        static StackPanel Metric(string title, long seconds)
        {
            var amount = Label($"{seconds / 3600d:0.##} 小时", 26);
            amount.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            var pair = Panel(Label(title), amount);
            pair.Spacing = 2;
            return pair;
        }
        var summary = new TagFlowPanel { HorizontalSpacing = 48, VerticalSpacing = 8 };
        summary.Children.Add(Metric("累计游玩", report.TotalSeconds));
        summary.Children.Add(Metric(weeks ? "近 12 周" : "近 30 天", totals.Sum()));
        target.Children.Add(summary);
        var chart = new Grid { Height = totals.Any(x => x > 0) ? 144 : 36, ColumnSpacing = 4 };
        var max = Math.Max(1, totals.Max());
        for (int i = 0; i < totals.Length; i++)
        {
            chart.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
            var bar = new Border
            {
                Height = Math.Max(3, totals[i] * 140d / max),
                VerticalAlignment = VerticalAlignment.Bottom,
                Opacity = totals[i] > 0 ? 1 : .32,
                CornerRadius = new(4, 4, 2, 2),
                Background = (Brush)Microsoft.UI.Xaml.Application.Current.Resources["AccentFillColorDefaultBrush"]
            };
            Grid.SetColumn(bar, i);
            var text = $"{start.AddDays(i * stride):MM-dd} · {totals[i] / 3600d:0.##} 小时";
            AutomationProperties.SetName(bar, text);
            ToolTipService.SetToolTip(bar, text);
            chart.Children.Add(bar);
        }
        target.Children.Add(chart);
        target.Children.Add(Label($"{start:MM-dd} — {today:MM-dd}（本地时间）"));
        if (report.UnknownSeconds > 0)
            target.Children.Add(Label($"另有 {report.UnknownSeconds / 3600d:0.##} 小时缺少可归属日期，已计入累计。"));
        if (report.Days.Any(x => x.Estimated))
            target.Children.Add(Label("跨日记录按各天经过时间分配；未保存暂停区间的旧记录为估算。"));
    }
}
