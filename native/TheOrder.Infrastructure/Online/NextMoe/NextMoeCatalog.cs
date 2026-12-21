using TheOrder.Domain;
using static TheOrder.Infrastructure.Online.NextMoeJson;
using static TheOrder.Infrastructure.Online.CatalogJson;

namespace TheOrder.Infrastructure.Online;

public sealed partial class NextMoeCatalog(CatalogTransport transport, bool includeExplicit = true,
    Func<DateTimeOffset>? clock = null) : IRecognitionCatalog, ICatalogCoverSource, ICatalogReleaseReader
{
    private DateTimeOffset Now => (clock ?? (() => DateTimeOffset.UtcNow))();

    private Dictionary<string, string> Parameters() => new() { ["nsfw"] = includeExplicit ? "true" : "false" };

    private Dictionary<string, string> PageParameters(string? cursor)
    {
        if (cursor is not null && !NextMoeProtocol.PageCursor(cursor))
            throw new OnlineException(OnlineFailure.InvalidRequest);
        var page = Parameters();
        page["limit"] = "20";
        if (cursor is not null) page["cursor"] = cursor;
        return page;
    }

    private static string? PageCursor(JsonElement root, int maxRows = 20)
    {
        RequireList(root, maxRows);
        var next = Text(root, "next_cursor");
        if (next.Length == 0) return null;
        return NextMoeProtocol.PageCursor(next) ? next : throw new OnlineException(OnlineFailure.InvalidResponse);
    }

    public Task<OnlinePage> SearchAsync(string query, string? cursor, CancellationToken cancellation)
    {
        var q = query.Trim();
        if (q.Length is < 1 or > 512) throw new OnlineException(OnlineFailure.InvalidRequest);
        var page = PageParameters(cursor);
        page["object"] = "work";
        page["q"] = q;
        return transport.Operation<OnlinePage>(async scope =>
        {
            using var search = await transport.GetAsync("catalog/search", page, scope).ConfigureAwait(false);
            var root = search.RootElement;
            var next = PageCursor(root);
            var ids = new List<string>();
            foreach (var hit in Rows(root, "items"))
            {
                var id = Text(hit, "id");
                if (Text(hit, "object") != "search_result" || Text(hit, "target_object") != "work" ||
                    !CatalogIds.IsNextMoe(id))
                    throw new OnlineException(OnlineFailure.InvalidResponse);
                if (!ids.Contains(id)) ids.Add(id);
            }
            if (ids.Count == 0) return new([], next);
            var p = Parameters();
            p["ids"] = string.Join(',', ids);
            p["include"] = "ratings,companies,refs,titles,covers";
            using var batch = await transport.GetAsync("catalog/works", p, scope).ConfigureAwait(false);
            RequireList(batch.RootElement);
            var works = new Dictionary<string, WorkMetadata>();
            foreach (var dto in GameRows(Rows(batch.RootElement, "items").Where(row => ids.Contains(Text(row, "id")))))
            {
                var work = NextMoeMetadata.Map(dto, includeExplicit, Now);
                works[work.Id] = work;
            }
            scope.Checkpoint(OnlineAcceptanceStage.Mapped);
            return new([.. ids.Where(works.ContainsKey).Select(id => works[id])], next);
        }, cancellation);
    }

    public Task<WorkMetadata> DetailsAsync(string id, bool refresh, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!CatalogIds.IsNextMoe(id)) throw new OnlineException(OnlineFailure.InvalidRequest);
        return details.LoadAsync(new(id), refresh, async scope =>
        {
            using var body = await ReadDetailAsync(CatalogEntityKind.Work, id, scope).ConfigureAwait(false);
            return (NextMoeMetadata.Map(body.RootElement, includeExplicit, Now), body.Bytes);
        }, cancellation);
    }

    public Task TestConnectionAsync(CancellationToken cancellation) => transport.Operation(async scope =>
    {
        var p = Parameters();
        p["limit"] = "1";
        using var body = await transport.GetAsync("catalog/works", p, scope).ConfigureAwait(false);
        RequireList(body.RootElement);
        return true;
    }, cancellation);

    public Task<ImmutableDictionary<string,
        string?>> CoversAsync(ImmutableArray<string> ids, CancellationToken cancellation)
    {
        if (ids.IsDefault || ids.Length is < 1 or > 100 || ids.Any(id => !CatalogIds.IsNextMoe(id)))
            throw new OnlineException(OnlineFailure.InvalidRequest);
        return transport.Operation(scope => ReadCoversAsync(ids, scope), cancellation);
    }

    // Shared operation scope preserves the original credential generation, timeout and
    // cancellation when a compact appearance/credit list needs its missing artwork.
    private async Task<ImmutableDictionary<string,
        string?>> ReadCoversAsync(ImmutableArray<string> ids, RequestBudget scope)
    {
        var p = Parameters();
        p["ids"] = string.Join(',', ids.Distinct(StringComparer.Ordinal));
        p["include"] = "covers";
        p["limit"] = "100";
        using var response = await transport.GetAsync("catalog/works", p, scope).ConfigureAwait(false);
        RequireList(response.RootElement, 100);
        var result = ImmutableDictionary.CreateBuilder<string, string?>();
        foreach (var row in Rows(response.RootElement, "items"))
        {
            var id = Text(row, "id");
            if (!ids.Contains(id) ||
                KunGalGalgameId(row) is null) continue; // No merged identities, other media or unclaimed pages.
            result[id] = NextMoeMetadata.MapCovers(row, includeExplicit).Url;
        }
        return result.ToImmutable();
    }

    private static void RequireList(JsonElement root, int maximum = int.MaxValue)
    {
        var rows = Field(root, "items");
        if (Text(root, "object") != "list" || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > maximum)
            throw new OnlineException(OnlineFailure.InvalidResponse);
    }
}
