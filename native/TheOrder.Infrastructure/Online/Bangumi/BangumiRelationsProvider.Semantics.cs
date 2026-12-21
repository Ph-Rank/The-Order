using TheOrder.Domain;

namespace TheOrder.Infrastructure.Online;

public sealed partial class BangumiRelationsProvider
{
    public const int MaximumSemanticSubjects = 8;
    private readonly object semanticGate = new();
    private readonly Dictionary<string, (DateTimeOffset Until,
        ImmutableArray<RelatedSemanticEvidence> Items)> semanticCache = new(StringComparer.Ordinal);

    // Reuses this provider's anonymous client, pacing, bounded bodies, request queue,
    // cancellation and one whole-operation retry/deadline budget. This is a refinement
    // of existing exact relations, not a subject search or an additional data source.
    public async Task<ImmutableArray<RelatedSemanticEvidence>> LoadAsync(string sourceSubjectId,
        ImmutableArray<BangumiRelationItem> items, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!CatalogIds.IsNumber(sourceSubjectId) || items.IsDefault
            || items.Length > BangumiRelationsService.MaxItems || items.Any(item => item is null
                || !CatalogIds.IsNumber(item.Id)))
            throw new InvalidDataException("关系来源编号无效。");
        var ids = items.Where(item => item.Kind == BangumiRelationKind.Anime && item.Relation == "动画")
            .Select(item => item.Id).Where(id => id != sourceSubjectId).Distinct(StringComparer.Ordinal)
            .Take(MaximumSemanticSubjects).ToArray();
        if (ids.Length == 0) return [];
        var lease = requests.Authorization.Capture();
        var key = lease.Scope + ":" + sourceSubjectId + ":" + string.Join(',', ids.Order(StringComparer.Ordinal));
        lock (semanticGate)
            if (semanticCache.TryGetValue(key, out var hit) && hit.Until > Now) return hit.Items;
        var result = ImmutableArray.CreateBuilder<RelatedSemanticEvidence>();
        bool complete;
        try
        {
            complete = await requests.ReadAsync(ReadEdgesAsync, cancellation, lease).ConfigureAwait(false);
        }
        catch (BangumiRelationsException e) when (e.Failure is MetadataFailure.Timeout or MetadataFailure.Offline)
        {
            complete = false;
        }
        cancellation.ThrowIfCancellationRequested();
        requests.Authorization.RequireCurrent(lease);
        var accepted = result.Distinct().ToImmutableArray();
        if (complete)
        {
            lock (semanticGate)
            {
                while (semanticCache.Count >= 32)
                    semanticCache.Remove(semanticCache.OrderBy(pair => pair.Value.Until).First().Key);
                semanticCache[key] = (Now.AddHours(1), accepted);
            }
        }
        return accepted;

        async Task<bool> ReadEdgesAsync(BangumiSubjectRequests.Budget budget)
        {
            var all = true;
            foreach (var id in ids)
            {
                try
                {
                    using var body = await GetAsync(id, true, budget).ConfigureAwait(false);
                    // Materialize before publishing. A later invalid row invalidates this entire subject.
                    var labels = ReadRelations(id, body.RootElement)
                        .Where(row => row.Id == sourceSubjectId && row.Kind == (int)BangumiRelationKind.Game)
                        .Select(row => row.Label).ToArray();
                    foreach (var label in labels) result.Add(new(sourceSubjectId, id, label));
                }
                catch (IOException)
                {
                    return false;
                }
                catch (BangumiRelationsException error)
                {
                    all = false;
                    if (error.Failure is MetadataFailure.RateLimited or MetadataFailure.Timeout) break;
                }
            }
            return all;
        }
    }
}
