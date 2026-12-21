using TheOrder.Domain;
using static TheOrder.Infrastructure.Online.CatalogJson;

namespace TheOrder.Infrastructure.Online;

public sealed partial class NextMoeCatalog
{
    public Task<OnlinePage> SearchVisibleAsync(string query, string? cursor, bool showNsfw,
        CancellationToken cancellation)
    {
        var q = query.Trim();
        if (q.Length is < 1 or > 512) throw new OnlineException(OnlineFailure.InvalidRequest);
        var page = PageParameters(cursor);
        page["q"] = q;
        page["include"] = "ratings,companies,refs,titles,covers";
        return VisibleWorksAsync(page, showNsfw, cancellation);
    }

    public async Task<CatalogEntityWorks> TagWorksVisibleAsync(string id, string? cursor, bool showNsfw,
        CancellationToken cancellation)
    {
        if (!CatalogIds.IsNextMoe(id)) throw new OnlineException(OnlineFailure.InvalidRequest);
        var query = PageParameters(cursor);
        query["tag_id"] = id;
        query["include"] = "titles,refs,covers";
        var page = await VisibleWorksAsync(query, showNsfw, cancellation).ConfigureAwait(false);
        return new(page.Items, page.NextCursor);
    }

    private Task<OnlinePage> VisibleWorksAsync(Dictionary<string, string> page, bool showNsfw,
        CancellationToken cancellation)
    {
        // r18 is a fact rating, independent of the site's SFW/NSFW display classification.
        if (!showNsfw) page["content_limit"] = "sfw";
        return transport.Operation<OnlinePage>(async scope =>
        {
            using var body = await transport.GetAsync("catalog/works", page, scope).ConfigureAwait(false);
            var next = PageCursor(body.RootElement);
            var works = new List<TheOrder.Domain.WorkMetadata>();
            foreach (var row in Rows(body.RootElement, "items"))
            {
                if (MapDiscoveryWork(row, showNsfw) is { } work && works.All(w => w.Id != work.Id))
                    works.Add(work);
            }
            scope.Checkpoint(OnlineAcceptanceStage.Mapped);
            return new([.. works], next);
        }, cancellation);
    }

    private TheOrder.Domain.WorkMetadata? MapDiscoveryWork(JsonElement row, bool showNsfw)
    {
        if (Text(row, "object") != "work" || !CatalogIds.IsNextMoe(Text(row, "id")))
            throw new OnlineException(OnlineFailure.InvalidResponse);
        // Works can appear before a community-site claim. Use the editorial classification,
        // which is independent of the age rating and the cover's image classification.
        if (Text(row, "medium") != "galgame") return null;
        if (!showNsfw)
        {
            var limit = Field(row, "content_limit");
            if (limit.ValueKind != JsonValueKind.String || limit.GetString() is not ("sfw" or "nsfw"))
                throw new OnlineException(OnlineFailure.InvalidResponse);
            if (limit.GetString() == "nsfw") return null;
        }
        return NextMoeMetadata.Map(row, includeExplicit && showNsfw, Now);
    }
}

// Only discovery search and tag-result lists are restricted. Direct local metadata,
// recognition, cover choice and refresh retain their original catalog contract.
public sealed class CatalogBrowseClient(NextMoeCatalog catalog, CatalogBrowsePolicy policy) : IOnlineCatalog
{
    public NextMoeCatalog Metadata { get; } = catalog;

    private async Task<T> Current<T>(Func<bool, Task<T>> request, CancellationToken cancellation)
    {
        var scope = policy.Capture();
        policy.Check(scope, cancellation);
        var result = await request(scope.ShowNsfw).ConfigureAwait(false);
        policy.Check(scope, cancellation);
        return result;
    }

    public Task<OnlinePage> SearchAsync(string query, string? cursor, CancellationToken cancellation) =>
        Current(show => Metadata.SearchVisibleAsync(query, cursor, show, cancellation), cancellation);

    public Task<CatalogEntityWorks> EntityWorksAsync(CatalogEntityKind kind, string id, string? cursor,
        CancellationToken cancellation) =>
        Current(show => kind == CatalogEntityKind.Tag ? Metadata.TagWorksVisibleAsync(id, cursor, show, cancellation)
            : Metadata.EntityWorksAsync(kind, id, cursor, cancellation), cancellation);

    public Task<CatalogEntityDetail> EntityAsync(CatalogEntityKind kind, string id, CancellationToken cancellation) =>
        Current(_ => Metadata.EntityAsync(kind, id, cancellation), cancellation);

    public Task<CatalogEntityPage> TraitCharactersAsync(string id, string? cursor, CancellationToken cancellation) =>
        Current(_ => Metadata.TraitCharactersAsync(id, cursor, cancellation), cancellation);

    public Task<WorkMetadata> DetailsAsync(string id, bool refresh, CancellationToken cancellation) =>
        Metadata.DetailsAsync(id, refresh, cancellation);

    public Task TestConnectionAsync(CancellationToken cancellation) => Metadata.TestConnectionAsync(cancellation);

    public void ClearCache() => Metadata.ClearCache();
}
