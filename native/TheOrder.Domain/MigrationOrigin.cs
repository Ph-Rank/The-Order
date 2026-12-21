using System.Collections.Immutable;
using System.Globalization;
using System.Text.RegularExpressions;

namespace TheOrder.Domain;

// Data lineage lives in the existing library document, in the same atomic commit as the data.
// Imported IDs are source assertions, not a NextMoe metadata binding or a remote verification.
public sealed record ImportedIdentity(string Provider, string Id);

public sealed record ImportedField(string Target, string SourceField, string ValueDigest);

public sealed record ImportedProgressUpdate(string Status, string DocumentDigest, string RecordDigest,
    string UpdatedAt);

// A source high-water mark and its dated contributions. These receipts are separate
// from the remote cache and survive an undone/deleted record without restoring it.
public sealed record ImportedDayCoverage(string Date, long Seconds, string TargetId);

public sealed record ImportedSessionCoverage(string SourceKey, string StartedAt, string EndedAt, long Seconds,
    string? TargetId, string Disposition);

public sealed record ImportedHistoryDates(long AccountedSeconds, ImmutableArray<ImportedDayCoverage> Days,
    ImmutableArray<ImportedSessionCoverage> Sessions);

public sealed record ImportedMigrationReview(string SourceRecordDigest, string DocumentDigest, string TargetKey,
    bool IdentityAndVersionConfirmed, string HistoryChoice, long BeforeSeconds, long AfterSeconds, string ReviewedAt)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? AccountedSourceSeconds { get; init; }
}

public sealed record MigrationOrigin(string Manager, string RecordId, string RecordDigest, string DocumentDigest,
    string Format, string ImportedAt, string OriginalTitle, ImmutableArray<string> Aliases,
    ImmutableArray<ImportedIdentity> Identities, ImmutableArray<ImportedField> Fields,
    string TimePrecision, long ReportedSeconds, long? ReportedPlayCount, string? LocalLastPlayed,
    string? LocalAddedAt, string? Edition, string? SourceTimeZone = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ImportedProgressUpdate? ProgressUpdate { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ImportedMigrationReview? Review { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public ImportedHistoryDates? HistoryDates { get; init; }
}

public static class MigrationLineage
{
    public static ImmutableArray<MigrationOrigin> Merge(ImmutableArray<MigrationOrigin> first,
        ImmutableArray<MigrationOrigin> second)
    {
        var result = first.ToList();
        foreach (var item in second)
        {
            int index = result.FindIndex(x => x.Manager == item.Manager && x.RecordId == item.RecordId);
            if (index < 0)
            {
                result.Add(item);
                continue;
            }
            var old = result[index];
            if (old.RecordDigest != item.RecordDigest)
                throw new InvalidDataException("Conflicting migration origin; manual review required.");
            if (old.HistoryDates is { } dates && item.HistoryDates is { } otherDates
                && (dates.AccountedSeconds != otherDates.AccountedSeconds || !dates.Days.SequenceEqual(otherDates.Days)
                    || !dates.Sessions.SequenceEqual(otherDates.Sessions)))
                throw new InvalidDataException("Conflicting imported history dates; manual review required.");
            var progress = old.ProgressUpdate;
            if (item.ProgressUpdate is { } next && (progress is null
                || GameProgress.Higher(progress.Status, next.Status) == next.Status
                && (progress.Status != next.Status || string.CompareOrdinal(next.UpdatedAt, progress.UpdatedAt) > 0)))
                progress = next;
            var review = old.Review;
            if (item.Review is { } newer
                && (review is null || string.CompareOrdinal(newer.ReviewedAt, review.ReviewedAt) > 0))
                review = newer;
            result[index] = old with
            {
                HistoryDates = old.HistoryDates ?? item.HistoryDates,
                ProgressUpdate = progress,
                Review = review
            };
        }
        var merged = result.ToImmutableArray();
        Validate(merged);
        return merged;
    }

    public static bool Digest(string? value) => value is not null &&
        Regex.IsMatch(value, "^[a-f0-9]{64}$", RegexOptions.CultureInvariant);

    public static bool Identity(ImportedIdentity value) => value is not null && value.Provider switch
    {
        "vndb" => CatalogIds.IsStoredVndb(value.Id),
        "bangumi" or "nextmoe" or "steam" => CatalogIds.IsStoredNumber(value.Id),
        _ => false
    };

    public const int MaxDatedRows = 10000;
    public const long MaxSeconds = 1_000_000_000_000;

    public static bool ValidIdentities(ImmutableArray<ImportedIdentity> identities)
    {
        if (identities.IsDefault || identities.Length > 16) return false;
        if (identities.IsEmpty) return true;

        var providers = new HashSet<string>(StringComparer.Ordinal);
        return identities.All(id => Identity(id) && providers.Add(id.Provider));
    }

    public static bool ValidSession(DateTimeOffset start, DateTimeOffset end, long seconds)
        => end > start && (end - start).TotalDays <= 366 && seconds > 0 && seconds <= (end - start).TotalSeconds;

    public static void Validate(ImmutableArray<MigrationOrigin> origins)
    {
        if (origins.IsDefault || origins.Length > 32)
            throw new InvalidDataException("Invalid migration lineage.");
        if (origins.IsEmpty) return;

        var ids = new HashSet<(string, string)>();
        foreach (var origin in origins)
        {
            if (origin is null || !MigrationFormats.Valid(origin.Manager, origin.Format) ||
                string.IsNullOrWhiteSpace(origin.RecordId) || origin.RecordId.Length > 200 ||
                !ids.Add((origin.Manager, origin.RecordId)) || !Digest(origin.RecordDigest) ||
                !Digest(origin.DocumentDigest) || !DateTimeOffset.TryParse(origin.ImportedAt, out _))
                throw new InvalidDataException("Invalid migration lineage.");

            ValidateSource(origin);
            if (origin.ProgressUpdate is { } progress &&
                (!GameProgress.Valid(progress.Status) || !Digest(progress.DocumentDigest) ||
                 !Digest(progress.RecordDigest) || !DateTimeOffset.TryParse(progress.UpdatedAt, out _)))
                throw new InvalidDataException("Invalid imported progress update.");

            if (origin.Review is { } review) ValidateReview(review);
            if (origin.HistoryDates is { } history) ValidateHistoryDates(history);
            foreach (var alias in origin.Aliases) Text(alias, 2000);
            foreach (var field in origin.Fields)
            {
                Text(field.Target, 100);
                Text(field.SourceField, 200);
            }
        }
    }

    private static void ValidateSource(MigrationOrigin origin)
    {
        if (origin.ReportedSeconds is < 0 or > MaxSeconds || origin.ReportedPlayCount is < 0 or > 1_000_000_000 ||
            origin.TimePrecision is not ("undated-total" or "daily-aggregate" or "sessions" or "sessions-and-daily-aggregate") ||
            origin.Aliases.IsDefault || origin.Aliases.Length > 100 || !ValidIdentities(origin.Identities) ||
            origin.Fields.IsDefault || origin.Fields.Length > 32 || origin.Fields.Any(f => f is null || !Digest(f.ValueDigest)))
            throw new InvalidDataException("Invalid migration lineage.");

        Text(origin.OriginalTitle, 2000);
        Text(origin.LocalLastPlayed, 100);
        Text(origin.LocalAddedAt, 100);
        Text(origin.Edition, 500);
        Text(origin.SourceTimeZone, 100);
    }

    private static void ValidateReview(ImportedMigrationReview review)
    {
        if (!Digest(review.SourceRecordDigest) || !Digest(review.DocumentDigest) ||
            review.TargetKey is null || !Regex.IsMatch(review.TargetKey, "^[a-f0-9]{20}$", RegexOptions.CultureInvariant) ||
            !review.IdentityAndVersionConfirmed ||
            review.HistoryChoice is not ("keep-existing" or "use-source-total" or "add-source-total") ||
            review.AccountedSourceSeconds is < 0 or > MaxSeconds || review.BeforeSeconds is < 0 or > MaxSeconds ||
            review.AfterSeconds is < 0 or > MaxSeconds || !DateTimeOffset.TryParse(review.ReviewedAt, out _))
            throw new InvalidDataException("Invalid migration review.");
    }

    private static void ValidateHistoryDates(ImportedHistoryDates history)
    {
        if (history.AccountedSeconds is < 0 or > MaxSeconds || history.Days.IsDefault || history.Sessions.IsDefault ||
            history.Days.Length > MaxDatedRows || history.Sessions.Length > MaxDatedRows)
            throw new InvalidDataException("Invalid imported history dates.");

        var dates = new HashSet<string>(StringComparer.Ordinal);
        var targets = new HashSet<string>(StringComparer.Ordinal);
        long remaining = history.AccountedSeconds;
        foreach (var day in history.Days)
        {
            if (day is null || day.Seconds is <= 0 or > 86400 ||
                !DateOnly.TryParseExact(day.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                !Guid.TryParseExact(day.TargetId, "D", out _) || !dates.Add(day.Date) || !targets.Add(day.TargetId))
                throw new InvalidDataException("Invalid imported history dates.");
            remaining -= day.Seconds;
        }

        var sources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var session in history.Sessions)
        {
            if (session is null || !Digest(session.SourceKey) || !sources.Add(session.SourceKey) ||
                !ValidSessionReceipt(session))
                throw new InvalidDataException("Invalid imported history dates.");
            remaining -= session.Seconds;
        }
        if (remaining < 0) throw new InvalidDataException("Invalid imported history dates.");
    }

    private static bool ValidSessionReceipt(ImportedSessionCoverage session)
    {
        const string format = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
        const DateTimeStyles utc = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;
        if (!DateTimeOffset.TryParseExact(session.StartedAt, format, CultureInfo.InvariantCulture, utc, out var start) ||
            !DateTimeOffset.TryParseExact(session.EndedAt, format, CultureInfo.InvariantCulture, utc, out var end) ||
            !ValidSession(start, end, session.Seconds))
            return false;

        return session.Disposition switch
        {
            "imported" or "shared" => Guid.TryParseExact(session.TargetId, "D", out _),
            "overlap" => session.TargetId is null,
            _ => false
        };
    }

    private static void Text(string? value, int max)
    {
        if (value is not null && (value.Length > max || value.Any(char.IsControl)))
            throw new InvalidDataException("Invalid migration text.");
    }
}
