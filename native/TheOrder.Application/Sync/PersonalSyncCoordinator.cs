using System.Runtime.CompilerServices;

namespace TheOrder.Application;

// The account lease spans preview validation, local changes and remote writes.
// Batches use a durable intent in Pending. Cloud removal requires explicit confirmation.
public sealed partial class PersonalSyncCoordinator(INextMoeAccess auth, INextMoePersonalApi remote,
    IPersonalSyncStore store, IPersonalSyncLibrary library, IOnlineCatalog catalog, TimeProvider? clock = null)
{
    private readonly SemaphoreSlim serial = new(1, 1);
    private (long Generation, DateTimeOffset Time) nextAutomatic;

    // Identity, not record equality, authorizes a manual plan. Dropping the preview
    // also releases its local library and remote data. Automatic plans stay on the stack.
    private readonly ConditionalWeakTable<PersonalSyncPreview, NextMoePersonalSnapshot> issued = new();

    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    public async Task<AccountSyncState> CurrentAsync(CancellationToken cancellation)
    {
        var fence = await auth.AuthContext.CaptureAsync(cancellation).ConfigureAwait(false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, fence.Changed);
        return await LoadAccountAsync(fence, stop.Token).ConfigureAwait(false);
    }

    private async Task<AccountSyncState> LoadAccountAsync(OnlineAuthSnapshot fence, CancellationToken token,
        NextMoeAuthStatus? status = null)
    {
        status ??= await auth.StatusAsync(token).ConfigureAwait(false);
        if (status.Mode != NextMoeAccessMode.Account || status.Account is null)
            throw new OnlineException(OnlineFailure.UserIdentityRequired);
        var state = await store.LoadAsync(status.Account.Id, NextMoeOAuthIdentity.ClientId, token).ConfigureAwait(false)
            ?? new(status.Account.Id, NextMoeOAuthIdentity.ClientId, AuthorizedSettings(status), [], [], [], []);
        return auth.AuthContext.Accept(fence, () =>
        {
            token.ThrowIfCancellationRequested();
            return state;
        });
    }

    private async Task<T> WithAccountAsync<T>(
        Func<AccountSyncState, OnlineAuthSnapshot, CancellationToken, Task<T>> operation,
        CancellationToken cancellation)
    {
        // A queued command belongs to the account that requested it.
        var fence = await auth.AuthContext.CaptureAsync(cancellation).ConfigureAwait(false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, fence.Changed);
        using var serialLease = await SemaphoreLease.EnterAsync(serial, stop.Token).ConfigureAwait(false);
        var state = await LoadAccountAsync(fence, stop.Token).ConfigureAwait(false);
        return await operation(state, fence, stop.Token).ConfigureAwait(false);
    }

    private async Task SaveFenced(AccountSyncState state, OnlineAuthSnapshot fence, CancellationToken cancellation)
    {
        auth.AuthContext.Accept(fence, () =>
        {
            cancellation.ThrowIfCancellationRequested();
            return true;
        });
        // Existing atomic replacement does not interrupt once durable I/O starts; account/path remains immutable.
        await store.SaveAsync(state, CancellationToken.None).ConfigureAwait(false);
        issued.Clear();
        cancellation.ThrowIfCancellationRequested();
    }

    public Task<PersonalSyncPreview> PreviewAsync(PersonalSyncSettings settings, CancellationToken cancellation)
    {
        if (!settings.Valid()) throw new OnlineException(OnlineFailure.InvalidRequest);

        return WithAccountAsync<PersonalSyncPreview>(async (state, fence, token) =>
        {
            state = await FinishCatalogRedirectAsync(state, fence, token).ConfigureAwait(false);
            var plan = await PlanAsync(settings, state, fence, token).ConfigureAwait(false);
            issued.Clear();
            issued.Add(plan.Preview, plan.Remote);
            return plan.Preview;
        }, cancellation);
    }

    private async Task<(PersonalSyncPreview Preview, NextMoePersonalSnapshot Remote)> PlanAsync(PersonalSyncSettings settings,
        AccountSyncState state, OnlineAuthSnapshot fence, CancellationToken token)
    {
        var snapshot = library.ReadSnapshot(token);
        var cloud = await ReadRemote(settings, state, fence, token).ConfigureAwait(false);
        var rows = PersonalSyncPlanning.BuildRows(settings, state, snapshot, cloud,
            clock ?? TimeProvider.System, token);
        var preview = new PersonalSyncPreview(fence, state.AccountId, settings, snapshot,
            rows, cloud.Folders, cloud.Count, Now);
        auth.AuthContext.Accept(fence, () =>
        {
            token.ThrowIfCancellationRequested();
            return true;
        });
        return (preview, cloud);
    }

    private Task<NextMoePersonalSnapshot> ReadRemote(PersonalSyncSettings settings, AccountSyncState state,
        OnlineAuthSnapshot identity, CancellationToken token) =>
        NextMoePersonalSnapshot.ReadAsync(remote, settings, state, auth.AuthContext, identity, token);

    public static Dictionary<string, PersonalSyncChoice> DefaultChoices(PersonalSyncPreview preview)
        => preview.Rows.ToDictionary(row => row.Id, row => row.DefaultChoice(preview.Settings), StringComparer.Ordinal);

    public async Task<PersonalSyncResult> ApplyAsync(PersonalSyncPreview preview,
        IReadOnlyDictionary<string, PersonalSyncChoice> choices,
        bool confirmCloudRemoval, IProgress<(int Completed, int Total)>? progress, CancellationToken cancellation)
    {
        var submitted = choices.ToImmutableDictionary(StringComparer.Ordinal);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, preview.Auth.Changed);
        using var serialLease = await SemaphoreLease.EnterAsync(serial, stop.Token).ConfigureAwait(false);
        if (!issued.TryGetValue(preview, out var baseline) || Now - preview.CreatedAt > TimeSpan.FromMinutes(10))
            throw new OnlineException(OnlineFailure.Conflict);
        var state = await LoadAccountAsync(preview.Auth, stop.Token).ConfigureAwait(false);
        return await ApplyCoreAsync(state, (preview, baseline), submitted, stop.Token, confirmCloudRemoval,
            progress).ConfigureAwait(false);
    }

    private static PersonalSyncSettings AuthorizedSettings(NextMoeAuthStatus status)
    {
        var folders = status.CanWriteFolders ? PersonalSyncDirection.Bidirectional
            : status.CanReadFolders ? PersonalSyncDirection.Import : PersonalSyncDirection.Off;
        return new(PersonalSyncDirection.Bidirectional, PersonalSyncDirection.Bidirectional, folders,
            Automatic: !status.NeedsLogin && status.CanWriteFolders);
    }

    public async Task<PersonalSyncResult?> AutomaticAsync(CancellationToken cancellation, bool force = false)
    {
        var fence = await auth.AuthContext.CaptureAsync(cancellation).ConfigureAwait(false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, fence.Changed);
        using var serialLease = await SemaphoreLease.EnterAsync(serial, stop.Token).ConfigureAwait(false);
        var status = await auth.StatusAsync(stop.Token).ConfigureAwait(false);
        if (status is not { Mode: NextMoeAccessMode.Account, Account: { }, NeedsLogin: false, CanWriteFolders: true })
            return null;
        if (!force && nextAutomatic.Generation == fence.Generation && nextAutomatic.Time > Now)
            return null;

        var state = await LoadAccountAsync(fence, stop.Token, status).ConfigureAwait(false);
        if (state.Pending.Length != 0 || state.FolderCreations?.Length > 0)
            return new(0, 0, 0, "有未核对结果的 NextMoe 同步任务。");
        var local = library.ReadSnapshot(stop.Token).Entries;
        if (local.Any(x => x.HasOpenSession())) return null;
        if (state.Folders.Length == 0 && !local.Any(entry => CollectionIdentity.NextMoe(entry) is not null))
            return null;

        nextAutomatic = (fence.Generation, Now.AddMinutes(5));
        var settings = AuthorizedSettings(status);
        state = await FinishCatalogRedirectAsync(state, fence, stop.Token).ConfigureAwait(false);
        var plan = await PlanAsync(settings, state, fence, stop.Token).ConfigureAwait(false);
        var choices = AuthorizedChoices(plan.Preview, state);
        var result = await ApplyCoreAsync(state, plan, choices, stop.Token, automatic: true).ConfigureAwait(false);
        if (result.RepairedAssociations == 0)
            return !force && choices.Count == 0 && result.AssociationWarning is null ? null : result;

        // A canonical redirect commits a different local owner and account baseline.
        // Replan once against both new snapshots. Never repair again during that pass.
        state = await LoadAccountAsync(fence, stop.Token).ConfigureAwait(false);
        plan = await PlanAsync(settings, state, fence, stop.Token).ConfigureAwait(false);
        choices = AuthorizedChoices(plan.Preview, state);
        var retried = choices.Count == 0
            ? new PersonalSyncResult(0, 0, plan.Preview.Rows.Count(row => row.Conflict), "本轮没有可同步的项目。",
                result.AssociationWarning)
            { AssociationIssues = result.AssociationIssues }
            : await ApplyCoreAsync(state, plan, choices, stop.Token, automatic: true,
                previousIssues: result.AssociationIssues).ConfigureAwait(false);
        return retried with { Message = $"已更新 {result.RepairedAssociations} 部作品的 NextMoe 关联。{retried.Message}" };
    }

    private static Dictionary<string, PersonalSyncChoice> AuthorizedChoices(
        PersonalSyncPreview preview, AccountSyncState state)
    {
        var selected = new Dictionary<string, PersonalSyncChoice>(StringComparer.Ordinal);
        var imported = state.Imported.ToDictionary(x => x.WorkId, StringComparer.Ordinal);
        foreach (var row in preview.Rows)
        {
            var choice = row.AutomaticChoice(preview.Settings, imported.GetValueOrDefault(row.WorkId));
            if (choice != PersonalSyncChoice.Skip) selected.Add(row.Id, choice);
        }
        return selected;
    }

    public Task<int> ImportRatingsAsync(CancellationToken cancellation)
        => WithAccountAsync<int>(async (state, fence, token) =>
        {
            var ratings = await NextMoePersonalSnapshot.ReadRatingsAsync(remote, token).ConfigureAwait(false);
            var imported = state.Imported.ToDictionary(facts => facts.WorkId, StringComparer.Ordinal);
            var count = 0;
            var changed = false;
            foreach (var group in library.ReadSnapshot(token).NextMoeOwners)
            {
                if (group.Key is not { } id || group.Count() != 1) continue;
                ratings.TryGetValue(id, out var rating);
                if (rating is not null) count++;
                imported.TryGetValue(id, out var previous);
                if (rating?.Overall == previous?.Rating) continue;
                var facts = (previous ?? new ImportedPersonalFacts(id)) with
                { Rating = rating?.Overall, FetchedAt = rating?.UpdatedAt ?? previous?.FetchedAt };
                if (facts.Rating is null && facts.Minutes is null && facts.State is null)
                    imported.Remove(id);
                else imported[id] = facts;
                changed = true;
            }
            if (changed)
                await SaveFenced(state with { Imported = [.. imported.Values] }, fence, token).ConfigureAwait(false);
            return auth.AuthContext.Accept(fence, () =>
            {
                token.ThrowIfCancellationRequested();
                return count;
            });
        }, cancellation);
}
