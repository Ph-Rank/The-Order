namespace TheOrder.Application;

public sealed class CollectionBindingPreview
{
    internal CollectionBindingPreview(GameDetails details, CollectionSite site, string workId, WorkMetadata work)
    {
        Details = details;
        Site = site;
        WorkId = workId;
        Title = work.Title;
        ReleaseDate = work.ReleaseDate;
        Work = work;
    }

    internal GameDetails Details { get; }
    internal WorkMetadata Work { get; }
    public CollectionSite Site { get; }
    public string WorkId { get; }
    public string Title { get; }
    public string? ReleaseDate { get; }

    public CollectionUpdate? UpdateFor(CollectionFields fields)
        => CollectionUpdate.From(WithBinding(Details.Entry), Site, fields);

    internal LibraryEntry WithBinding(LibraryEntry entry)
    {
        var bindings = entry.CollectionBindings ?? new();
        return entry with
        {
            CollectionBindings = Site switch
            {
                CollectionSite.Vndb => bindings with { Vndb = WorkId },
                CollectionSite.Bangumi => bindings with { Bangumi = WorkId },
                CollectionSite.NextMoe => bindings with { NextMoe = WorkId },
                _ => throw new ArgumentOutOfRangeException(nameof(Site))
            }
        };
    }
}

public sealed class CollectionBindingClient(OfflineLibraryClient library, IOnlineCatalog catalog,
    MetadataSourceClient metadata)
{
    public async Task<CollectionBindingPreview> ReadAsync(string entryId, CollectionSite site,
        string input, bool allowAdult,
        CancellationToken cancellation)
    {
        var details = await library.Required().DetailsAsync(entryId, cancellation).ConfigureAwait(false);
        WorkMetadata work;
        string id;
        if (site == CollectionSite.NextMoe)
        {
            if (!NextMoeProtocol.TryParseWork(input, out id))
                throw new InvalidDataException("请输入 NextMoe 作品编号或作品链接。");
            work = await catalog.DetailsAsync(id, refresh: true, cancellation).ConfigureAwait(false);
            // The catalog follows verified merges and validates the ID in each response.
            id = work.Id;
            if (!CatalogIds.IsCanonicalNextMoe(id))
                throw new InvalidDataException("NextMoe 返回的作品编号无效。");
        }
        else
        {
            var provider = site switch
            {
                CollectionSite.Vndb => "vndb",
                CollectionSite.Bangumi => "bangumi",
                _ => throw new ArgumentOutOfRangeException(nameof(site))
            };
            id = DirectMetadataIdentity.Normalize(provider, input);
            work = await metadata.PreviewAsync(provider, id, allowAdult, cancellation).ConfigureAwait(false);
            if (work.Id != provider + ":" + id
                || !CollectionIdentity.TryReadSourceWorkId(work, provider, out var reference) || reference != id)
                throw new InvalidDataException("网站返回的作品与输入编号不一致。");
        }

        if (string.IsNullOrWhiteSpace(work.Title)) throw new InvalidDataException("网站返回的作品缺少标题。");
        cancellation.ThrowIfCancellationRequested();
        return new(details, site, id, work);
    }

    public Task<ClientResult> BindAsync(CollectionBindingPreview preview, CancellationToken cancellation,
        bool catalogAssociation = false)
        => library.CommitAsync(store => store.BindCollectionAsync(preview, cancellation, catalogAssociation));
}
