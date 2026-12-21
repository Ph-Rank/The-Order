using System.Globalization;

namespace TheOrder.Application;

public sealed record StatisticsSessionSpan(
    string SessionKey,
    string GameId,
    string GameName,
    int ColorIndex,
    DateOnly CycleDate,
    int AxisStartSecond,
    int AxisEndSecond,
    DateTime ActualStartLocal,
    DateTime ActualEndLocal,
    bool CrossesMidnight,
    DateTimeOffset VisibleStart,
    DateTimeOffset VisibleEnd);

public sealed record StatisticsSessionBucket(
    DateOnly Start,
    DateOnly End,
    string Label,
    ImmutableArray<StatisticsSessionSpan> Sessions);

public sealed record StatisticsSessionTimelineData(
    StatisticsSessionAxis? Axis,
    ImmutableArray<StatisticsSessionBucket> Buckets)
{
    public static StatisticsSessionTimelineData Empty { get; } = new(null, []);
}

public readonly record struct StatisticsSessionAxis(int StartSecond, int EndSecond, int TickSeconds)
{
    public const int SecondsPerDay = 24 * Hour;
    private const int Hour = 3600;

    public bool CrossesMidnight => EndSecond > SecondsPerDay;
    public int SpanSeconds => EndSecond - StartSecond;

    public ImmutableArray<int> GetTicks()
    {
        var ticks = ImmutableArray.CreateBuilder<int>();
        int first = (int)Math.Ceiling((double)StartSecond / TickSeconds) * TickSeconds;
        for (int second = first; second <= EndSecond; second += TickSeconds)
            ticks.Add(second);
        if (ticks.Count == 0)
        {
            ticks.Add(StartSecond);
            if (EndSecond > StartSecond) ticks.Add(EndSecond);
        }
        return ticks.ToImmutable();
    }

    public static StatisticsSessionAxis? FromCoverage(IEnumerable<(int StartSecond, int EndSecond)> coverage,
        bool hasCrossMidnight)
    {
        var ranges = coverage
            .Select(item => (StartSecond: Math.Clamp(item.StartSecond, 0, SecondsPerDay),
                EndSecond: Math.Clamp(item.EndSecond, 0, SecondsPerDay)))
            .Where(item => item.EndSecond > item.StartSecond)
            .OrderBy(item => item.StartSecond)
            .ThenBy(item => item.EndSecond)
            .ToArray();
        if (ranges.Length == 0) return null;

        // Cut the 24h clock at its longest quiet stretch so evening and after-midnight play share one continuous axis.
        // When both daytime and overnight play exist, prefer a dawn/sleep cut so morning hours stay on the same day.
        int first = ranges[0].StartSecond, coveredThrough = ranges[0].EndSecond;
        (int Start, int Length) widest = (first, 0), dawn = default;
        foreach (var range in ranges.AsSpan(1))
        {
            int gap = range.StartSecond - coveredThrough;
            if (gap > widest.Length) widest = (range.StartSecond, gap);
            if (coveredThrough <= 9 * Hour && gap >= 2 * Hour && gap > dawn.Length)
                dawn = (range.StartSecond, gap);
            coveredThrough = Math.Max(coveredThrough, range.EndSecond);
        }
        int midnight = first + SecondsPerDay - coveredThrough;
        bool midnightGapWins = !hasCrossMidnight && midnight > 0 && midnight >= widest.Length;
        // Never cut through a recorded night if a daytime gap exists. Ties keep the first gap.
        if (midnightGapWins || widest.Length == 0)
            widest = (first, midnight);
        else if (widest.Start - widest.Length > 9 * Hour && dawn.Length > 0) widest = dawn;
        var (coverStart, largestGap) = widest;
        int span = SecondsPerDay - largestGap;
        int padding = Math.Max(Hour, 4 * Hour - span) / 2;
        int viewStart = FloorHour(coverStart - padding);
        int viewEnd = CeilHour(coverStart + span + padding);

        if (midnightGapWins)
        {
            // Keep strictly daytime/same-day sessions inside [00:00, 24:00] instead of needlessly wrapping past midnight.
            int duration = Math.Min(SecondsPerDay, viewEnd - viewStart);
            viewStart = Math.Clamp(viewStart, 0, SecondsPerDay - duration);
            viewEnd = viewStart + duration;
        }

        if (viewEnd - viewStart >= SecondsPerDay)
        {
            viewStart = FloorHour(coverStart);
            viewEnd = CeilHour(coverStart + span);
            if (viewEnd - viewStart >= SecondsPerDay)
            {
                viewStart = largestGap == 0 ? 6 * Hour : FloorHour(coverStart - largestGap / 2 + Hour / 2);
                viewEnd = viewStart + SecondsPerDay;
            }
        }

        int width = viewEnd - viewStart;
        int start = ((viewStart % SecondsPerDay) + SecondsPerDay) % SecondsPerDay;
        int step = width switch
        {
            <= 6 * Hour => Hour,
            <= 12 * Hour => 2 * Hour,
            <= 18 * Hour => 3 * Hour,
            _ => 4 * Hour
        };
        return new(start, start + width, step);
    }

    private static int FloorHour(int second) => (int)Math.Floor((double)second / Hour) * Hour;
    private static int CeilHour(int second) => (int)Math.Ceiling((double)second / Hour) * Hour;
}

internal sealed class StatisticsSessionTimeline(TimeZoneInfo zone)
{
    internal const int PaletteSize = 12;

    internal StatisticsSessionTimelineData Build(PlaytimeStatistics.Ledger[] games, DateOnly? requestedStart,
        ImmutableArray<StatisticsBucket> trendBuckets, CancellationToken cancellation)
    {
        if (trendBuckets.IsEmpty) return StatisticsSessionTimelineData.Empty;
        var today = trendBuckets[^1].End;
        var todayEndUtc = PlaytimeStatistics.Midnight(today.AddDays(1), zone);
        // Only sessions overlapping the visible dates need wall-clock segmentation.
        var extracted = new List<(PlaytimeStatistics.Ledger Ledger, string Key, List<WallSegment> Pieces,
            bool CrossesMidnight)>();
        var coverage = new List<(int StartSecond, int EndSecond)>();
        bool anyCrossMidnight = false;
        foreach (var ledger in games)
            foreach (var session in ledger.Sessions)
            {
                cancellation.ThrowIfCancellationRequested();
                if (session.Start >= todayEndUtc || session.First > today || session.Last < requestedStart)
                    continue;
                var end = session.End > todayEndUtc ? todayEndUtc : session.End;
                var pieces = SplitByOffsetTransitions(session.Start, end);
                if (pieces.Count == 0) continue;
                bool crosses = pieces[0].Start.Date != pieces[^1].End.AddTicks(-1).Date;
                anyCrossMidnight |= crosses;
                foreach (var segment in pieces)
                    CollectDailyCoverage(segment.Start, segment.End, coverage);
                var key = $"{ledger.Game.Id}:{session.Start.UtcTicks}:{end.UtcTicks}:{extracted.Count}";
                extracted.Add((ledger, key, pieces, crosses));
            }

        var axis = StatisticsSessionAxis.FromCoverage(coverage, anyCrossMidnight);
        if (axis is not { } resolvedAxis)
        {
            return new(null, [.. trendBuckets
                .Select(bucket => new StatisticsSessionBucket(bucket.Start, bucket.End, bucket.Label, []))]);
        }

        int cut = resolvedAxis.CrossesMidnight ? resolvedAxis.StartSecond : 0;
        bool isDaily = trendBuckets.All(bucket => bucket.Start == bucket.End);
        var windowStart = trendBuckets[0].Start;
        var windowEnd = trendBuckets[^1].End;
        var previousCycleDate = windowStart.AddDays(-1);
        // Slot zero is the day before the first daily bucket. A spanning night may make it visible.
        var grouped = new List<StatisticsSessionSpan>[trendBuckets.Length + 1];
        for (int i = 0; i < grouped.Length; i++) grouped[i] = [];
        foreach (var (ledger, key, wallSegments, crossesMidnight) in extracted)
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var (segStart, segEnd, offset) in wallSegments)
            {
                var segStartDate = DateOnly.FromDateTime(segStart);
                var cycle = (int)Math.Floor(segStart.TimeOfDay.TotalSeconds) < cut
                    ? segStartDate.AddDays(-1)
                    : segStartDate;
                while (CycleOrigin(cycle, cut) < segEnd)
                {
                    var dayStart = cycle.ToDateTime(TimeOnly.MinValue);
                    var axisStart = dayStart.AddSeconds(resolvedAxis.StartSecond);
                    var axisEnd = dayStart.AddSeconds(resolvedAxis.EndSecond);
                    var pieceStart = segStart > axisStart ? segStart : axisStart;
                    var pieceEnd = segEnd < axisEnd ? segEnd : axisEnd;

                    if (pieceEnd > pieceStart && cycle >= previousCycleDate && cycle <= windowEnd)
                    {
                        grouped[BucketFor(cycle)].Add(new(
                            key,
                            ledger.Game.Id,
                            ledger.Game.Name,
                            ledger.Color,
                            cycle,
                            (int)Math.Floor((pieceStart - dayStart).TotalSeconds),
                            (int)Math.Ceiling((pieceEnd - dayStart).TotalSeconds),
                            wallSegments[0].Start,
                            wallSegments[^1].End,
                            crossesMidnight,
                            new DateTimeOffset(pieceStart, offset),
                            new DateTimeOffset(pieceEnd, offset)));
                    }
                    cycle = cycle.AddDays(1);
                }
            }
        }

        int BucketFor(DateOnly cycle)
        {
            if (isDaily) return cycle.DayNumber - previousCycleDate.DayNumber;
            int left = 0, right = trendBuckets.Length - 1;
            while (left < right)
            {
                int middle = (left + right) / 2;
                if (trendBuckets[middle].End < cycle)
                    left = middle + 1;
                else right = middle;
            }
            return left + 1;
        }

        int firstBucket = grouped[0].Count == 0 ? 1 : 0;
        var result = ImmutableArray.CreateBuilder<StatisticsSessionBucket>(grouped.Length - firstBucket);
        for (int i = firstBucket; i < grouped.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var orderedSpans = grouped[i]
                .OrderBy(span => span.CycleDate)
                .ThenBy(span => span.AxisStartSecond)
                .ThenBy(span => span.AxisEndSecond)
                .ThenBy(span => span.GameId, StringComparer.Ordinal)
                .ThenBy(span => span.SessionKey, StringComparer.Ordinal)
                .ToImmutableArray();
            result.Add(i == 0
                ? new(previousCycleDate, previousCycleDate,
                    previousCycleDate.ToString("M/d", CultureInfo.InvariantCulture), orderedSpans)
                : new(trendBuckets[i - 1].Start, trendBuckets[i - 1].End, trendBuckets[i - 1].Label, orderedSpans));
        }

        return new(resolvedAxis, result.MoveToImmutable());
    }

    private static DateTime CycleOrigin(DateOnly cycleDate, int cutSeconds)
        => cycleDate.ToDateTime(TimeOnly.MinValue).AddSeconds(cutSeconds);

    private readonly record struct WallSegment(DateTime Start, DateTime End, TimeSpan Offset);

    private List<WallSegment> SplitByOffsetTransitions(DateTimeOffset startUtc, DateTimeOffset endUtc)
    {
        var pieces = new List<WallSegment>();
        SplitRange(startUtc.UtcTicks, endUtc.UtcTicks);
        return pieces;

        void SplitRange(long fromTicks, long toTicks)
        {
            if (toTicks <= fromTicks) return;
            var startOffset = zone.GetUtcOffset(new DateTimeOffset(fromTicks, TimeSpan.Zero));
            var lastOffset = zone.GetUtcOffset(new DateTimeOffset(toTicks - 1, TimeSpan.Zero));
            if (startOffset == lastOffset)
            {
                var localStart = new DateTime(fromTicks + startOffset.Ticks, DateTimeKind.Unspecified);
                var localEnd = new DateTime(toTicks + startOffset.Ticks, DateTimeKind.Unspecified);
                if (localEnd > localStart) pieces.Add(new(localStart, localEnd, startOffset));
                return;
            }

            long low = fromTicks, high = toTicks - 1;
            while (high - low > 1)
            {
                long mid = low + (high - low) / 2;
                if (zone.GetUtcOffset(new DateTimeOffset(mid, TimeSpan.Zero)) == startOffset)
                    low = mid;
                else high = mid;
            }
            SplitRange(fromTicks, high);
            SplitRange(high, toTicks);
        }
    }

    private static void CollectDailyCoverage(DateTime localStart, DateTime localEnd, List<(int StartSecond,
        int EndSecond)> coverage)
    {
        var day = DateOnly.FromDateTime(localStart);
        var lastDay = DateOnly.FromDateTime(localEnd.AddTicks(-1));
        for (; day <= lastDay; day = day.AddDays(1))
        {
            var dayStart = day.ToDateTime(TimeOnly.MinValue);
            var dayEnd = dayStart.AddDays(1);
            var segStart = localStart > dayStart ? localStart : dayStart;
            var segEnd = localEnd < dayEnd ? localEnd : dayEnd;
            int s = Math.Clamp((int)Math.Floor((segStart - dayStart).TotalSeconds), 0,
                StatisticsSessionAxis.SecondsPerDay);
            int e = Math.Clamp((int)Math.Ceiling((segEnd - dayStart).TotalSeconds), 0,
                StatisticsSessionAxis.SecondsPerDay);
            if (e > s) coverage.Add((s, e));
        }
    }
}
