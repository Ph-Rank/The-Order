using System.Globalization;

namespace TheOrder.Application.Migrations;

internal sealed record MigrationHistoryAddition(long AdditionalSeconds, long DuplicateSeconds, long NewlyDatedSeconds,
    ImmutableArray<PlaySession> Sessions, ImmutableArray<ManualPlaytime> ManualPlaytime,
    ImportedHistoryDates Coverage, ImmutableArray<string> Warnings);

// Works only with the validated normalized model. No source files, game folders or
// clocks are consulted. Daily totals stay daily totals; only real intervals become sessions.
internal sealed class MigrationHistoryDates
{
    internal const string DailyNote = "导入的来源按日累计；非真实会话。";
    private const string PreviewTime = "2000-01-01T00:00:00.000Z";

    internal static DateTimeOffset? LastPlayed(ImportGame source)
        => source.Sessions.Select(s => (DateTimeOffset?)s.End).Append(source.LastPlayed).Max();

    private static string DayId(string manager, string record, DateOnly date)
        => ImportHash.GuidFor(manager + ":" + record + ":day:" + Day(date));

    private static string SessionId(string manager, string record, ImportSession session)
        => ImportHash.GuidFor(manager + ":" + record + ":session:" + session.SourceId);

    // Record evidence alongside each imported row so that both always use the same id.
    internal static (LibraryEntry Entry, ImportedHistoryDates? Dates) Import(
        LibraryEntry entry, string manager, ImportGame game, string now)
    {
        if (game.Sessions.IsEmpty && game.Days.IsEmpty)
        {
            var undated = entry with
            {
                TotalPlaySeconds = game.TotalSeconds,
                PlayCount = game.PlayCount ?? 0,
                Sessions = [],
                ManualPlaytime = []
            };
            return (undated, null);
        }

        var sessions = ImmutableArray.CreateBuilder<PlaySession>(game.Sessions.Length);
        var sessionReceipts = ImmutableArray.CreateBuilder<ImportedSessionCoverage>(game.Sessions.Length);
        foreach (var session in game.Sessions)
        {
            var id = SessionId(manager, game.SourceId, session);
            sessions.Add(ToSession(id, session));
            sessionReceipts.Add(Receipt(session, id, "imported"));
        }

        var manual = ImmutableArray.CreateBuilder<ManualPlaytime>(game.Days.Length);
        var dayReceipts = ImmutableArray.CreateBuilder<ImportedDayCoverage>(game.Days.Length);
        long total = game.TotalSeconds;
        foreach (var day in game.Days)
        {
            var id = DayId(manager, game.SourceId, day.Date);
            var date = Day(day.Date);
            manual.Add(new(id, date, day.Seconds, DailyNote, now));
            dayReceipts.Add(new(date, day.Seconds, id));
            // Daily evidence is already counted via ManualPlaytime.
            total = checked(total - day.Seconds);
        }

        var updated = entry with
        {
            TotalPlaySeconds = total,
            PlayCount = game.PlayCount ?? 0,
            Sessions = sessions.MoveToImmutable(),
            ManualPlaytime = manual.MoveToImmutable()
        };
        return (updated, new(game.TotalSeconds, dayReceipts.MoveToImmutable(), sessionReceipts.MoveToImmutable()));
    }

    private static PlaySession ToSession(string id, ImportSession session)
        => new(id, NativeSession.Format(session.Start), NativeSession.Format(session.End), session.Seconds);

    private readonly Dictionary<string, ImportedDayCoverage> days;
    private readonly Dictionary<string, ImportedSessionCoverage> receipts;
    private readonly Dictionary<string, PlaySession> sessions;
    private readonly Dictionary<string, ManualPlaytime> manual;
    private readonly HashSet<SessionStamp> receiptStamps;
    private readonly HashSet<string> warnings = new(StringComparer.Ordinal);
    private readonly SessionIntervals knownIntervals;
    private long sourceRemaining;
    private long undatedRemaining;
    private long newlyDated;

    internal static MigrationHistoryAddition Build(LibraryEntry target, string manager, ImportGame source,
        string now = PreviewTime)
    {
        var previous = target.MigrationOrigins.SingleOrDefault(o => o.Manager == manager && o.RecordId == source.SourceId);
        long accounted = MigrationReview.Accounted(previous);
        var coverage = previous?.HistoryDates ?? Bootstrap(target, manager, source, previous, accounted);
        long ceiling = Math.Max(accounted, source.TotalSeconds);
        long delta = ceiling - accounted;
        if (source.Days.IsEmpty && source.Sessions.IsEmpty && coverage.Days.IsEmpty && coverage.Sessions.IsEmpty)
            return new(delta, 0, 0, target.Sessions, target.ManualPlaytime, new(ceiling, [], []), []);

        var dates = new MigrationHistoryDates(target, coverage, ceiling);
        return dates.Allocate(manager, source, now, target, accounted, ceiling);
    }

    private MigrationHistoryDates(LibraryEntry target, ImportedHistoryDates coverage, long ceiling)
    {
        days = coverage.Days.ToDictionary(d => d.Date, StringComparer.Ordinal);
        receipts = coverage.Sessions.ToDictionary(s => s.SourceKey, StringComparer.Ordinal);
        sessions = target.Sessions.ToDictionary(s => s.Id, StringComparer.Ordinal);
        manual = target.ManualPlaytime.ToDictionary(d => d.Id, StringComparer.Ordinal);
        knownIntervals = new(target.Sessions);
        receiptStamps = receipts.Values.Select(Stamp).ToHashSet();
        sourceRemaining = Math.Max(0, ceiling - days.Values.Sum(d => d.Seconds) - receipts.Values.Sum(s => s.Seconds));
    }

    private MigrationHistoryAddition Allocate(string manager, ImportGame source, string now,
        LibraryEntry target, long accounted, long ceiling)
    {
        // Only a first contribution can prove that these exact seconds have not
        // already been credited. A later snapshot might be incomplete.
        long delta = ceiling - accounted;
        long duplicate = 0;
        if (accounted == 0)
        {
            foreach (var session in source.Sessions)
                if (knownIntervals.Exact.ContainsKey(Stamp(session))) duplicate += session.Seconds;
            duplicate = Math.Min(delta, duplicate);
            delta -= duplicate;
            if (duplicate > 0) warnings.Add("IDENTICAL_SESSIONS_DEDUPLICATED");
        }

        // Real intervals take precedence over daily totals. Shared or overlapping
        // intervals consume source evidence without creating additional dated time.
        undatedRemaining = Math.Max(0, target.TotalPlaySeconds + delta - target.Sessions.Sum(s => s.Seconds));
        foreach (var session in source.Sessions.OrderBy(s => s.Start))
            AddSession(manager, source.SourceId, session);
        foreach (var day in source.Days.OrderBy(d => d.Date))
            AddDay(manager, source.SourceId, day, now);

        return new(delta, duplicate, newlyDated, [.. sessions.Values], [.. manual.Values],
            new(ceiling, [.. days.Values.OrderBy(d => d.Date, StringComparer.Ordinal)],
                [.. receipts.Values.OrderBy(s => s.SourceKey, StringComparer.Ordinal)]),
            [.. warnings.Order(StringComparer.Ordinal)]);
    }

    private void AssignDate(long seconds)
    {
        sourceRemaining -= seconds;
        undatedRemaining -= seconds;
        newlyDated += seconds;
    }

    private void AddSession(string manager, string record, ImportSession session)
    {
        // Some exporters renumber sessions. Match the interval and measured
        // duration before looking up an id that might have changed.
        var stamp = Stamp(session);
        if (receiptStamps.Contains(stamp)) return;
        string key = ImportHash.Text(session.SourceId);
        if (receipts.TryGetValue(key, out var receipt))
        {
            ExtendSession(session, receipt);
            return;
        }

        if (session.Seconds > sourceRemaining || receipts.Count >= MigrationLineage.MaxDatedRows)
        {
            warnings.Add("SOURCE_DATES_EXCEED_UNALLOCATED_CONTRIBUTION");
            return;
        }

        if (knownIntervals.Exact.TryGetValue(stamp, out var shared))
        {
            receipts.Add(key, Receipt(session, shared, "shared", key));
            sourceRemaining -= session.Seconds;
            warnings.Add("IDENTICAL_SESSION_DATE_ALREADY_PRESENT");
        }
        else if (knownIntervals.Overlaps(session))
        {
            receipts.Add(key, Receipt(session, null, "overlap", key));
            sourceRemaining -= session.Seconds;
            warnings.Add("OVERLAPPING_SESSION_KEPT_UNDATED");
        }
        else
        {
            if (session.Seconds > undatedRemaining || sessions.Count >= MigrationLineage.MaxDatedRows)
            {
                warnings.Add("SOURCE_DATES_EXCEED_UNALLOCATED_CONTRIBUTION");
                return;
            }
            var id = SessionId(manager, record, session);
            if (!sessions.TryAdd(id, ToSession(id, session)))
            {
                warnings.Add("SOURCE_SESSION_ID_COLLISION");
                return;
            }
            receipts.Add(key, Receipt(session, id, "imported", key));
            AssignDate(session.Seconds);
        }
        receiptStamps.Add(stamp);
    }

    private void ExtendSession(ImportSession session, ImportedSessionCoverage receipt)
    {
        long increase = session.Seconds - receipt.Seconds;
        if (receipt.Disposition != "imported" || receipt.TargetId is null ||
            !sessions.TryGetValue(receipt.TargetId, out var owned) || !Unchanged(owned, receipt) ||
            Start(receipt) != session.Start || End(receipt) > session.End || increase <= 0)
        {
            warnings.Add("SOURCE_SESSION_REVISED_OR_LOCAL_RECORD_EDITED");
            return;
        }
        if (increase > sourceRemaining || increase > undatedRemaining || knownIntervals.Overlaps(session, owned.Id))
        {
            warnings.Add("SOURCE_SESSION_CHANGE_NOT_ATTRIBUTABLE");
            return;
        }
        sessions[owned.Id] = owned with { EndedAt = NativeSession.Format(session.End), Seconds = session.Seconds };
        receiptStamps.Remove(Stamp(receipt));
        receiptStamps.Add(Stamp(session));
        receipts[receipt.SourceKey] = Receipt(session, owned.Id, "imported", receipt.SourceKey);
        AssignDate(increase);
    }

    private void AddDay(string manager, string record, ImportDay day, string now)
    {
        string date = Day(day.Date);
        days.TryGetValue(date, out var receipt);
        long increase = day.Seconds - (receipt?.Seconds ?? 0);
        if (increase <= 0)
        {
            if (increase < 0) warnings.Add("SOURCE_DAILY_TOTAL_REVISED_EXISTING_DATE_PRESERVED");
            return;
        }
        if (increase > sourceRemaining || increase > undatedRemaining ||
            receipt is null && (days.Count >= MigrationLineage.MaxDatedRows || manual.Count >= MigrationLineage.MaxDatedRows))
        {
            warnings.Add("SOURCE_DATES_EXCEED_UNALLOCATED_CONTRIBUTION");
            return;
        }

        string id = receipt?.TargetId ?? DayId(manager, record, day.Date);
        if (receipt is not null)
        {
            if (!manual.TryGetValue(id, out var owned) || owned.Undone || owned.Date != date ||
                owned.Seconds != receipt.Seconds || owned.Note != DailyNote)
            {
                warnings.Add("LOCAL_DAILY_RECORD_EDIT_PRESERVED");
                return;
            }
            manual[id] = owned with { Seconds = day.Seconds };
        }
        else if (!manual.TryAdd(id, new(id, date, day.Seconds, DailyNote, now)))
        {
            warnings.Add("SOURCE_DAILY_ID_COLLISION");
            return;
        }

        days[date] = new(date, day.Seconds, id);
        AssignDate(increase);
    }

    internal static long AddedDailySeconds(LibraryEntry target, MigrationHistoryAddition addition)
        => ManualPlaytime.SumActive(addition.ManualPlaytime) - ManualPlaytime.SumActive(target.ManualPlaytime);

    internal static bool CanRepair(MigrationOrigin origin, bool reviewed, ImportGame source)
        => reviewed && origin is { HistoryDates: null, Review.HistoryChoice: "add-source-total" }
            && (!source.Days.IsEmpty || !source.Sessions.IsEmpty);

    private static ImportedHistoryDates Bootstrap(LibraryEntry target, string manager, ImportGame source,
        MigrationOrigin? previous, long accounted)
    {
        if (previous is null) return new(0, [], []);
        var days = target.ManualPlaytime.Where(d => d.Seconds > 0 && d.Note == DailyNote
            && DateOnly.TryParseExact(d.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date)
            && IsLegacyDayId(d.Id, manager, source.SourceId, date))
            .Select(d => new ImportedDayCoverage(d.Date, d.Seconds, d.Id)).ToImmutableArray();
        var known = target.Sessions.ToDictionary(s => s.Id, StringComparer.Ordinal);
        var sessions = source.Sessions.Where(s => known.TryGetValue(SessionId(manager, source.SourceId, s), out var t)
            && Same(t, s))
            .Select(s => Receipt(s, SessionId(manager, source.SourceId, s), "imported")).ToImmutableArray();
        // A damaged/edited legacy receipt must not turn local data into source credit.
        return days.Sum(d => d.Seconds) + sessions.Sum(s => s.Seconds) <= accounted
            ? new(accounted, days, sessions)
            : new(accounted, [], []);
    }

    private static bool IsLegacyDayId(string id, string manager, string record, DateOnly day)
        => id == DayId(manager, record, day) || new[] { CultureInfo.CurrentCulture, CultureInfo.InvariantCulture,
            CultureInfo.GetCultureInfo("en-US"), CultureInfo.GetCultureInfo("zh-CN"),
                CultureInfo.GetCultureInfo("ja-JP") }
                    .Any(c => id == ImportHash.GuidFor(manager + ":" + record + ":day:" + day.ToString(c)));

    private static string Day(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static ImportedSessionCoverage Receipt(ImportSession s, string? id, string disposition,
        string? key = null)
        => new(key ?? ImportHash.Text(s.SourceId), NativeSession.Format(s.Start), NativeSession.Format(s.End),
            s.Seconds, id, disposition);

    private static DateTimeOffset Start(ImportedSessionCoverage s) =>
        DateTimeOffset.Parse(s.StartedAt, CultureInfo.InvariantCulture);

    private static DateTimeOffset End(ImportedSessionCoverage s) =>
        DateTimeOffset.Parse(s.EndedAt, CultureInfo.InvariantCulture);

    private static bool Same(PlaySession current, ImportSession source)
        => (current.Native is null || current.Native.Lifecycle == SessionLifecycle.Completed)
            && Stamp(current) == Stamp(source);

    private static bool Unchanged(PlaySession a, ImportedSessionCoverage b) => a.Native is null &&
        a.Seconds == b.Seconds
        && DateTimeOffset.TryParse(a.StartedAt, out var start) && start == Start(b) &&
        DateTimeOffset.TryParse(a.EndedAt, out var end) && end == End(b);

    private readonly record struct SessionStamp(long Start, long End, long Seconds);

    private static SessionStamp Stamp(ImportSession s) => new(s.Start.UtcTicks, s.End.UtcTicks, s.Seconds);

    private static SessionStamp Stamp(ImportedSessionCoverage s) => new(Start(s).UtcTicks, End(s).UtcTicks, s.Seconds);

    private static SessionStamp? Stamp(PlaySession s) =>
        DateTimeOffset.TryParse(s.StartedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var start)
        && DateTimeOffset.TryParse(s.EndedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var end)
            ? new(start.UtcTicks, end.UtcTicks, s.Seconds)
            : null;

    private sealed class SessionIntervals
    {
        private readonly (string Id, SessionStamp Stamp)[] sorted;
        private readonly long[] maximumEnd;

        internal Dictionary<SessionStamp, string> Exact { get; }

        internal SessionIntervals(ImmutableArray<PlaySession> sessions)
        {
            // All intervals block overlap. Only measured history can prove an exact
            // duplicate. Preserve the first matching id in the original library order.
            Exact = new(sessions.Length);
            var intervals = new (string Id, SessionStamp Stamp)[sessions.Length];
            int count = 0;
            foreach (var session in sessions)
            {
                if (Stamp(session) is not { } stamp) continue;
                intervals[count++] = (session.Id, stamp);
                if (session.Native is null || session.Native.Lifecycle == SessionLifecycle.Completed)
                    Exact.TryAdd(stamp, session.Id);
            }

            if (count < intervals.Length) Array.Resize(ref intervals, count);
            Array.Sort(intervals, static (a, b) => a.Stamp.Start.CompareTo(b.Stamp.Start));
            sorted = intervals;
            maximumEnd = new long[count];
            long end = long.MinValue;
            for (int i = 0; i < count; i++)
            {
                end = Math.Max(end, sorted[i].Stamp.End);
                maximumEnd[i] = end;
            }
        }

        internal bool Overlaps(ImportSession source, string? except = null)
        {
            var stamp = MigrationHistoryDates.Stamp(source);
            int low = 0, high = sorted.Length;
            while (low < high)
            {
                var mid = low + (high - low) / 2;
                if (sorted[mid].Stamp.Start < stamp.End) low = mid + 1;
                else high = mid;
            }
            if (low == 0 || maximumEnd[low - 1] <= stamp.Start) return false;
            if (except is null) return true;
            // Extensions may ignore their own original interval; timestamps are
            // parsed once, and the prefix bound avoids unrelated earlier history.
            for (var n = low - 1; n >= 0 && maximumEnd[n] > stamp.Start; n--)
                if (sorted[n].Id != except && sorted[n].Stamp.End > stamp.Start) return true;
            return false;
        }
    }
}
