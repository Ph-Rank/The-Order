namespace TheOrder.Application;

// A sync destination may be overridden independently of the metadata shown in
// Details. Only Resolve authorizes a site ID. Hints can only populate a review.
public static class CollectionIdentity
{
    internal static string? Manual(LibraryEntry entry, CollectionSite site) => site switch
    {
        CollectionSite.Vndb => entry.CollectionBindings?.Vndb,
        CollectionSite.Bangumi => entry.CollectionBindings?.Bangumi,
        CollectionSite.NextMoe => entry.CollectionBindings?.NextMoe,
        _ => null
    };

    public static string? Resolve(LibraryEntry entry, CollectionSite site)
    {
        if (Manual(entry, site) is { } id) return id;
        var work = MetadataMixing.BaseWork(entry);
        return site switch
        {
            CollectionSite.Vndb => SourceWorkId(entry, work, "vndb"),
            CollectionSite.Bangumi => SourceWorkId(entry, work, "bangumi"),
            // Never synchronize a composed layer's display ID.
            CollectionSite.NextMoe when CatalogIds.IsNextMoe(work?.Id) => work!.Id,
            _ => null
        };
    }

    public static string? NextMoe(LibraryEntry entry) => Resolve(entry, CollectionSite.NextMoe);

    // Evidence used only to surface conflicting IDs for a human. Resolve decides identity.
    internal static IEnumerable<string> CandidateWorkIds(LibraryEntry entry, CollectionSite site)
    {
        var source = site == CollectionSite.Bangumi ? "bangumi" : "vndb";
        var mix = entry.MetadataMix;
        var works = (mix?.Layers ?? []).Where(layer => layer.Source == source).Select(layer => layer.Work)
            .Prepend(MetadataMixing.BaseWork(entry));
        foreach (var work in works)
        {
            if (work is null) continue;
            if (work.Id.StartsWith(source + ":", StringComparison.Ordinal)
                && ReferenceId(source, work.Id[(source.Length + 1)..]) is { } direct && direct[0] != 'r')
                yield return direct;
            foreach (var reference in work.References)
            {
                if (!string.Equals(reference?.Source, source, StringComparison.OrdinalIgnoreCase)) continue;
                if (ReferenceId(source, reference!.Id) is { } id && id[0] != 'r') yield return id;
                if (reference.Url is { Length: > 0 } && ReferenceId(source, reference.Url, true) is { } link &&
                    link[0] != 'r')
                    yield return link;
            }
        }
    }

    private static string? SourceWorkId(LibraryEntry entry, WorkMetadata? work, string source)
    {
        var prefix = source + ":";
        string? id = null;
        if (work is not null)
        {
            var direct = work.Id.StartsWith(prefix, StringComparison.Ordinal);
            if ((direct || CatalogIds.IsNextMoe(work.Id)) && !TryReadSourceWorkId(work, source, out id))
                return null;
            if (direct && (id is null || work.Id != prefix + id)) return null;
        }

        if (entry.MetadataMix is { } mix && !mix.Layers.IsDefaultOrEmpty)
        {
            foreach (var layer in mix.Layers.Where(layer => layer.Source == source))
            {
                if (!TryReadSourceWorkId(layer.Work, source, out var layerId) || layerId is null
                    || layerId != layer.SourceId || layer.Work.Id != prefix + layerId
                    || id is not null && id != layerId)
                    return null;
                id = layerId;
            }
        }
        return id;
    }

    internal static bool TryReadSourceWorkId(WorkMetadata? work, string source, out string? workId)
    {
        workId = null;
        if (work is null || work.References.IsDefaultOrEmpty) return true;
        foreach (var reference in work.References)
        {
            if (!string.Equals(reference?.Source, source, StringComparison.OrdinalIgnoreCase)) continue;
            var candidate = ReferenceId(source, reference!.Id);
            if (candidate is null || !string.IsNullOrEmpty(reference.Url) &&
                ReferenceId(source, reference.Url, url: true) != candidate)
                return false;

            // NextMoe can list releases alongside the VNDB work. User lists are keyed by work ID.
            if (source == "vndb" && candidate[0] == 'r') continue;
            if (workId is not null && candidate != workId) return false;
            workId = candidate;
        }
        return true;
    }

    private static string? ReferenceId(string source, string value, bool url = false)
    {
        if (source == "bangumi")
            return BangumiRelationIdentityResolver.TryReferenceId(value, out var id) ? id : null;
        if (source != "vndb") return null;
        return !url && (CatalogIds.IsVndb(value) || CatalogIds.IsVndb(value, 'r')) ? value : VndbLinkId(value);
    }

    private static string? VndbLinkId(string value)
    {
        const string prefix = "https://vndb.org/";
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var id = value[prefix.Length..];
        if (id.EndsWith('/')) id = id[..^1];
        return CatalogIds.IsVndb(id) || CatalogIds.IsVndb(id, 'r') ? id : null;
    }
}
