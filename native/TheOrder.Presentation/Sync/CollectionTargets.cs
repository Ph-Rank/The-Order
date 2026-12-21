using System.Collections.Immutable;
using TheOrder.Domain;

namespace TheOrder.Presentation;

public sealed record CollectionWrite(string EntryId, string Name, CollectionUpdate Update,
    CollectionFields Fields = CollectionFields.All)
{
    public CollectionProblem Problem(string reason) => new(EntryId, Name, reason, Fields);
}

public sealed record CollectionProblem(string EntryId, string Name, string Reason, CollectionFields Fields,
    string? OldId = null, string? SuggestedId = null, bool CatalogAssociation = false);

public sealed record CollectionWriteBatch(CollectionSite Site, CollectionWrite[] Writes,
    CollectionProblem[] MissingAssociations, CollectionProblem[] MissingFields, string? Unavailable = null)
{
    public int Completed { get; internal set; }
}

// Capture destinations when the edit is confirmed. Never substitute a different signed-in
// account while a batch waits behind another write. Recheck local ownership at dispatch.
public sealed class CollectionTargets(VndbSettingsViewModel vndb, BangumiSettingsViewModel bangumi,
    NextMoeSettingsViewModel nextMoe,
    IBangumiCollectionWriter bangumiWriter, INextMoeCollectionWriter nextMoeWriter, Func<LibrarySnapshot?> snapshot)
{
    private readonly VndbAccount? vndbAccount = vndb.ConnectedAccount;
    private readonly BangumiAccessSnapshot bangumiAccess = bangumi.Access.Capture();

    public long? NextMoeGeneration { get; } = CaptureNextMoe(nextMoe);

    private static long? CaptureNextMoe(NextMoeSettingsViewModel settings)
    {
        var generation = settings.Access.AuthContext.Generation;
        return settings.Status is { Mode: NextMoeAccessMode.Account, NeedsLogin: false } ? generation : null;
    }

    public bool Includes(CollectionSite site) => site switch
    {
        CollectionSite.Vndb => vndbAccount is not null,
        CollectionSite.Bangumi => bangumiAccess.Authorized,
        CollectionSite.NextMoe => NextMoeGeneration.HasValue,
        _ => false
    };

    public async Task<ClientResult> ConfirmBindingAsync(CollectionBindingClient binding,
        CollectionBindingPreview selected,
        CollectionProblem problem, CancellationToken cancellation)
    {
        if (problem.CatalogAssociation && problem.OldId is { } oldId && problem.SuggestedId == selected.WorkId
            && NextMoeGeneration is { } generation)
        {
            var fence = await nextMoe.Access.AuthContext.CaptureAsync(cancellation);
            if (fence.Generation != generation)
                return new(ClientOutcome.Conflict, "NextMoe 授权已变化，请重新确认。");
            return await nextMoe.ConfirmCatalogMergeAsync(selected, oldId, fence, cancellation);
        }
        return await binding.BindAsync(selected, cancellation, problem.CatalogAssociation);
    }

    public CollectionWriteBatch Prepare(CollectionSite site, ImmutableArray<CollectionEdit> edits)
    {
        if (!Includes(site))
        {
            var name = CollectionUpdate.SiteName(site);
            var reconnect = site switch
            {
                CollectionSite.Vndb => vndb.Connected,
                CollectionSite.Bangumi => bangumi.HasAuthorization,
                _ => nextMoe.HasSavedAccount
            };
            var message = reconnect ? $"请重新连接 {name} 账号。" : $"请先连接 {name} 账号。";
            return new(site, [], [], [], "未写入作品。" + message);
        }

        var writes = new List<CollectionWrite>();
        var missingAssociations = new List<CollectionProblem>();
        var missingFields = new List<CollectionProblem>();
        foreach (var edit in edits)
        {
            var entry = edit.Entry;
            if (CollectionUpdate.From(entry, site, edit.Fields) is { } update)
                writes.Add(new(entry.Id, entry.Name, update, edit.Fields));
            else if (CollectionIdentity.Resolve(entry, site) is null)
                missingAssociations.Add(new(entry.Id, entry.Name, "缺少可确认的作品关联。", edit.Fields));
            else
                missingFields.Add(new(entry.Id, entry.Name, "本次修改没有可写入的游玩状态或评分。", edit.Fields));
        }
        return new(site, [.. writes], [.. missingAssociations], [.. missingFields]);
    }

    public async Task<(string Message, bool Failed, bool NeedsReview, List<CollectionProblem> Problems)> SubmitAsync(
        CollectionWriteBatch batch, Action<int> progress, CancellationToken cancellation)
    {
        var site = batch.Site;
        var writes = batch.Writes;
        var access = site == CollectionSite.NextMoe && writes.Length > 0
            ? await nextMoe.Access.AuthContext.CaptureAsync(cancellation) : default;
        List<CollectionProblem> problems = [.. batch.MissingAssociations, .. batch.MissingFields];
        LibrarySnapshot? checkedSnapshot = null;
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        int failed = 0, skipped = 0, repaired = 0;
        string? issue = null;

        for (int i = 0; i < writes.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            if (i > 0 && i % 5 == 0) progress(i);
            var write = writes[i];
            if (site == CollectionSite.NextMoe
                && (access.Generation != NextMoeGeneration || access.Changed.IsCancellationRequested
                || nextMoe.Status is not { Mode: NextMoeAccessMode.Account, NeedsLogin: false }))
            {
                Unsent(i, "NextMoe 授权已变化或失效。");
                break;
            }

            var current = snapshot();
            if (current is not null && !ReferenceEquals(checkedSnapshot, current))
            {
                checkedSnapshot = current;
                duplicates.Clear();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in current.Entries)
                    if (CollectionIdentity.Resolve(entry, site) is { } id && !seen.Add(id)) duplicates.Add(id);
            }
            if (duplicates.Contains(write.Update.WorkId))
            {
                skipped++;
                problems.Add(write.Problem($"多部书架作品关联到同一个编号（{write.Update.WorkId}）。"));
                continue;
            }
            if (current?.Find(write.EntryId) is not { } owner ||
                write.Update.RetainCurrentFields(owner) is not { } update)
            {
                skipped++;
                problems.Add(write.Problem("作品、关联或待写入的字段在同步前已变更。"));
                continue;
            }

            try
            {
                if (site == CollectionSite.Vndb)
                    await vndb.WriteAsync(update, vndbAccount!, cancellation);
                else if (site == CollectionSite.Bangumi)
                    await bangumiWriter.WriteAsync(update, bangumiAccess, cancellation);
                else
                {
                    var (problem, redirected) = await WriteNextMoeAsync(write, update, owner, access, cancellation);
                    if (redirected) repaired++;
                    if (problem is not null)
                    {
                        failed++;
                        issue ??= problem.Reason;
                        problems.Add(problem);
                        continue;
                    }
                }
                batch.Completed++;
            }
            catch (CollectionSyncException error)
            {
                failed++;
                issue ??= error.Message;
                problems.Add(write.Problem(error.Message));
                if (error.Failure is CollectionSyncFailure.Changed or CollectionSyncFailure.Unauthorized
                    or CollectionSyncFailure.MissingPermission or CollectionSyncFailure.RateLimited
                    or CollectionSyncFailure.Offline or CollectionSyncFailure.Timeout or
                        CollectionSyncFailure.UnsupportedMediaType)
                {
                    Unsent(i + 1, error.Message);
                    break;
                }
            }
        }

        var message = writes.Length > 0 ? $"已写入 {batch.Completed} 部作品。" : "未写入作品。";
        if (repaired > 0) message += $" 已更新 {repaired} 部作品的 NextMoe 关联。";
        if (failed > 0) message += $" {failed} 部未完成。{issue}";
        if (skipped > 0) message += $" 跳过 {skipped} 部关联不唯一或资料已变化的作品。";
        if (batch.MissingAssociations.Length > 0)
            message += $" {batch.MissingAssociations.Length} 部缺少可确认的作品关联。";
        if (batch.MissingFields.Length > 0)
            message += $" {batch.MissingFields.Length} 部没有可写入的状态或评分。";
        return (message, failed > 0, skipped > 0 || batch.MissingAssociations.Length > 0, problems);

        void Unsent(int first, string reason)
        {
            issue ??= reason;
            failed += writes.Length - first;
            for (int i = first; i < writes.Length; i++)
                problems.Add(writes[i].Problem("本轮尚未提交。" + reason));
        }
    }

    private async Task<(CollectionProblem? Problem, bool Redirected)> WriteNextMoeAsync(CollectionWrite write,
        CollectionUpdate update, LibraryEntry owner, OnlineAuthSnapshot access, CancellationToken cancellation)
    {
        var result = await nextMoeWriter.WriteAsync(update, access, cancellation);
        var id = update.WorkId;
        if (result.MergedInto is { } merged)
        {
            var repair = await nextMoe.RepairCollectionMergeAsync(write.EntryId, id, merged, access, cancellation);
            if (repair.UpdatedId is { } newId)
            {
                id = newId;
                var latest = snapshot()?.Find(write.EntryId);
                result = latest is not null && (update with { WorkId = newId }).RetainCurrentFields(latest) is { } retry
                    ? await nextMoeWriter.WriteAsync(retry, access, cancellation)
                    : new(false, false, "待写入的字段已变化，请核对最新资料。");
            }
            else
                result = result with { Error = repair.Error ?? result.Error, MergedInto = repair.SuggestedId };
        }

        if (result.Error is not { } error) return (null, id != update.WorkId);
        var reason = (result.StateSynced ? "游玩状态已写入，评分待确认。 " : "") + error;
        return (write.Problem(reason) with
        {
            OldId = id,
            SuggestedId = result.MergedInto,
            CatalogAssociation = owner.Metadata?.Id == update.WorkId && result.MergedInto is not null
        }, id != update.WorkId);
    }
}
