using TheOrder.Domain;
using static TheOrder.Infrastructure.Online.NextMoeJson;
using static TheOrder.Infrastructure.Online.CatalogJson;

namespace TheOrder.Infrastructure.Online;

public sealed partial class NextMoeCatalog
{
    // One closed mapping for both the requested family and the returned object.
    // Only detail requests may follow a merge. Lists and writes never change owners.
    private async Task<CatalogResponse> ReadDetailAsync(CatalogEntityKind kind, string id, RequestBudget budget)
    {
        var (family, expected, include) = kind switch
        {
            CatalogEntityKind.Work => ("works", "work",
                "titles,refs,relations,links,intros,covers,screenshots,companies,ratings,tags,characters,credits,engines,series"),
            CatalogEntityKind.Character => ("characters", "character",
                "image,figure,intros,refs,aliases,traits,gender,birthday,height_cm,weight_kg,measurements,blood_type,instance_of_id,work_count"),
            CatalogEntityKind.Company => ("companies", "company", "aliases,logo,intros,links"),
            CatalogEntityKind.CreditName => ("credit-names", "credit_name", "aliases,photo,siblings,intros,links,refs"),
            CatalogEntityKind.Person => ("persons", "person", ""),
            CatalogEntityKind.Series => ("series", "series", "intros,refs"),
            CatalogEntityKind.Tag => ("tags", "tag", "intros"),
            CatalogEntityKind.Trait => ("traits", "trait", "aliases,description,intros"),
            CatalogEntityKind.Engine => ("engines", "engine", ""),
            _ => throw new OnlineException(OnlineFailure.InvalidRequest)
        };
        var query = Parameters();
        if (include.Length != 0) query["include"] = include;
        var visited = new HashSet<string>(StringComparer.Ordinal);
        while (visited.Count < 4)
        {
            if (!visited.Add(id)) throw new OnlineException(OnlineFailure.MergeLoop);
            try
            {
                return await transport.GetAsync($"catalog/{family}/{id}", query, budget, (expected,
                    id)).ConfigureAwait(false);
            }
            catch (MergedWorkException merged)
            {
                id = merged.CanonicalId;
            }
        }
        throw new OnlineException(OnlineFailure.MergeLimit);
    }

    public Task<CatalogEntityDetail> EntityAsync(CatalogEntityKind kind, string id, CancellationToken cancellation)
    {
        if (!CatalogIds.IsNextMoe(id) || kind == CatalogEntityKind.Work || !Enum.IsDefined(kind))
            throw new OnlineException(OnlineFailure.InvalidRequest);
        return transport.Operation(async scope =>
        {
            using var body = await ReadDetailAsync(kind, id, scope).ConfigureAwait(false);
            var detail = NextMoeEntity.Map(body.RootElement, kind);
            if (kind == CatalogEntityKind.Person)
            {
                using var names = await transport.GetAsync($"catalog/persons/{detail.Entity.Id}/credit-names",
                    Parameters(), scope).ConfigureAwait(false);
                RequireList(names.RootElement, 500);
                detail = detail with
                {
                    Related = [.. Rows(names.RootElement, "items").Where(n => CatalogIds.IsNextMoe(Text(n, "id")))
                        .Select(n => new CatalogEntityRef(CatalogEntityKind.CreditName, Text(n, "id"), Localized(n))
                        {
                            Names = NextMoeJson.Names(n)
                        })]
                };
            }
            scope.Checkpoint(OnlineAcceptanceStage.Mapped);
            return detail;
        }, cancellation);
    }

    public Task<CatalogEntityWorks> EntityWorksAsync(CatalogEntityKind kind, string id, string? cursor,
        CancellationToken cancellation)
    {
        if (!CatalogIds.IsNextMoe(id)) throw new OnlineException(OnlineFailure.InvalidRequest);
        var p = PageParameters(cursor);
        if (kind == CatalogEntityKind.Person)
            return Task.FromResult(new CatalogEntityWorks([], null));
        return transport.Operation(async scope =>
        {
            var path = kind switch
            {
                CatalogEntityKind.Character => "catalog/characters/" + id + "/appearances",
                CatalogEntityKind.CreditName => "catalog/credit-names/" + id + "/credits",
                CatalogEntityKind.Company or CatalogEntityKind.Tag or CatalogEntityKind.Engine or
                    CatalogEntityKind.Series => "catalog/works",
                _ => throw new OnlineException(OnlineFailure.InvalidRequest)
            };
            if (path == "catalog/works")
            {
                p[kind switch
                {
                    CatalogEntityKind.Company => "company_id",
                    CatalogEntityKind.Tag => "tag_id",
                    CatalogEntityKind.Engine => "engine_id",
                    _ => "series_id"
                }] = id;
                p["include"] = "titles,refs,covers";
            }
            using var body = await transport.GetAsync(path, p, scope).ConfigureAwait(false);
            var next = PageCursor(body.RootElement, 100);
            var works = Rows(body.RootElement, "items").Select(r => Text(r, "object") == "work"
                ? r
                : Field(r, "work")).Where(r => KunGalGalgameId(r) is not null)
                    .Select(r => NextMoeMetadata.Map(r, includeExplicit, Now)).DistinctBy(w => w.Id).ToImmutableArray();
            // Appearance and credit endpoints embed compact work summaries without covers.
            // Resolve display artwork in one bounded batch after the global Galgame filter;
            // never fetch each full detail or infer another work's cover from a similar name.
            var missing = works.Where(w => w.CoverUrl is null).Select(w => w.Id).ToImmutableArray();
            if (!missing.IsEmpty)
            {
                var covers = await ReadCoversAsync(missing, scope).ConfigureAwait(false);
                works = [.. works.Select(w => w.CoverUrl is null && covers.TryGetValue(w.Id, out var url)
                    ? w with { CoverUrl = url }
                    : w)];
            }
            scope.Checkpoint(OnlineAcceptanceStage.Mapped);
            return new CatalogEntityWorks(works, next);
        }, cancellation);
    }

    public Task<CatalogEntityPage> TraitCharactersAsync(string id, string? cursor, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!CatalogIds.IsNextMoe(id)) throw new OnlineException(OnlineFailure.InvalidRequest);
        var query = PageParameters(cursor);
        query["trait_id"] = id;
        query["include"] = "image,figure,work_count";
        return transport.Operation(async scope =>
        {
            using var body = await transport.GetAsync("catalog/characters", query, scope).ConfigureAwait(false);
            var next = PageCursor(body.RootElement);
            var characters = new List<CatalogEntityRef>();
            foreach (var row in Rows(body.RootElement, "items"))
            {
                if (Text(row, "object") != "character" || !CatalogIds.IsNextMoe(Text(row, "id")))
                    throw new OnlineException(OnlineFailure.InvalidResponse);
                var image = Field(row, "image");
                var imageUrl = !includeExplicit && Text(image, "sexual") == "explicit" ? null : Image(image);
                characters.Add(new CatalogEntityRef(CatalogEntityKind.Character, Text(row, "id"),
                    Localized(row), ImageUrl: imageUrl)
                {
                    Names = NextMoeJson.Names(row)
                });
            }
            scope.Checkpoint(OnlineAcceptanceStage.Mapped);
            return new CatalogEntityPage([.. characters.DistinctBy(c => c.Id)], next);
        }, cancellation);
    }

}
