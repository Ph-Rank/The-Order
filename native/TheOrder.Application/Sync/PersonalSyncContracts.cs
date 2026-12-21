namespace TheOrder.Application;

public enum PersonalSyncDirection { Off, Import, Upload, Bidirectional }

public enum PersonalSyncKind { Playtime, State, Folder, Rating }

public sealed record CloudPlaytime(string WorkId, long Minutes);

public sealed record CloudWorkState(string WorkId, string State, string? Completion, string UpdatedAt)
{
    public static bool Valid(string state, string? completion) => CollectionProgress.ForNextMoe(state) is not null
        && completion is null or "one_route" or "main" or "all" && (state != "wish" || completion is null);
}

public sealed record CloudFolder(string Id, string Name, string OwnerId, int Items, string UpdatedAt);

public sealed record CloudRating(string WorkId, int Overall, string UpdatedAt);

public sealed record CloudPage<T>(ImmutableArray<T> Items, string? NextCursor, bool HasMore);

public sealed record PersonalWrite(string WorkId, long? Minutes = null, string? State = null,
    string? Completion = null);

public sealed record PersonalWriteResult(string WorkId, bool Success, int Status, string? Code);

public interface INextMoePersonalApi
{
    const int MaxWrittenMinutes = 60_000;
    const int MaxWriteBatch = 100;
    const int PageSize = 100;
    const int MaxFolderItems = 10_000;
    const int MaxFolderName = 100;
    const int MaxFolders = 200;
    const int MaxRecords = 20_000;

    Task<CloudPage<CloudPlaytime>> PlaytimesAsync(string? cursor, CancellationToken cancellation);

    Task<CloudPage<CloudWorkState>> StatesAsync(string? cursor, CancellationToken cancellation);

    Task<CloudPage<CloudRating>> RatingsAsync(string? cursor, CancellationToken cancellation);

    Task<CloudPage<CloudFolder>> FoldersAsync(string? cursor, CancellationToken cancellation);

    Task<CloudPage<string>> FolderItemsAsync(string folderId, string? cursor, CancellationToken cancellation);

    Task<ImmutableArray<PersonalWriteResult>> WriteAsync(PersonalSyncKind kind, string? folderId,
        ImmutableArray<PersonalWrite> items, string idempotencyKey, CancellationToken cancellation);

    Task<CloudFolder> CreateFolderAsync(string name, string idempotencyKey, CancellationToken cancellation);

    Task DeleteFolderItemAsync(string folderId, string workId, CancellationToken cancellation);
}

public interface ICatalogSyncIdentities
{
    Task<ImmutableArray<string>> ConfirmWorkIdsAsync(ImmutableArray<string> ids, CancellationToken cancellation);
}

public sealed record PersonalSyncSettings(PersonalSyncDirection Playtime = PersonalSyncDirection.Off,
    PersonalSyncDirection State = PersonalSyncDirection.Off,
    PersonalSyncDirection Folders = PersonalSyncDirection.Off, bool ReadRatings = false, bool Automatic = false)
{
    public bool Valid() => Enum.IsDefined(Playtime) && Enum.IsDefined(State) && Enum.IsDefined(Folders);
}

public sealed record SyncWorkCheckpoint(string EntryId, string WorkId, long LocalSeconds, long? CloudMinutes,
    long? AgreedMinutes, string LocalState, string? CloudState, string? Completion, string[] SessionIds,
    string UpdatedAt, long CarriedSeconds = 0);

// Imported minutes/ratings have an independent origin; they never masquerade as timestamped sessions.
public sealed record ImportedPersonalFacts(string WorkId, long? Minutes = null, int? Rating = null,
    string? State = null, string? Completion = null, string? FetchedAt = null);

public sealed record SyncFolderMapping(string FolderId, string LocalCollectionId, string Name,
    string[] Members, string[] CloudBaseline,
    string? Cursor = null, string? UpdatedAt = null, bool Authorized = false);

public sealed record PendingWriteOrigin(string? EntryId, long LocalSeconds);

public sealed record PendingPersonalWrite(string Id, PersonalSyncKind Kind, string? FolderId,
    PersonalWrite[] Items, string CreatedAt, PersonalWrite[]? Before = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PendingWriteOrigin[]? Origins { get; init; }
}

public sealed record PendingFolderCreation(string Id, string Name, string[] LocalMembers, string CreatedAt);

public sealed record PendingCatalogRedirect(string EntryId, string OldId, string NewId);

public sealed record AccountSyncState(string AccountId, string ClientId, PersonalSyncSettings Settings,
    SyncWorkCheckpoint[] Works, SyncFolderMapping[] Folders, ImportedPersonalFacts[] Imported,
    PendingPersonalWrite[] Pending,
    string? LastSuccess = null, string? PlaytimeCursor = null, string? StateCursor = null,
    string? RatingCursor = null, PendingFolderCreation[]? FolderCreations = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PendingCatalogRedirect? CatalogRedirect { get; init; }
}

public interface IPersonalSyncStore
{
    Task<AccountSyncState?> LoadAsync(string accountId, string clientId, CancellationToken cancellation);

    Task SaveAsync(AccountSyncState state, CancellationToken cancellation);
}

public sealed record PersonalSyncRow(string Id, PersonalSyncKind Kind, string WorkId, string? EntryId,
    string Title, string LocalValue, string CloudValue, bool Conflict, string Explanation,
    PersonalWrite? Upload, ImportedPersonalFacts? Import, string? LocalStateToApply = null,
    string? FolderId = null, bool DeleteCloud = false, PersonalSyncChoice? Recommended = null,
    bool DeleteLocalMembership = false)
{
    public PersonalSyncChoice DefaultChoice(PersonalSyncSettings settings)
    {
        if (Conflict) return PersonalSyncChoice.Skip;
        if (Kind == PersonalSyncKind.Rating) return PersonalSyncChoice.Import;
        var direction = Kind switch
        {
            PersonalSyncKind.Playtime => settings.Playtime,
            PersonalSyncKind.State => settings.State,
            _ => settings.Folders
        };
        return direction switch
        {
            PersonalSyncDirection.Bidirectional when Recommended is { } choice => choice,
            PersonalSyncDirection.Bidirectional when Import is not null
                && (Upload is null || Kind == PersonalSyncKind.Folder) => PersonalSyncChoice.Import,
            PersonalSyncDirection.Import when Import is not null => PersonalSyncChoice.Import,
            PersonalSyncDirection.Upload or PersonalSyncDirection.Bidirectional when Upload is not null =>
                PersonalSyncChoice.Upload,
            _ => PersonalSyncChoice.Skip
        };
    }

    // Automatic sync has narrower authority than the manual selection. It cannot
    // propagate removals or upload a status change inferred from the library.
    internal PersonalSyncChoice AutomaticChoice(PersonalSyncSettings settings, ImportedPersonalFacts? previous)
    {
        var choice = DefaultChoice(settings);
        if (choice == PersonalSyncChoice.Skip || DeleteCloud || DeleteLocalMembership)
            return PersonalSyncChoice.Skip;
        if (Kind == PersonalSyncKind.Folder) return choice;

        if (Kind == PersonalSyncKind.Playtime)
        {
            if (Import is { } time && (choice == PersonalSyncChoice.Import || Upload?.Minutes == time.Minutes))
                return time.Minutes != previous?.Minutes ? PersonalSyncChoice.Import : PersonalSyncChoice.Skip;
            if (Upload?.Minutes > (Import?.Minutes ?? 0)) return PersonalSyncChoice.Upload;
        }
        if (Kind == PersonalSyncKind.State && Import is { } status
            && (choice == PersonalSyncChoice.Import || Upload?.State == status.State)
            && (status.State != previous?.State || status.Completion != previous?.Completion))
            return PersonalSyncChoice.Import;

        return PersonalSyncChoice.Skip;
    }

    // Strip the unchosen direction before any I/O. A row with two alternatives
    // can only authorize one operation, including a separately confirmed removal.
    internal PersonalSyncRow Choose(PersonalSyncChoice choice)
    {
        if (choice == PersonalSyncChoice.Skip || !Allows(choice))
            throw new OnlineException(OnlineFailure.InvalidRequest);
        if (choice == PersonalSyncChoice.Import && (Upload is not null || DeleteCloud))
            return this with { Upload = null, DeleteCloud = false };
        if (choice == PersonalSyncChoice.Upload && Import is not null)
            return this with { Import = null, DeleteLocalMembership = false, LocalStateToApply = null };
        return this;
    }

    public bool Allows(PersonalSyncChoice choice) => choice switch
    {
        PersonalSyncChoice.Skip => true,
        PersonalSyncChoice.Import => Import is not null,
        PersonalSyncChoice.Upload => Upload is not null || DeleteCloud,
        _ => false
    };
}

public sealed record PersonalSyncPreview(OnlineAuthSnapshot Auth, string AccountId, PersonalSyncSettings Settings,
    LibrarySnapshot LocalSnapshot, ImmutableArray<PersonalSyncRow> Rows, ImmutableArray<CloudFolder> CloudFolders,
    int CloudCount, DateTimeOffset CreatedAt)
{
    public int LocalCount => LocalSnapshot.Entries.Length;
}

public sealed record NextMoeAssociationIssue(string? EntryId, string Title, string WorkId,
    string? SuggestedId, string Reason);

public sealed record NextMoeMergeResult(string? UpdatedId, string? SuggestedId, string? Error);

public sealed record PersonalSyncResult(int Completed, int Failed, int Conflicts, string Message,
    string? AssociationWarning = null)
{
    public ImmutableArray<NextMoeAssociationIssue> AssociationIssues { get; init; } = [];
    internal int RepairedAssociations { get; init; }
}

public enum PersonalSyncChoice { Skip, Import, Upload }

public interface IPersonalSyncLibrary
{
    LibrarySnapshot ReadSnapshot(CancellationToken cancellation);

    Task ApplyStatesAsync((GameDetails Expected, string Status)[] updates, CancellationToken cancellation);

    Task AddWishlistAsync(WorkMetadata metadata, CancellationToken cancellation);

    Task<GameDetails> DetailsAsync(string entryId, CancellationToken cancellation);

    Task RepairAssociationAsync(GameDetails details, string oldId, WorkMetadata canonical, bool confirmed,
        CancellationToken cancellation);
}
