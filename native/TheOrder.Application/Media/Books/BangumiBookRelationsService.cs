namespace TheOrder.Application;

// Reuses the established Bangumi transport and access generation. No parallel
// login, fake game identity, disk mirror or recursive volume fetching.
public sealed class BangumiBookRelationsService(IBangumiBookRelationsProvider provider,
    BangumiAccessContext? access = null, Func<DateTimeOffset>? clock = null) : IBangumiBookRelationsReader
{
    private readonly BangumiReads reads = new(access, clock);
    private readonly SemaphoreSlim queue = new(1);
    private readonly RecentCache<string, BangumiRelationsSnapshot> memory = new(32);

    public async Task<BangumiRelationsLoadResult> LoadAsync(string id, bool refresh, CancellationToken cancellation)
    {
        if (!CatalogIds.IsNumber(id))
            throw new InvalidDataException("书籍编号无效。");
        using var read = reads.Begin(cancellation);
        using var queued = await SemaphoreLease.EnterAsync(queue, read.Token).ConfigureAwait(false);
        read.Check();
        var key = read.Scope + ":book:" + id;
        var previous = memory.Get(key);
        if (previous is not null && !reads.Usable(previous.FetchedAtUtc)) previous = null;
        if (!refresh && previous is not null && reads.Fresh(previous.FetchedAtUtc))
            return new(previous, true, false, null);
        try
        {
            var result = await provider.FetchBookAsync(id, read.Token).ConfigureAwait(false);
            read.Check();
            if (!BangumiRelationsService.ValidSnapshot(id, result) || reads.Future(result.FetchedAtUtc))
                throw new BangumiRelationsException(MetadataFailure.InvalidResponse, "书籍关系资料不一致。");
            memory.Put(key, result);
            return new(result, false, false, null);
        }
        catch (BangumiRelationsException e) when (previous is not null && e.Transient)
        {
            if (!read.CanFallback(previous.FetchedAtUtc)) throw;
            return new(previous, true, true, "显示上次书籍关系资料。");
        }
        catch (BangumiRelationsException)
        {
            memory.Remove(key);
            throw;
        }
    }
}
