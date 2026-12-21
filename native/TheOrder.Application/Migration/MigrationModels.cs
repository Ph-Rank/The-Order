namespace TheOrder.Application.Migrations;

public enum ImportMatch { Confirmed, Candidate, Unmatched, Conflict }

public enum ImportAction { Create, FillMissing, Skip, AlreadyImported }

public enum ImportTimePrecision { UndatedTotal, DailyAggregate, Sessions, SessionsAndDailyAggregate }

public enum ImportHistoryChoice { KeepExisting, UseSourceTotal, AddSourceTotal }

public sealed record ImportReviewDecision(string RecordKey, string? TargetKey, bool IdentityAndVersionConfirmed = false,
    ImportHistoryChoice History = ImportHistoryChoice.KeepExisting);

public sealed record ImportReviewCandidate(string TargetKey, string Name, string CatalogName,
    string Status, long TotalSeconds,
    ImmutableArray<ImportedIdentity> Identities, ImmutableArray<string> Folders, bool ExactInstallation,
    bool CanUseSourceTotal,
    bool NotesConflict, bool RatingConflict, int InstallationCount)
{
    internal int Index { get; init; }
    internal bool CanFillPersonal { get; init; }
    public bool CanAddSourceTotal { get; init; } = true;
    public long AdditionalSourceSeconds { get; init; }
    public long NewlyDatedSeconds { get; init; }
    public long DuplicateSessionSeconds { get; init; }
    public ImmutableArray<string> HistoryWarnings { get; init; } = [];
}

public sealed record ImportIssue(string RecordKey, string Field, string Code);

public sealed record ImportExclusion(string RecordKey, string Name, string Reason);

public sealed record ImportDay(DateOnly Date, long Seconds);

public sealed record ImportSession(string SourceId, DateTimeOffset Start, DateTimeOffset End, long Seconds);

public sealed record ImportInstallation(string SourceId, string Folder, string? Executable, string? Edition = null);

public sealed record ImportGame(string SourceId, string Name, string OriginalName, ImmutableArray<string> Aliases,
    ImmutableArray<ImportedIdentity> Identities, ImmutableArray<ImportInstallation> Installations,
    ImmutableArray<string> Categories, ImmutableArray<string> Tags, string Status, double? Rating, bool? Favorite,
    string Notes, long TotalSeconds, long? PlayCount, ImmutableArray<ImportDay> Days,
    ImmutableArray<ImportSession> Sessions, DateTimeOffset? LastPlayed, DateTimeOffset? AddedAt,
    string? LocalLastPlayed, string? LocalAddedAt, string? Edition, ImmutableArray<ImportIssue> Issues)
{
    public bool NeedsReview { get; init; }

    public bool IsKnownGalgame() => Identities.Any(i => i.Provider is "vndb" or "nextmoe")
        || Tags.Concat(Categories).Any(t => t.Trim().ToLowerInvariant() is "galgame" or "visual novel" or
            "visual novels" or "美少女游戏" or "视觉小说" or "ビジュアルノベル");

    public ImportTimePrecision Precision => !Sessions.IsEmpty && !Days.IsEmpty
        ? ImportTimePrecision.SessionsAndDailyAggregate
        : !Sessions.IsEmpty
            ? ImportTimePrecision.Sessions
            : !Days.IsEmpty ? ImportTimePrecision.DailyAggregate : ImportTimePrecision.UndatedTotal;
}

public sealed record ImportDataset(string Manager, string Format, string DocumentDigest, int RawCount,
    ImmutableArray<ImportGame> Games, ImmutableArray<ImportIssue> Issues)
{
    public string? SourceTimeZone { get; init; }
    public ImmutableArray<ImportExclusion> Exclusions { get; init; } = [];
}

public sealed record ImportRow(string RecordKey, ImportMatch Match, ImportAction Action, string? TargetKey,
    ImmutableArray<string> Reasons, ImmutableArray<string> Fields)
{
    public long HistoryAdditionalSeconds { get; init; }
    public long HistoryNewlyDatedSeconds { get; init; }
    public long HistoryDeduplicatedSeconds { get; init; }
    public ImmutableArray<string> HistoryWarnings { get; init; } = [];
    public ImmutableArray<string> CandidateKeys { get; init; } = [];
    public string? StatusBefore { get; init; }
    public string? StatusAfter { get; init; }
    public ImmutableArray<ImportReviewCandidate> ReviewCandidates { get; init; } = [];
    public bool HumanReviewed => Review is not null;
    // Keep the actual destination behind the redacted preview, never expose its raw ID.
    internal (int Index, string Id)? Destination { get; init; }
    internal ImportReviewDecision? Review { get; init; }
    internal ImportRow? Original { get; init; }
    internal bool Applies => Action is ImportAction.Create or ImportAction.FillMissing;
    internal string GameId => Destination?.Id ?? "migration-" + RecordKey;
}

public sealed record MigrationCommit(int Created, int Filled, int Skipped, string PlanId);

public sealed record MigrationVerification(string Status, int BeforeCount, int AfterCount,
    long BeforeSeconds, long AfterSeconds, bool Reopened, int ExpectedCount);

public interface ILibraryMigrationAdapter
{
    Task<ImportDataset> ReadAsync(Stream source, string documentDigest, CancellationToken cancellation = default);
}
