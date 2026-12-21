using static TheOrder.Application.INextMoePersonalApi;

namespace TheOrder.Application;

public sealed partial class PersonalSyncCoordinator
{
    // Recheck the catalog, the local owners and the cloud before the first
    // write. From then on each stage receives the last acknowledged state.
    private async Task<PersonalSyncResult> ApplyCoreAsync(AccountSyncState state,
        (PersonalSyncPreview Preview, NextMoePersonalSnapshot Remote) plan,
        IReadOnlyDictionary<string, PersonalSyncChoice> choices, CancellationToken token,
        bool confirmCloudRemoval = false, IProgress<(int Completed, int Total)>? progress = null,
        bool automatic = false, ImmutableArray<NextMoeAssociationIssue> previousIssues = default)
    {
        var preview = plan.Preview;
        if (state.AccountId != preview.AccountId || state.Pending.Length != 0 || state.FolderCreations?.Length > 0 ||
            state.CatalogRedirect is not null)
            throw new OnlineException(OnlineFailure.Conflict);

        var selected = SelectRows(preview, choices);
        var freshLocal = library.ReadSnapshot(token);
        var workTargets = CatalogTargets(selected, freshLocal, automatic);
        var unavailable = await CheckCatalogAsync(workTargets.Select(target => target.WorkId),
            automatic, token).ConfigureAwait(false);
        string? associationWarning = null;
        ImmutableArray<NextMoeAssociationIssue> associationIssues = [];
        if (unavailable.Count > 0)
        {
            var repair = await RepairMissingAssociationsAsync(workTargets, unavailable, freshLocal, state, preview.Auth,
                previousIssues.IsDefault ? [] : previousIssues, automatic && previousIssues.IsDefault, token)
                .ConfigureAwait(false);
            associationIssues = repair.Issues;
            associationWarning = associationIssues.IsEmpty ? null : AssociationMessage(associationIssues);
            if (repair.Repaired > 0)
                return new(0, 0, 0, "已更新 NextMoe 关联，正在重新核对同步。", associationWarning)
                { RepairedAssociations = repair.Repaired, AssociationIssues = associationIssues };

            selected = selected.Where(row => !unavailable.Contains(row.WorkId)).ToArray();
            if (selected.Length == 0)
                return new(0, 0, 0, associationWarning ?? "没有可同步的项目。", associationWarning)
                { AssociationIssues = associationIssues };
        }

        if (automatic && selected.Length == 0)
            return new(0, 0, preview.Rows.Count(row => row.Conflict), "本轮没有可同步的项目。");

        var freshRemote = await ReadRemote(preview.Settings, state, preview.Auth, token).ConfigureAwait(false);
        VerifySelection(selected, preview.LocalSnapshot, library.ReadSnapshot(token),
            plan.Remote, freshRemote, confirmCloudRemoval, token);

        // Fail on duplicate fact or mapping keys before even saving the new settings.
        var imported = state.Imported.ToDictionary(x => x.WorkId, StringComparer.Ordinal);
        var mappings = state.Folders.ToDictionary(x => x.FolderId, StringComparer.Ordinal);
        var processed = 0;
        void Report(int count)
        {
            processed += count;
            progress?.Report((processed, selected.Length));
        }

        state = state with { Settings = preview.Settings };
        await SaveFenced(state, preview.Auth, token).ConfigureAwait(false);
        state = await ImportFactsAsync(state, preview, selected, imported, Report, token).ConfigureAwait(false);
        state = await ImportFoldersAsync(state, preview, selected, mappings, Report, token).ConfigureAwait(false);
        (state, var failures) = await UploadAsync(state, preview, selected, freshRemote, Report, token)
            .ConfigureAwait(false);
        await RemoveMembersAsync(preview, selected, Report, token).ConfigureAwait(false);

        var successful = selected.Where(row => !failures.Contains(row.Id));
        var next = state with
        {
            Works = AcknowledgeWorks(state, preview.LocalSnapshot, library.ReadSnapshot(token), successful),
            Folders = AcknowledgeFolders(state, freshRemote, successful, unavailable, failures.Count == 0),
            LastSuccess = failures.Count == 0 ? Now.ToString("o") : state.LastSuccess,
            PlaytimeCursor = freshRemote.TimeCursor ?? state.PlaytimeCursor,
            StateCursor = freshRemote.StateCursor ?? state.StateCursor,
            RatingCursor = freshRemote.RatingCursor ?? state.RatingCursor
        };
        await SaveFenced(next, preview.Auth, token).ConfigureAwait(false);

        var failed = failures.Count;
        var completed = selected.Length - failed;
        var message = failed > 0 ? $"已完成 {completed} 项，{failed} 项未成功。失败项可重新预览后重试。"
            : associationWarning is null ? "所选项目已同步，本地历史和私人资料保留。" : $"已完成 {completed} 项。";
        return new(completed, failed, preview.Rows.Count(x => x.Conflict
            && (!choices.TryGetValue(x.Id, out var choice) || choice == PersonalSyncChoice.Skip)),
            message, associationWarning)
        { AssociationIssues = associationIssues };
    }

    private static PersonalSyncRow[] SelectRows(PersonalSyncPreview preview,
        IReadOnlyDictionary<string, PersonalSyncChoice> choices)
    {
        if (choices.Keys.Except(preview.Rows.Select(x => x.Id), StringComparer.Ordinal).Any())
            throw new OnlineException(OnlineFailure.InvalidRequest);
        var selected = new List<PersonalSyncRow>();
        foreach (var row in preview.Rows)
            if (choices.TryGetValue(row.Id, out var choice) && choice != PersonalSyncChoice.Skip)
                selected.Add(row.Choose(choice));
        return [.. selected];
    }

    private static (string WorkId, string Title)[] CatalogTargets(PersonalSyncRow[] selected,
        LibrarySnapshot snapshot, bool automatic)
    {
        var targets = selected.Select(row => (row.WorkId, row.Title));
        if (automatic)
        {
            // A canonical redirect can affect an apparently unchanged work.
            var linked = from entry in snapshot.Entries
                         let id = CollectionIdentity.NextMoe(entry)
                         where id is not null
                         select (id, entry.Name);
            targets = targets.Concat(linked);
        }
        return targets.DistinctBy(target => target.WorkId, StringComparer.Ordinal).ToArray();
    }

    private async Task<HashSet<string>> CheckCatalogAsync(IEnumerable<string> ids, bool automatic,
        CancellationToken token)
    {
        var unavailable = new HashSet<string>(StringComparer.Ordinal);
        if (catalog is ICatalogSyncIdentities batchIdentities)
        {
            foreach (var batch in ids.Chunk(100))
            {
                var confirmed = await batchIdentities.ConfirmWorkIdsAsync([.. batch], token).ConfigureAwait(false);
                unavailable.UnionWith(batch.Except(confirmed, StringComparer.Ordinal));
                if (!automatic && unavailable.Count != 0) throw new OnlineException(OnlineFailure.Conflict);
            }
        }
        else
        {
            foreach (var id in ids)
            {
                try
                {
                    if ((await catalog.DetailsAsync(id, false, token).ConfigureAwait(false)).Id == id) continue;
                    if (!automatic) throw new OnlineException(OnlineFailure.Conflict);
                    unavailable.Add(id);
                }
                catch (OnlineException e) when (automatic && e.Failure == OnlineFailure.NotFound)
                {
                    unavailable.Add(id);
                }
            }
        }
        return unavailable;
    }

    private static void VerifySelection(PersonalSyncRow[] selected, LibrarySnapshot snapshot,
        LibrarySnapshot latest, NextMoePersonalSnapshot before, NextMoePersonalSnapshot freshRemote,
        bool confirmCloudRemoval, CancellationToken token)
    {
        foreach (var row in selected)
        {
            token.ThrowIfCancellationRequested();
            var expected = snapshot.Find(row.EntryId);
            if (!MatchesOwner(latest, snapshot, row.WorkId, row.EntryId, out var local)
                || local is not null && (expected is null
                    || local.EffectivePlaySeconds != expected.EffectivePlaySeconds || local.Status != expected.Status))
                throw new OnlineException(OnlineFailure.Conflict);
            if (!freshRemote.Unchanged(row, before))
                throw new OnlineException(OnlineFailure.Conflict);
            if (row.DeleteCloud && !confirmCloudRemoval)
                throw new OnlineException(OnlineFailure.Forbidden);
        }
    }

    private async Task<AccountSyncState> ImportFactsAsync(AccountSyncState state, PersonalSyncPreview preview,
        PersonalSyncRow[] selected, Dictionary<string, ImportedPersonalFacts> imported,
        Action<int> report, CancellationToken token)
    {
        var snapshot = preview.LocalSnapshot;
        var imports = selected.Where(row => row.Import is not null && row.Kind != PersonalSyncKind.Folder);
        // One atomic update per page of complete works. A failed page must not advance a cursor.
        foreach (var page in imports.GroupBy(row => row.WorkId).Chunk(PageSize))
        {
            token.ThrowIfCancellationRequested();
            var rows = page.SelectMany(work => work).ToArray();
            foreach (var row in rows)
                imported[row.WorkId] = PersonalSyncPlanning.Import(imported.GetValueOrDefault(row.WorkId), row);

            var statuses = rows.Where(row => row.LocalStateToApply is not null)
                .Select(row => (snapshot.Details(row.EntryId!), row.LocalStateToApply!)).ToArray();
            if (statuses.Length != 0)
                await library.ApplyStatesAsync(statuses, token).ConfigureAwait(false);
            state = state with { Imported = imported.Values.ToArray() };
            await SaveFenced(state, preview.Auth, token).ConfigureAwait(false);
            report(rows.Length);
        }
        return state;
    }

    private async Task<AccountSyncState> ImportFoldersAsync(AccountSyncState state, PersonalSyncPreview preview,
        PersonalSyncRow[] selected, Dictionary<string, SyncFolderMapping> mappings,
        Action<int> report, CancellationToken token)
    {
        // One wishlist entry per work, one durable membership per folder.
        var added = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in selected.Where(row => row.Import is not null && row.Kind == PersonalSyncKind.Folder))
        {
            token.ThrowIfCancellationRequested();
            var mapping = mappings[row.FolderId!];
            mappings[row.FolderId!] = mapping with
            {
                Members = row.DeleteLocalMembership
                    ? mapping.Members.Where(x => x != row.WorkId).ToArray()
                    : [.. mapping.Members, row.WorkId]
            };
            if (row.EntryId is null && !row.DeleteLocalMembership && added.Add(row.WorkId))
            {
                var work = await catalog.DetailsAsync(row.WorkId, false, token).ConfigureAwait(false);
                if (work.Id != row.WorkId) throw new OnlineException(OnlineFailure.Conflict);
                await library.AddWishlistAsync(work, token).ConfigureAwait(false);
            }
            state = state with { Folders = mappings.Values.ToArray() };
            await SaveFenced(state, preview.Auth, token).ConfigureAwait(false);
            report(1);
        }
        return state;
    }

    private async Task<(AccountSyncState State, HashSet<string> Failures)> UploadAsync(AccountSyncState state,
        PersonalSyncPreview preview, PersonalSyncRow[] selected, NextMoePersonalSnapshot freshRemote,
        Action<int> report, CancellationToken token)
    {
        var failures = new HashSet<string>(StringComparer.Ordinal);
        var groups = selected.Where(row => row.Upload is not null).GroupBy(row => (row.Kind, row.FolderId));
        foreach (var group in groups)
        {
            foreach (var batch in group.Chunk(MaxWriteBatch))
            {
                // Matching values establish baselines without redundant POSTs.
                var needed = batch.Select(row => (Row: row,
                        Before: freshRemote.Value(row.Kind, row.FolderId, row.WorkId)))
                    .Where(x => x.Row.Kind == PersonalSyncKind.Folder
                        ? x.Before.Minutes == 0
                        : x.Before != x.Row.Upload)
                    .ToArray();
                if (needed.Length != 0)
                {
                    var intent = CreateIntent(group.Key.Kind, group.Key.FolderId, needed, preview.LocalSnapshot);
                    state = state with { Pending = [.. state.Pending, intent] };
                    await SaveFenced(state, preview.Auth, token).ConfigureAwait(false);
                    (state, var results) = await DispatchAsync(intent, preview.LocalSnapshot, state,
                        preview.Auth, token).ConfigureAwait(false);
                    for (int i = 0; i < results.Length; i++)
                        if (!results[i].Success) failures.Add(needed[i].Row.Id);
                }
                report(batch.Length);
            }
        }
        return (state, failures);
    }

    private PendingPersonalWrite CreateIntent(PersonalSyncKind kind, string? folderId,
        (PersonalSyncRow Row, PersonalWrite Before)[] needed, LibrarySnapshot snapshot)
    {
        return new(Guid.NewGuid().ToString("D"), kind, folderId,
            needed.Select(x => x.Row.Upload!).ToArray(), Now.ToString("o"),
            needed.Select(x => x.Before).ToArray())
        {
            Origins = needed.Select(x => new PendingWriteOrigin(x.Row.EntryId,
                kind == PersonalSyncKind.Playtime ? snapshot.Find(x.Row.EntryId)!.EffectivePlaySeconds : 0)).ToArray()
        };
    }

    private async Task RemoveMembersAsync(PersonalSyncPreview preview, PersonalSyncRow[] selected,
        Action<int> report, CancellationToken token)
    {
        foreach (var row in selected.Where(x => x.DeleteCloud))
        {
            // Other groups may have awaited network or disk since the user confirmed removal.
            if (!MatchesOwner(library.ReadSnapshot(token), preview.LocalSnapshot, row.WorkId, row.EntryId, out _))
                throw new OnlineException(OnlineFailure.Conflict);
            await remote.DeleteFolderItemAsync(row.FolderId!, row.WorkId, token).ConfigureAwait(false);
            report(1);
        }
    }

    private SyncWorkCheckpoint[] AcknowledgeWorks(AccountSyncState state, LibrarySnapshot snapshot,
        LibrarySnapshot after, IEnumerable<PersonalSyncRow> successful)
    {
        var checkpoints = state.Works.ToDictionary(x => x.EntryId, StringComparer.Ordinal);
        var completedRows = successful.Where(row => row.Kind is PersonalSyncKind.Playtime or PersonalSyncKind.State)
            .ToLookup(row => (row.EntryId, row.Kind));
        foreach (var entry in after.Entries)
        {
            var timeRow = completedRows[(entry.Id, PersonalSyncKind.Playtime)].SingleOrDefault();
            var stateRow = completedRows[(entry.Id, PersonalSyncKind.State)].SingleOrDefault();
            var acknowledgedWork = (timeRow ?? stateRow)?.WorkId;
            if (acknowledgedWork is null || !MatchesOwner(after, snapshot, acknowledgedWork, entry.Id, out _))
                continue;
            var captured = snapshot.Find(entry.Id)!;
            checkpoints.TryGetValue(entry.Id, out var before);
            if (before?.WorkId != acknowledgedWork) before = null;
            checkpoints[entry.Id] = PersonalSyncPlanning.Checkpoint(captured, acknowledgedWork,
                before, timeRow, stateRow, Now);
        }
        return [.. checkpoints.Values];
    }

    private SyncFolderMapping[] AcknowledgeFolders(AccountSyncState state, NextMoePersonalSnapshot freshRemote,
        IEnumerable<PersonalSyncRow> successful, HashSet<string> unavailable, bool authorized)
    {
        var changes = successful.Where(row => row.Kind == PersonalSyncKind.Folder)
            .ToLookup(row => row.FolderId, StringComparer.Ordinal);
        var mappings = state.Folders.ToArray();
        for (int i = 0; i < mappings.Length; i++)
        {
            var folder = mappings[i];
            if (!freshRemote.Members.TryGetValue(folder.FolderId, out var members)) continue;
            var baseline = folder.CloudBaseline.ToHashSet(StringComparer.Ordinal);
            var localMembers = folder.Members.ToHashSet(StringComparer.Ordinal);
            baseline.RemoveWhere(id => !unavailable.Contains(id) && !members.Contains(id) &&
                !localMembers.Contains(id));
            baseline.UnionWith(members.Where(id => !unavailable.Contains(id) && localMembers.Contains(id)));
            foreach (var row in changes[folder.FolderId])
            {
                if (row.DeleteCloud || row.DeleteLocalMembership)
                    baseline.Remove(row.WorkId);
                else baseline.Add(row.WorkId);
            }
            mappings[i] = folder with
            {
                CloudBaseline = [.. baseline],
                Cursor = freshRemote.FolderCursors.GetValueOrDefault(folder.FolderId),
                UpdatedAt = Now.ToString("o"),
                Authorized = authorized
            };
        }
        return mappings;
    }
}
