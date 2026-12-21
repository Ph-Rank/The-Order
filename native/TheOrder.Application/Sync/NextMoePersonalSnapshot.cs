using static TheOrder.Application.INextMoePersonalApi;

namespace TheOrder.Application;

// The three cursors are continuation tokens for a single scan. The service
// can change earlier pages and does not provide tombstones. Always finish
// the entire selected set before exposing it as the basis for a comparison.
internal sealed record NextMoePersonalSnapshot(
    Dictionary<string, CloudPlaytime> Times,
    Dictionary<string, CloudWorkState> States,
    Dictionary<string, CloudRating> Ratings,
    ImmutableArray<CloudFolder> Folders,
    ImmutableDictionary<string, HashSet<string>> Members,
    string? TimeCursor, string? StateCursor, string? RatingCursor,
    ImmutableDictionary<string, string?> FolderCursors)
{
    public int Count => Times.Count + States.Count + Ratings.Count + Members.Values.Sum(group => group.Count);

    // Pending writes store the pre-write value. A replay is safe only if
    // the cloud still matches either that value or the intended change.
    public PersonalWrite Value(PersonalSyncKind kind, string? folder, string work) => kind switch
    {
        PersonalSyncKind.Playtime => new(work, Times.GetValueOrDefault(work)?.Minutes),
        PersonalSyncKind.State => States.TryGetValue(work, out var state)
            ? new(work, State: state.State, Completion: state.Completion) : new(work),
        PersonalSyncKind.Folder when Members.TryGetValue(folder!, out var members) =>
            new(work, members.Contains(work) ? 1 : 0),
        _ => throw new OnlineException(OnlineFailure.Conflict)
    };

    public bool Unchanged(PersonalSyncRow row, NextMoePersonalSnapshot before) => row.Kind switch
    {
        PersonalSyncKind.Rating => Ratings.GetValueOrDefault(row.WorkId)?.Overall == row.Import?.Rating,
        PersonalSyncKind.Playtime =>
            before.Times.GetValueOrDefault(row.WorkId) == Times.GetValueOrDefault(row.WorkId),
        PersonalSyncKind.State =>
            before.States.GetValueOrDefault(row.WorkId) == States.GetValueOrDefault(row.WorkId),
        PersonalSyncKind.Folder =>
            Value(row.Kind, row.FolderId, row.WorkId) == before.Value(row.Kind, row.FolderId, row.WorkId),
        _ => false
    };

    public static async Task<NextMoePersonalSnapshot> ReadAsync(INextMoePersonalApi remote,
        PersonalSyncSettings settings, AccountSyncState state, OnlineAuthContext auth,
        OnlineAuthSnapshot identity, CancellationToken cancellation)
    {
        var times = await ReadIf(settings.Playtime != PersonalSyncDirection.Off, remote.PlaytimesAsync,
            MaxRecords, cancellation).ConfigureAwait(false);
        var states = await ReadIf(settings.State != PersonalSyncDirection.Off, remote.StatesAsync,
            MaxRecords, cancellation).ConfigureAwait(false);
        var ratings = await ReadIf(settings.ReadRatings, remote.RatingsAsync, MaxRecords,
            cancellation).ConfigureAwait(false);
        var folders = await ReadIf(settings.Folders != PersonalSyncDirection.Off, remote.FoldersAsync,
            MaxFolders, cancellation).ConfigureAwait(false);
        var byId = Index(folders.Items, x => x.Id);
        if (folders.Items.Any(x => x.OwnerId != state.AccountId))
            throw new OnlineException(OnlineFailure.InvalidResponse);

        var members = ImmutableDictionary.CreateBuilder<string, HashSet<string>>(StringComparer.Ordinal);
        var cursors = ImmutableDictionary.CreateBuilder<string, string?>(StringComparer.Ordinal);
        foreach (var mapping in state.Folders)
        {
            var id = mapping.FolderId;
            if (!byId.ContainsKey(id)) continue;
            var page = await ReadAllAsync((cursor, token) => remote.FolderItemsAsync(id, cursor, token),
                MaxFolderItems, cancellation).ConfigureAwait(false);
            members.Add(id, page.Items.ToHashSet(StringComparer.Ordinal));
            cursors.Add(id, page.Cursor);
        }
        cancellation.ThrowIfCancellationRequested();
        return auth.Accept(identity, () => new NextMoePersonalSnapshot(
            Index(times.Items, x => x.WorkId), Index(states.Items, x => x.WorkId),
            Index(ratings.Items, x => x.WorkId), folders.Items, members.ToImmutable(),
            times.Cursor, states.Cursor, ratings.Cursor, cursors.ToImmutable()));
    }

    public static async Task<Dictionary<string, CloudRating>> ReadRatingsAsync(INextMoePersonalApi remote,
        CancellationToken cancellation)
    {
        var cloud = await ReadAllAsync(remote.RatingsAsync, MaxRecords, cancellation).ConfigureAwait(false);
        return Index(cloud.Items, rating => rating.WorkId);
    }

    private static Task<(ImmutableArray<T> Items, string? Cursor)> ReadIf<T>(bool enabled,
        Func<string?, CancellationToken, Task<CloudPage<T>>> read, int maximum, CancellationToken cancellation)
        => enabled ? ReadAllAsync(read, maximum, cancellation) : Task.FromResult((ImmutableArray<T>.Empty, (string?)null));

    private static Dictionary<string, T> Index<T>(ImmutableArray<T> incoming, Func<T, string> key)
    {
        var indexed = new Dictionary<string, T>(incoming.Length, StringComparer.Ordinal);
        foreach (var item in incoming)
            if (!indexed.TryAdd(key(item), item))
                throw new OnlineException(OnlineFailure.InvalidResponse);
        return indexed;
    }

    internal static async Task<(ImmutableArray<T> Items, string? Cursor)> ReadAllAsync<T>(
        Func<string?, CancellationToken, Task<CloudPage<T>>> read, int maximum, CancellationToken cancellation)
    {
        var result = ImmutableArray.CreateBuilder<T>();
        string? cursor = null, last = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int pages = 0; pages <= maximum / PageSize + 1; pages++)
        {
            var page = await read(cursor, cancellation).ConfigureAwait(false);
            if (page.Items.IsDefault || page.Items.Length > PageSize || result.Count + page.Items.Length > maximum)
                throw new OnlineException(OnlineFailure.ResponseTooLarge);
            result.AddRange(page.Items);
            if (page.NextCursor is not null) last = page.NextCursor;
            if (!page.HasMore) return (result.ToImmutable(), last);
            if (page.NextCursor is null || !seen.Add(page.NextCursor) || page.Items.Length == 0)
                throw new OnlineException(OnlineFailure.InvalidResponse);
            cursor = page.NextCursor;
        }
        throw new OnlineException(OnlineFailure.ResponseTooLarge);
    }
}
