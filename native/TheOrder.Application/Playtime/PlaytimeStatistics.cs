using System.Globalization;

namespace TheOrder.Application;

public sealed record DailyPlaytime(string GameId, string Name, DateOnly Date, long RecordedSeconds,
    long ManualSeconds, bool Estimated)
{
    public long Seconds => checked(RecordedSeconds + ManualSeconds);
}

public sealed record PlaytimeReport(ImmutableArray<DailyPlaytime> Days, long UnknownSeconds, long TotalSeconds);

public static class PlaytimeStatistics
{
    // Historical sessions do not store pause intervals. Cross-day allocation is labelled an estimate.
    // Only dated, terminal records enter charts, using credited seconds rather than wall time.
    public static PlaytimeReport Build(IEnumerable<LibraryEntry> entries, TimeZoneInfo zone,
        CancellationToken cancellation = default)
    {
        var games = Analyze(entries, zone, false, cancellation);
        return new([.. games.SelectMany(x => x.Days).OrderBy(x => x.Date)
            .ThenBy(x => x.GameId, StringComparer.Ordinal)],
            games.Sum(x => x.Unknown), games.Sum(x => x.Game.EffectivePlaySeconds));
    }

    internal readonly record struct Window(DateTimeOffset Start, DateTimeOffset End, DateOnly First, DateOnly Last);

    internal sealed record Ledger(LibraryEntry Game, DailyPlaytime[] Days, long Unknown,
        DateTimeOffset Earliest, Window[] Sessions)
    {
        internal int Color { get; set; }
    }

    internal static Ledger[] Analyze(IEnumerable<LibraryEntry> entries, TimeZoneInfo zone,
        bool includeSessions, CancellationToken cancellation)
    {
        var rows = new Dictionary<DateOnly, DailyPlaytime>();
        var sessions = new List<Window>();
        return entries.Select(AnalyzeGame).ToArray();

        Ledger AnalyzeGame(LibraryEntry e)
        {
            cancellation.ThrowIfCancellationRequested();
            rows.Clear();
            sessions.Clear();
            long attributed = 0;
            var earliest = DateTimeOffset.MaxValue;
            foreach (var s in e.Sessions)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!TryGetWindow(s, out var start, out var end)) continue;
                bool completed = s.Native is null or { Lifecycle: SessionLifecycle.Completed };
                if (completed && start < earliest) earliest = start;
                var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, zone).DateTime);
                var last = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(end.AddTicks(-1), zone).DateTime);
                if (first.Year is < 2 or > 9998 || last.Year > 9998) continue;
                var duration = Math.Min(s.Seconds, Math.Max(0, e.TotalPlaySeconds - attributed));
                if (duration > 0 && completed && includeSessions)
                    sessions.Add(new(start, end, first, last));
                if (first == last)
                {
                    attributed += duration;
                    Add(first, duration, 0, duration != s.Seconds);
                    continue;
                }
                long left = duration;
                var cursor = start;
                for (var day = first; day <= last; day = day.AddDays(1))
                {
                    var next = Midnight(day.AddDays(1), zone);
                    var stop = next < end ? next : end;
                    if (stop <= cursor) continue;
                    var seconds = day == last
                        ? left
                        : Math.Min(left, (long)((decimal)duration * (stop - cursor).Ticks / (end - start).Ticks));
                    left -= seconds;
                    cursor = stop;
                    attributed += seconds;
                    Add(day, seconds, 0, true);
                }
            }
            foreach (var m in e.ManualPlaytime.Where(m => !m.Undone))
                Add(DateOnly.ParseExact(m.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture), 0, m.Seconds, false);
            void Add(DateOnly day, long automatic, long manual, bool estimated)
            {
                rows[day] = rows.TryGetValue(day, out var old)
                    ? old with
                    {
                        RecordedSeconds = checked(old.RecordedSeconds + automatic),
                        ManualSeconds = checked(old.ManualSeconds + manual),
                        Estimated = old.Estimated || estimated
                    }
                    : new(e.Id, e.Name, day, automatic, manual, estimated);
            }
            return new(e, [.. rows.Values], Math.Max(0, e.TotalPlaySeconds - attributed), earliest, [.. sessions]);
        }
    }

    private static bool TryGetWindow(PlaySession session, out DateTimeOffset start, out DateTimeOffset end)
    {
        start = end = default;
        if (session.Seconds <= 0 || !session.IsRecorded()) return false;
        // ProcessGone seals confirmed samples. The accounting cutoff bounds those samples without asserting an exit time.
        if (session.Native is
            {
                Lifecycle: SessionLifecycle.Incomplete, Reason: SessionReason.ProcessGone,
                StartedAtUtc: { } observedStart, AccountingCutoffAtUtc: { } cutoff
            })
        {
            start = observedStart;
            end = cutoff;
        }
        else if (session.Native is not (null or { Lifecycle: SessionLifecycle.Completed })
            || !Parse(session.StartedAt, out start) || !Parse(session.EndedAt, out end))
            return false;
        return end > start && (end - start).TotalDays <= 367 && session.Seconds <= (end - start).TotalSeconds + 1;
    }

    private static bool Parse(string text, out DateTimeOffset value) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out value);

    internal static DateTimeOffset Midnight(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        // Some zones move clocks at midnight; pick the first real instant of that calendar date.
        for (var n = 0; zone.IsInvalidTime(local) && n < 180; n++) local = local.AddMinutes(1);
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }
}
