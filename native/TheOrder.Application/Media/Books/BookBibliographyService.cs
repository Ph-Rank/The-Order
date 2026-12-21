namespace TheOrder.Application;

public sealed class BookBibliographyService(IBookBibliographyProvider provider,
    IMediaMetadataCache<BookCacheValue>? cache = null,
    IBookPublicationBindings? choices = null, Func<DateTimeOffset>? clock = null) : IBookBibliographyReader
{
    public static readonly TimeSpan FreshFor = TimeSpan.FromDays(7), MaximumStaleAge = TimeSpan.FromDays(30);
    // Keep removals spanning multiple entity levels ordered with confirmations, including their review fetch.
    private readonly SemaphoreSlim reads = new(1), writes = new(1);
    private readonly RecentCache<string, BookCacheValue> memory = new(64);

    private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;

    public async Task<BookSearchResult> SearchAsync(BookSearchQuery query, bool refresh, CancellationToken cancellation)
    {
        if (!query.IsValid) throw new InvalidDataException("请填写原文标题或有效 ISBN。");
        var key = query.Key;
        var (value, cached, stale, warning) = await ReadAsync(key, refresh,
            async token => new(key, Search: await provider.SearchAsync(query, token).ConfigureAwait(false),
                CachedAtUtc: Now),
            cancellation, query.Isbn).ConfigureAwait(false);
        return new(value.Search!, cached, stale, warning);
    }

    public async Task<BookPublicationResult> LoadAsync(string id, bool refresh, CancellationToken cancellation)
    {
        if (!BookValidation.NdlId(id)) throw new InvalidDataException("书目编号无效。");
        var key = "publication:" + id;
        var (value, cached, stale, warning) = await ReadAsync(key, refresh,
            async token => new(key, Publication: await provider.FetchAsync(id, token).ConfigureAwait(false),
                CachedAtUtc: Now),
            cancellation).ConfigureAwait(false);
        return new(value.Publication!, cached, stale, warning);
    }

    private async Task<(BookCacheValue Value, bool Cached, bool Stale,
        string? Warning)> ReadAsync(string key, bool refresh,
        Func<CancellationToken, Task<BookCacheValue>> fetch, CancellationToken cancellation, string? isbn = null)
    {
        using var readsLease = await SemaphoreLease.EnterAsync(reads, cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        // The search key is a digest. Verify the requested ISBN against every result
        // on admission, both from disk and from the provider. Accepted rows are immutable.
        bool Matches(BookCacheValue value) => value.Key == key && BookValidation.Cache(value)
            && (isbn is null || value.Search is { } page && page.Publications.All(p => p.Isbns.Contains(isbn)));
        bool Usable(IMetadataEntry entry) => entry.Usable(Now, MaximumStaleAge);

        var previous = memory.Get(key);
        if (previous is null && cache is not null)
        {
            try
            {
                previous = await cache.ReadAsync(key, cancellation).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or
                System.Text.Json.JsonException)
            { }
            cancellation.ThrowIfCancellationRequested();
            if (previous is not null && Matches(previous) && Usable(previous))
                Put(previous);
            else previous = null;
        }
        if (!refresh && previous is not null && Usable(previous) && Now - previous.CachedAtUtc < FreshFor)
            return (previous, true, false, null);
        try
        {
            var value = await fetch(cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (!Matches(value))
                throw new BookProviderException(MetadataFailure.InvalidResponse,
                               isbn is not null || value.Search is not null ? "书目 ISBN 或资料格式不一致。" : "书目编号或资料格式不一致。");
            string? warning = null;
            if (cache is not null)
                try
                {
                    await cache.WriteAsync(value, cancellation).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    warning = "当前书目已读取，本地缓存暂不可保存。";
                }
            // A completed disk replacement is also the memory state if cancellation raced it.
            if (cache is null || warning is not null) cancellation.ThrowIfCancellationRequested();
            Put(value);
            cancellation.ThrowIfCancellationRequested();
            return (value, false, false, warning);
        }
        catch (BookProviderException e) when (previous is not null && e.Transient && Usable(previous))
        {
            cancellation.ThrowIfCancellationRequested();
            return (previous, true, true, "暂时无法更新，显示上次书目资料。" + e.Message);
        }
        catch (BookProviderException e) when (e.InvalidatesContent)
        {
            var rejected = new BookCacheValue(key, Now, Rejected: true);
            Put(rejected);
            if (cache is not null)
            {
                try
                {
                    await cache.WriteAsync(rejected, cancellation).ConfigureAwait(false);
                }
                catch (Exception storage) when (storage is IOException or UnauthorizedAccessException) { }
            }
            throw;
        }
    }

    private void Put(BookCacheValue value) => memory.Put(value.Key, value);

    public async Task<BookPublicationBinding[]> BindingsAsync(BookSource source, CancellationToken cancellation)
    {
        if (!source.IsValid) throw new InvalidDataException("书籍身份无效。");
        if (choices is null) return [];
        // Classification and descriptive facts may change while the provider ID
        // remains the same. Discover old choices, retaining their original scope;
        // changed evidence is visible as NeedsReview instead of disappearing.
        var saved = new List<BookPublicationBinding>();
        foreach (var level in Enum.GetValues<BookEntityLevel>())
        {
            var identity = source.Identity with { Level = level };
            var rows = await choices.ReadAsync(identity, cancellation).ConfigureAwait(false);
            if (!BookValidation.Bindings(identity, rows)) throw new IOException("出版关联不可读取，原文件保留。");
            saved.AddRange(rows);
        }
        return saved.GroupBy(x => x.PublicationId, StringComparer.Ordinal).Select(group =>
        {
            var chosen = group.OrderByDescending(source.Matches)
                .ThenByDescending(x => x.ConfirmedAtUtc).First();
            return chosen with { NeedsReview = !source.Matches(chosen) };
        }).ToArray();
    }

    public async Task ConfirmAsync(BookSource source, BookPublication publication, CancellationToken cancellation)
    {
        if (choices is null) throw new IOException("当前环境无法保存出版关联。");
        if (!source.IsValid || !BookValidation.Publication(publication) ||
            source.ConfirmationBlock(publication).Length > 0)
            throw new InvalidDataException("该出版记录与当前单卷 ISBN 不一致，或属于聚合书目。");
        using var writesLease = await SemaphoreLease.EnterAsync(writes, cancellation).ConfigureAwait(false);
        // A search summary is not confirmation evidence. Reload the exact NDL
        // independent source record and ensure it did not change underneath UI.
        var loaded = await LoadAsync(publication.Id, false, cancellation).ConfigureAwait(false);
        if (loaded.IsStale) throw new IOException("出版资料暂时无法更新，保留已有关联；请更新后再确认新的关联。");
        var verified = loaded.Publication;
        if (!SameReviewedPublication(publication, verified))
            throw new InvalidDataException("书目已变化，请重新核对后确认。");
        var binding = new BookPublicationBinding(source.Identity, source.Fingerprint, publication.Id, Now,
            "用户核对出版记录 · " + source.Identity.Key + " → NDL " + publication.Id);
        await choices.UpdateAsync(source.Identity, existing =>
        {
            var updated = existing.Where(x => x.PublicationId != publication.Id).Append(binding).ToArray();
            if (updated.Length > BookValidation.MaximumBindings) throw new IOException("该条目的出版关联已达上限。");
            return updated;
        }, cancellation).ConfigureAwait(false);
    }

    private static bool SameReviewedPublication(BookPublication reviewed, BookPublication current)
    {
        static bool SameSet(IEnumerable<string> left, IEnumerable<string> right) =>
            left.ToHashSet(StringComparer.Ordinal).SetEquals(right);
        // Edition-level facts authorize the choice. Freshness, contributor wording
        // and bibliographic-series annotations can change without changing that choice.
        return reviewed.Id == current.Id && reviewed.Title == current.Title && reviewed.BaseTitle == current.BaseTitle
            && reviewed.Volume == current.Volume && reviewed.Edition == current.Edition
            && reviewed.PublicationDate == current.PublicationDate && !current.IsAggregate
            && SameSet(reviewed.Isbns, current.Isbns) && SameSet(reviewed.SetIsbns, current.SetIsbns)
            && SameSet(reviewed.Publishers, current.Publishers) && SameSet(reviewed.Languages, current.Languages);
    }

    public async Task RemoveAsync(BookSource source, string publicationId, CancellationToken cancellation)
    {
        if (!source.IsValid || !BookValidation.NdlId(publicationId) || choices is null)
            throw new InvalidDataException("出版关联无效。");
        using var writesLease = await SemaphoreLease.EnterAsync(writes, cancellation).ConfigureAwait(false);
        foreach (var level in Enum.GetValues<BookEntityLevel>())
        {
            await choices.UpdateAsync(source.Identity with { Level = level }, saved =>
                saved.Any(x => x.PublicationId == publicationId)
                    ? saved.Where(x => x.PublicationId != publicationId).ToArray()
                    : null,
                cancellation).ConfigureAwait(false);
        }
    }
}
