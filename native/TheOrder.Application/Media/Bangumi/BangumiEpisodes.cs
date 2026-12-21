namespace TheOrder.Application;

// A public subject-scoped wiki directory. Type and Sort are source facts, not a
// playback position, personal progress, or replacement for the subject eps count.
public sealed record BangumiEpisode(int Id, string SubjectId, int Type, decimal Sort,
    string Title, string OriginalTitle, string? AirDate, string Duration, string Summary);

public sealed record BangumiEpisodePage(string SubjectId, int Offset, int Total,
    BangumiEpisode[] Episodes, DateTimeOffset FetchedAtUtc);

public sealed record BangumiEpisodesResult(BangumiEpisodePage Page, bool FromCache, bool IsStale, string? Warning);

public interface IBangumiEpisodesProvider
{
    Task<BangumiEpisodePage> FetchEpisodesAsync(string subjectId, int offset, CancellationToken cancellation);
}

public interface IBangumiEpisodesReader
{
    Task<BangumiEpisodesResult> LoadAsync(string subjectId, int offset, bool refresh, CancellationToken cancellation);
}

public sealed class BangumiEpisodesService(IBangumiEpisodesProvider provider,
    Func<DateTimeOffset>? clock = null, BangumiAccessContext? access = null) : IBangumiEpisodesReader
{
    public const int PageSize = 50, MaximumOffset = 10000, MaximumTotal = 1000000, MaximumPages = 32;
    private readonly BangumiReads reads = new(access, clock);
    private readonly RecentCache<string, BangumiEpisodePage> saved = new(MaximumPages);

    public static bool Valid(string id, int offset, BangumiEpisodePage? page) =>
        CatalogIds.IsNumber(id) && offset is >= 0 and <= MaximumOffset &&
            offset % PageSize == 0
        && page is not null && page.SubjectId == id && page.Offset == offset && page.Total is >= 0 and <= MaximumTotal
        && page.FetchedAtUtc != default && page.Episodes is { Length: <= PageSize }
        && page.Episodes.Length <= Math.Max(0, page.Total - offset)
        && (page.Total <= offset || page.Episodes.Length > 0)
        && page.Episodes.All(x => x is not null && x.Id > 0 && x.SubjectId == id && x.Type is >= 0 and <= 6
            && x.Sort is >= 0 and <= MaximumTotal && MediaFields.Line(x.Title, 2000) &&
            MediaFields.Line(x.OriginalTitle, 2000)
            && (x.AirDate is null || MediaFields.Line(x.AirDate, 100, false)) && MediaFields.Line(x.Duration, 200) &&
            MediaFields.Text(x.Summary, 32768))
        && page.Episodes.Select(x => x.Id).Distinct().Count() == page.Episodes.Length;

    public async Task<BangumiEpisodesResult> LoadAsync(string subjectId, int offset, bool refresh,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!CatalogIds.IsNumber(subjectId) || offset is < 0 or > MaximumOffset ||
            offset % PageSize != 0)
            throw new InvalidDataException("Bangumi 章节身份或页码无效。");
        using var read = reads.Begin(cancellation);
        var key = read.Scope + ":" + subjectId + ":" + offset;
        BangumiEpisodePage? previous;
        lock (reads.Requests)
        {
            read.Check();
            previous = saved.Peek(key);
            if (previous is not null && (!Valid(subjectId, offset, previous) || !reads.Usable(previous.FetchedAtUtc)))
            {
                saved.Remove(key);
                previous = null;
            }
            if (!refresh && previous is not null && reads.Fresh(previous.FetchedAtUtc))
                return new(saved.Get(key)!, true, false, null);
            read.Claim(key);
        }
        void Require()
        {
            read.Check();
            if (!read.CanCommit()) throw new OperationCanceledException("章节资料已切换。", read.Token);
        }
        try
        {
            var page = await provider.FetchEpisodesAsync(subjectId, offset, read.Token).ConfigureAwait(false);
            Require();
            if (!Valid(subjectId, offset, page) || reads.Future(page.FetchedAtUtc))
                throw new BangumiRelationsException(MetadataFailure.InvalidResponse, "Bangumi 章节身份或资料格式无效。");
            lock (reads.Requests)
            {
                Require();
                saved.Put(key, page);
            }
            return new(page, false, false, offset == MaximumOffset && offset + page.Episodes.Length < page.Total
                ? "章节目录较长，本次读取已到页码上限；完整目录可在 Bangumi 查看。"
                : null);
        }
        catch (BangumiRelationsException e) when (e.Transient)
        {
            Require();
            if (previous is null || !reads.Usable(previous.FetchedAtUtc)) throw;
            return new(previous, true, true, "暂时无法更新，显示之前读取的 Bangumi 章节目录。");
        }
        catch (BangumiRelationsException)
        {
            lock (reads.Requests)
                if (read.OwnsKey) saved.Remove(key);
            throw;
        }
    }
}
