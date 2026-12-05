using System.Collections.Immutable;
using System.Globalization;
using TheOrder.Domain;

namespace TheOrder.Application;

public enum StatisticsPeriod { Last7Days, Last30Days, ThisYear, AllTime }
public sealed record StatisticsRequest(ImmutableArray<LibraryEntry> Entries, StatisticsPeriod Period, DateOnly Today, TimeZoneInfo Zone, string? GameId = null);
public sealed record StatisticsBucket(DateOnly Start, DateOnly End, string Label, long Seconds);
public sealed record StatisticsGame(string Id, string Name, long Seconds);
public sealed record StatisticsStatus(string Key, string Name, int Count);
public sealed record StatisticsWeekday(string Name, long Seconds);
public sealed record StatisticsDashboard(DateOnly Start, DateOnly End, int LibraryCount, long LifetimeSeconds, long PeriodSeconds,
    int ActiveDays, int PlayedGames, long UnknownSeconds, long FutureSeconds, long ManualSeconds, bool Estimated,
    string IntervalLabel, ImmutableArray<StatisticsBucket> Trend, ImmutableArray<StatisticsGame> Games,
    ImmutableArray<StatisticsStatus> Statuses, ImmutableArray<StatisticsWeekday> Weekdays, ImmutableArray<DailyPlaytime> Days)
{
    public StatisticsSessionTimelineData SessionTimeline { get; init; } = StatisticsSessionTimelineData.Empty;
    public int CompletedGames => Statuses.First(x => x.Key == "completed").Count;
}

// Read-only projection of the same ledger used by the per-game editor. Never invent dates
// for imported totals, count installations as games, or infer completion from playtime.
public static class StatisticsDashboardBuilder
{
    public static StatisticsDashboard Build(StatisticsRequest request, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(request.Zone);
        if (!Enum.IsDefined(request.Period) || request.Today.Year is < 2 or > 9998) throw new ArgumentOutOfRangeException(nameof(request));
        cancellation.ThrowIfCancellationRequested();
        var entries = request.GameId is null ? request.Entries : [.. request.Entries.Where(x => x.Id == request.GameId)];
        var today = request.Today;
        DateOnly? requestedStart = request.Period switch
        {
            StatisticsPeriod.Last7Days => today.AddDays(-6),
            StatisticsPeriod.Last30Days => today.AddDays(-29),
            StatisticsPeriod.ThisYear => new DateOnly(today.Year, 1, 1),
            _ => null
        };
        var sessions = new StatisticsSessionTimeline(request.Entries, request.Zone, requestedStart, today);
        var report = PlaytimeStatistics.Build(entries, request.Zone, cancellation, sessions);
        // The ledger supplies ascending dates. Advance through the disjoint chart buckets once.
        var start = requestedStart ?? (report.Days.IsEmpty || report.Days[0].Date > today ? today.AddDays(-29) : report.Days[0].Date);
        var windows = Windows(start, today, request.Period, out var interval);
        var values = new long[windows.Length]; var weekdaySeconds = new long[7];
        var byDay = new Dictionary<DateOnly, long>();
        var byGame = new Dictionary<string, (string Name, long Seconds)>(StringComparer.Ordinal);
        var days = new List<DailyPlaytime>();
        long period = 0, manual = 0, future = 0; bool estimated = false; int bucket = 0;
        foreach (var day in report.Days)
        {
            cancellation.ThrowIfCancellationRequested();
            if (day.Date > today) { future = checked(future + day.Seconds); continue; }
            if (day.Date < start) continue;
            while (windows[bucket].End < day.Date) bucket++;
            days.Add(day);
            checked
            {
                long seconds = day.Seconds;
                values[bucket] += seconds; weekdaySeconds[((int)day.Date.DayOfWeek + 6) % 7] += seconds;
                byDay[day.Date] = byDay.GetValueOrDefault(day.Date) + seconds;
                var game = byGame.GetValueOrDefault(day.GameId);
                byGame[day.GameId] = (game.Name ?? day.Name, game.Seconds + seconds);
                period += seconds; manual += day.ManualSeconds;
            }
            estimated |= day.Estimated;
        }
        var games = byGame.Select(x => new StatisticsGame(x.Key, x.Value.Name, x.Value.Seconds))
            .Where(x => x.Seconds != 0).OrderByDescending(x => x.Seconds).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Id, StringComparer.Ordinal).ToImmutableArray();
        var counts = entries.CountBy(e => e.Status).ToDictionary();
        var statuses = GameProgress.Ordered.Select(key => new StatisticsStatus(key, GameProgress.Label(key), counts.GetValueOrDefault(key))).ToImmutableArray();
        var weekdays = new[] { "周一", "周二", "周三", "周四", "周五", "周六", "周日" }
            .Select((name, index) => new StatisticsWeekday(name, weekdaySeconds[index])).ToImmutableArray();
        var trend = windows.Select((x, i) => new StatisticsBucket(x.Start, x.End, x.Label, values[i])).ToImmutableArray();
        return new(start, today, entries.Length, report.TotalSeconds, period, byDay.Count(x => x.Value > 0), games.Count(x => x.Seconds > 0),
            report.UnknownSeconds, future, manual, estimated, interval,
            trend, games, statuses, weekdays, [.. days.OrderByDescending(x => x.Date).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.GameId, StringComparer.Ordinal)])
        {
            SessionTimeline = sessions.Build(trend, cancellation)
        };
    }

    private static ImmutableArray<(DateOnly Start, DateOnly End, string Label)> Windows(DateOnly start, DateOnly end, StatisticsPeriod period, out string interval)
    {
        var result = ImmutableArray.CreateBuilder<(DateOnly, DateOnly, string)>();
        var span = end.DayNumber - start.DayNumber + 1;
        bool months = period == StatisticsPeriod.ThisYear || span > 120 && span <= 730;
        bool years = span > 730 && !months;
        interval = years ? "按年" : months ? "按月" : span > 31 ? "按周" : "按日";
        var cursor = start;
        int yearStep = Math.Max(1, (int)Math.Ceiling((end.Year - start.Year + 1) / 20d));
        while (cursor <= end)
        {
            DateOnly next;
            string label;
            if (years)
            {
                next = new DateOnly(Math.Min(9999, cursor.Year + yearStep), 1, 1);
                var lastYear = Math.Min(end.Year, next.Year - 1);
                label = lastYear > cursor.Year ? $"{cursor.Year}–{lastYear}" : cursor.Year.ToString(CultureInfo.InvariantCulture);
            }
            else if (months)
            {
                next = new DateOnly(cursor.Year, cursor.Month, 1).AddMonths(1);
                label = start.Year == end.Year ? $"{cursor.Month}月" : cursor.ToString("yy/MM", CultureInfo.InvariantCulture);
            }
            else { next = cursor.AddDays(span > 31 ? 7 : 1); label = cursor.ToString("M/d", CultureInfo.InvariantCulture); }
            var stop = next.AddDays(-1) < end ? next.AddDays(-1) : end;
            result.Add((cursor, stop, label));
            if (stop == end) break;
            cursor = next;
        }
        return result.ToImmutable();
    }
}
