using System.Globalization;

namespace TheOrder.Application;

public enum StatisticsPeriod { Last7Days, Last30Days, ThisYear, AllTime }

public sealed record StatisticsRequest(ImmutableArray<LibraryEntry> Entries, StatisticsPeriod Period,
    DateOnly Today, TimeZoneInfo Zone, string? GameId = null);

public sealed record StatisticsBucket(DateOnly Start, DateOnly End, string Label, long Seconds);

public sealed record StatisticsGame(string Id, string Name, long Seconds);

public sealed record StatisticsStatus(string Key, string Name, int Count);

public sealed record StatisticsWeekday(string Name, long Seconds);

public sealed record StatisticsDashboard(DateOnly Start, DateOnly End, int LibraryCount,
    long LifetimeSeconds, long PeriodSeconds,
    int ActiveDays, int PlayedGames, long UnknownSeconds, long FutureSeconds, long ManualSeconds, bool Estimated,
    string IntervalLabel, ImmutableArray<StatisticsBucket> Trend, ImmutableArray<StatisticsGame> Games,
    ImmutableArray<StatisticsStatus> Statuses, ImmutableArray<StatisticsWeekday> Weekdays,
    ImmutableArray<DailyPlaytime> Days)
{
    public StatisticsSessionTimelineData SessionTimeline { get; init; } = StatisticsSessionTimelineData.Empty;
    public int CompletedGames => Statuses.First(x => x.Key == "completed").Count;
}

// Read-only projection of the same ledger used by the per-game editor. Never invent dates
// for imported totals, count installations as games, or infer completion from playtime.
public sealed class StatisticsDashboardBuilder
{
    private readonly PlaytimeStatistics.Ledger[] history;
    private readonly TimeZoneInfo zone;

    public StatisticsDashboardBuilder(ImmutableArray<LibraryEntry> entries, TimeZoneInfo zone,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(zone);
        this.zone = zone;
        cancellation.ThrowIfCancellationRequested();
        history = PlaytimeStatistics.Analyze(entries, zone, true, cancellation);
        // Assign once, before filtering: a game keeps its color across every period and scope.
        int i = 0;
        foreach (var ledger in history.OrderBy(x => x.Earliest).ThenBy(x => x.Game.Id, StringComparer.Ordinal))
            ledger.Color = i++ % StatisticsSessionTimeline.PaletteSize;
    }

    public static StatisticsDashboard Build(StatisticsRequest request, CancellationToken cancellation = default)
        => new StatisticsDashboardBuilder(request.Entries, request.Zone, cancellation)
            .Project(request.Period, request.Today, request.GameId, cancellation);

    public StatisticsDashboard Project(StatisticsPeriod period, DateOnly today, string? gameId,
        CancellationToken cancellation)
    {
        if (!Enum.IsDefined(period) || today.Year is < 2 or > 9998)
            throw new ArgumentOutOfRangeException(nameof(period));
        cancellation.ThrowIfCancellationRequested();
        var entries = gameId is null ? history : Array.Find(history, x => x.Game.Id == gameId) is { } one ? [one] : [];
        DateOnly? requestedStart = period switch
        {
            StatisticsPeriod.Last7Days => today.AddDays(-6),
            StatisticsPeriod.Last30Days => today.AddDays(-29),
            StatisticsPeriod.ThisYear => new DateOnly(today.Year, 1, 1),
            _ => null
        };
        var start = requestedStart ?? entries.SelectMany(x => x.Days).Where(x => x.Date <= today)
            .Select(x => x.Date).DefaultIfEmpty(today.AddDays(-29)).Min();
        var windows = Windows(start, today, period, out var interval);
        var values = new long[windows.Length];
        var weekdaySeconds = new long[7];
        var ranked = new List<StatisticsGame>();
        var days = new List<DailyPlaytime>();
        long total = 0, manual = 0, future = 0;
        bool estimated = false;
        foreach (var ledger in entries)
        {
            cancellation.ThrowIfCancellationRequested();
            long played = 0;
            foreach (var day in ledger.Days)
            {
                cancellation.ThrowIfCancellationRequested();
                if (day.Date > today)
                {
                    future = checked(future + day.Seconds);
                    continue;
                }
                if (day.Date < start) continue;
                days.Add(day);
                played = checked(played + day.Seconds);
                manual = checked(manual + day.ManualSeconds);
                estimated |= day.Estimated;
            }
            if (played != 0) ranked.Add(new(ledger.Game.Id, ledger.Game.Name, played));
        }

        // The details already need this order. Fold each date into the trend once, newest first.
        var ordered = days.OrderByDescending(x => x.Date).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.GameId, StringComparer.Ordinal).ToImmutableArray();
        int bucket = windows.Length - 1, activeDays = 0;
        for (int i = 0; i < ordered.Length;)
        {
            var date = ordered[i].Date;
            long seconds = 0;
            do
            {
                seconds = checked(seconds + ordered[i++].Seconds);
            }
            while (i < ordered.Length && ordered[i].Date == date);
            if (seconds > 0) activeDays++;
            while (windows[bucket].Start > date) bucket--;
            checked
            {
                values[bucket] += seconds;
                weekdaySeconds[((int)date.DayOfWeek + 6) % 7] += seconds;
                total += seconds;
            }
        }
        var games = ranked.OrderByDescending(x => x.Seconds).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Id, StringComparer.Ordinal).ToImmutableArray();
        var counts = entries.CountBy(e => e.Game.Status).ToDictionary();
        var statuses = GameProgress.Ordered.Select(key =>
            new StatisticsStatus(key, GameProgress.Label(key), counts.GetValueOrDefault(key))).ToImmutableArray();
        var weekdays = new[] { "周一", "周二", "周三", "周四", "周五", "周六", "周日" }
            .Select((name, index) => new StatisticsWeekday(name, weekdaySeconds[index])).ToImmutableArray();
        var trend = windows.Select((x, i) => new StatisticsBucket(x.Start, x.End, x.Label, values[i]))
            .ToImmutableArray();
        return new(start, today, entries.Length, entries.Sum(x => x.Game.EffectivePlaySeconds), total,
            activeDays, games.Count(x => x.Seconds > 0),
            entries.Sum(x => x.Unknown), future, manual, estimated, interval,
            trend, games, statuses, weekdays, ordered)
        {
            SessionTimeline = new StatisticsSessionTimeline(zone).Build(entries, requestedStart, trend, cancellation)
        };
    }

    private static ImmutableArray<(DateOnly Start, DateOnly End,
        string Label)> Windows(DateOnly start, DateOnly end, StatisticsPeriod period, out string interval)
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
                label = lastYear > cursor.Year
                    ? $"{cursor.Year}–{lastYear}"
                    : cursor.Year.ToString(CultureInfo.InvariantCulture);
            }
            else if (months)
            {
                next = new DateOnly(cursor.Year, cursor.Month, 1).AddMonths(1);
                label = start.Year == end.Year
                    ? $"{cursor.Month}月"
                    : cursor.ToString("yy/MM", CultureInfo.InvariantCulture);
            }
            else
            {
                next = cursor.AddDays(span > 31 ? 7 : 1);
                label = cursor.ToString("M/d", CultureInfo.InvariantCulture);
            }
            var stop = next.AddDays(-1) < end ? next.AddDays(-1) : end;
            result.Add((cursor, stop, label));
            if (stop == end) break;
            cursor = next;
        }
        return result.ToImmutable();
    }
}
