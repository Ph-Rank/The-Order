using static TheOrder.Application.INextMoePersonalApi;

namespace TheOrder.Application;

public sealed partial class PersonalSyncCoordinator
{
    public Task UnmapFolderAsync(string folderId, CancellationToken cancellation)
        => WithAccountAsync<bool>(async (state, fence, token) =>
        {
            if (state.Pending.Any(x => x.FolderId == folderId))
                throw new OnlineException(OnlineFailure.Conflict);
            await SaveFenced(state with
            {
                Folders = state.Folders.Where(x => x.FolderId != folderId).ToArray()
            }, fence, token).ConfigureAwait(false);
            return true;
        }, cancellation);

    public Task MapFolderAsync(CloudFolder folder, string[] localWorkIds, CancellationToken cancellation)
        => WithAccountAsync<bool>(async (state, fence, token) =>
        {
            if (folder.OwnerId != state.AccountId || localWorkIds.Length > MaxFolderItems)
                throw new OnlineException(OnlineFailure.InvalidRequest);
            var existing = state.Folders.SingleOrDefault(x => x.FolderId == folder.Id);
            var owners = library.ReadSnapshot(token).NextMoeOwners;
            var previous = existing?.Members.ToHashSet(StringComparer.Ordinal);
            if (localWorkIds.Any(id => !CatalogIds.IsNextMoe(id) || owners[id].Count() != 1 &&
                previous?.Contains(id) != true))
                throw new OnlineException(OnlineFailure.InvalidRequest);
            var mapping = new SyncFolderMapping(folder.Id, existing?.LocalCollectionId ?? Guid.NewGuid().ToString("D"),
                folder.Name,
                localWorkIds.Distinct(StringComparer.Ordinal).ToArray(), existing?.CloudBaseline ?? [],
                existing?.Cursor, existing?.UpdatedAt);
            var next = state with { Folders = [.. state.Folders.Where(x => x.FolderId != folder.Id), mapping] };
            await SaveFenced(next, fence, token).ConfigureAwait(false);
            return true;
        }, cancellation);

    public Task<CloudFolder> CreateMappedFolderAsync(string name, string[] localMembers, CancellationToken cancellation)
        => WithAccountAsync<CloudFolder>(async (state, fence, token) =>
        {
            if (state.FolderCreations?.Length > 0) throw new OnlineException(OnlineFailure.Conflict);
            var owners = library.ReadSnapshot(token).NextMoeOwners;
            if (name.Length is < 1 or > MaxFolderName || localMembers.Length > MaxFolderItems ||
                localMembers.Any(id => owners[id].Count() != 1))
                throw new OnlineException(OnlineFailure.InvalidRequest);
            var intent = new PendingFolderCreation(Guid.NewGuid().ToString("D"), name,
                localMembers.Distinct(StringComparer.Ordinal).ToArray(), Now.ToString("o"));
            state = state with { FolderCreations = [intent] };
            await SaveFenced(state, fence, token).ConfigureAwait(false);
            var result = await CompleteFolderAsync(state, intent, fence, token).ConfigureAwait(false);
            return result.Folder;
        }, cancellation);

    // Both the first attempt and an explicit retry use the same durable idempotency key.
    private async Task<(CloudFolder Folder, AccountSyncState State)> CompleteFolderAsync(AccountSyncState state,
        PendingFolderCreation intent, OnlineAuthSnapshot fence, CancellationToken token)
    {
        var folder = await remote.CreateFolderAsync(intent.Name, intent.Id, token).ConfigureAwait(false);
        if (folder.OwnerId != state.AccountId)
            throw new OnlineException(OnlineFailure.InvalidResponse);
        var mapping = new SyncFolderMapping(folder.Id, Guid.NewGuid().ToString("D"), folder.Name,
            intent.LocalMembers, []);
        var next = state with
        {
            FolderCreations = state.FolderCreations!.Where(x => x.Id != intent.Id).ToArray(),
            Folders = [.. state.Folders.Where(x => x.FolderId != folder.Id), mapping]
        };
        await SaveFenced(next, fence, token).ConfigureAwait(false);
        return (folder, next);
    }

    private bool WithinRetryWindow(string createdAt) =>
        DateTimeOffset.TryParse(createdAt, out var at) && Now - at <= TimeSpan.FromHours(23);

    public Task<PersonalSyncResult> RetryPendingAsync(CancellationToken cancellation)
        => WithAccountAsync<PersonalSyncResult>(async (state, fence, token) =>
        {
            int succeeded = 0, failed = 0;
            foreach (var creation in state.FolderCreations ?? [])
            {
                if (!WithinRetryWindow(creation.CreatedAt))
                    throw new OnlineException(OnlineFailure.Conflict);
                var result = await CompleteFolderAsync(state, creation, fence, token).ConfigureAwait(false);
                state = result.State;
                succeeded++;
            }
            var fresh = await ReadRemote(PendingReadSettings(state), state, fence, token).ConfigureAwait(false);
            foreach (var intent in state.Pending)
            {
                if (!WithinRetryWindow(intent.CreatedAt) ||
                    intent.Before?.Length != intent.Items.Length)
                    throw new OnlineException(OnlineFailure.Conflict);
                var originals = intent.Before.ToDictionary(x => x.WorkId, StringComparer.Ordinal);
                foreach (var item in intent.Items)
                {
                    var current = fresh.Value(intent.Kind, intent.FolderId, item.WorkId);
                    // Folder membership is binary. Either value is safe for a replay of an add.
                    if (intent.Kind != PersonalSyncKind.Folder && current != item && current != originals[item.WorkId])
                        throw new OnlineException(OnlineFailure.Conflict);
                }
                await CheckCatalogAsync(intent.Items.Select(item => item.WorkId), false, token).ConfigureAwait(false);
                // Old journals can still be reviewed against the remote service. Only replay when the original local owner is known.
                (state, var results) = await DispatchAsync(intent, null, state, fence, token).ConfigureAwait(false);
                succeeded += results.Count(x => x.Success);
                failed += results.Count(x => !x.Success);
            }
            issued.Clear();
            return new(succeeded, failed, 0, $"恢复检查完成：成功 {succeeded} 项，失败 {failed} 项。请重新预览以确认新的同步基线。");
        }, cancellation);

    private async Task<(AccountSyncState, ImmutableArray<PersonalWriteResult>)> DispatchAsync(
        PendingPersonalWrite intent, LibrarySnapshot? preview, AccountSyncState state,
        OnlineAuthSnapshot fence, CancellationToken token)
    {
        var closed = state with { Pending = state.Pending.Where(p => p.Id != intent.Id).ToArray() };
        if (!HasCurrentOrigins(intent, library.ReadSnapshot(token), state, preview))
        {
            // Only a new intent is known not to have reached the server.
            if (preview is not null) await SaveFenced(closed, fence, token).ConfigureAwait(false);
            throw new OnlineException(OnlineFailure.Conflict);
        }

        var results = await remote.WriteAsync(intent.Kind, intent.FolderId, [.. intent.Items],
            intent.Id, token).ConfigureAwait(false);
        // A timeout, malformed response or missing item must leave the durable intent open.
        if (results.IsDefault || !results.Select(r => r.WorkId).SequenceEqual(intent.Items.Select(i => i.WorkId),
            StringComparer.Ordinal))
            throw new OnlineException(OnlineFailure.InvalidResponse);
        await SaveFenced(closed, fence, token).ConfigureAwait(false);
        return (closed, results);
    }

    // No local owner is valid for a folder-only record. A new, ambiguous or
    // replaced owner must never inherit an earlier decision about this work.
    private static bool MatchesOwner(LibrarySnapshot current, LibrarySnapshot? preview, string workId,
        string? expectedId, out LibraryEntry? entry)
    {
        var owners = current.NextMoeOwners[workId];
        entry = owners.FirstOrDefault();
        return owners.Count() <= 1 && entry?.Id == expectedId
            && (entry is null || preview is null || current.VersionOf(entry.Id) == preview.VersionOf(entry.Id));
    }

    private static bool HasCurrentOrigins(PendingPersonalWrite intent, LibrarySnapshot current,
        AccountSyncState state, LibrarySnapshot? preview)
    {
        if (intent.Origins is not { } origins || origins.Length != intent.Items.Length)
            return false;
        var folder = intent.FolderId is null
            ? null
            : state.Folders.FirstOrDefault(mapping => mapping.FolderId == intent.FolderId);
        for (var i = 0; i < intent.Items.Length; i++)
        {
            var item = intent.Items[i];
            if (!MatchesOwner(current, preview, item.WorkId, origins[i].EntryId, out var entry))
                return false;
            if (intent.Kind == PersonalSyncKind.Playtime && (entry is null ||
                (preview is null
                    ? entry.EffectivePlaySeconds < origins[i].LocalSeconds
                    : entry.EffectivePlaySeconds != origins[i].LocalSeconds)))
                return false;
            if (intent.Kind == PersonalSyncKind.State
                && (entry is null || PersonalSyncPlanning.CloudStatus(entry.Status) != item.State))
                return false;
            if (intent.Kind == PersonalSyncKind.Folder &&
                folder?.Members.Contains(item.WorkId, StringComparer.Ordinal) != true)
                return false;
        }
        return true;
    }

    // Explicit recovery escape hatch: inspect current cloud state, retire ambiguous intents without resending them.
    public Task<PersonalSyncResult> ReviewPendingAsync(CancellationToken cancellation)
        => WithAccountAsync<PersonalSyncResult>(async (state, fence, token) =>
        {
            await ReadRemote(PendingReadSettings(state), state, fence, token).ConfigureAwait(false);
            await SaveFenced(state with { Pending = [], FolderCreations = [] }, fence, token).ConfigureAwait(false);
            return new(0, 0, 0, "已读取当前云端记录并结束旧任务，未重新发送写入。请重新预览，选择新的同步基线；若曾创建收藏夹，可从云端列表重新选择。");
        }, cancellation);

    private static PersonalSyncSettings PendingReadSettings(AccountSyncState state)
        => new(state.Pending.Any(x => x.Kind == PersonalSyncKind.Playtime)
            ? PersonalSyncDirection.Import
            : PersonalSyncDirection.Off,
            state.Pending.Any(x => x.Kind == PersonalSyncKind.State)
                ? PersonalSyncDirection.Import
                : PersonalSyncDirection.Off,
            state.FolderCreations?.Length > 0 || state.Pending.Any(x => x.Kind == PersonalSyncKind.Folder)
                ? PersonalSyncDirection.Import
                : PersonalSyncDirection.Off);
}
