using static TheOrder.Application.CatalogPresentationEntry;

namespace TheOrder.Application;

public sealed partial class CatalogPresentationService
{
    private readonly RecentCache<string, string?> relatedCovers = new(2048);

    private async Task<CatalogPresentationEntry?> PrepareMediaAsync(CatalogPresentationEntry entry,
        CancellationToken token)
    {
        var id = entry.Work.Id;
        if (entry.MediaSchema == MediaSchemaVersion && entry.MediaPrepared && entry.CoverReady())
            lock (gate)
                if (memory.Peek(id) is { Warm: true } active && ReferenceEquals(active.Entry, entry))
                    return entry;
        var identity = await auth.CaptureAsync(token).ConfigureAwait(false);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, identity.Changed);
        var cancellation = request.Token;
        var coverEntry = await PrepareCoverAsync(entry, cancellation).ConfigureAwait(false);
        var work = coverEntry.Work;
        bool complete = coverEntry.CoverSchema == CoverSchemaVersion;
        if (entry.MediaSchema != MediaSchemaVersion && work.Presentation is { RelatedWorks.IsEmpty: false } display)
        {
            var missing = CatalogRelatedWorks.Visible(display).Where(w => w.ImageUrl is null && ValidId(w.Id))
                .Select(w => w.Id).Distinct().ToArray();
            if (missing.Length > 0)
            {
                var resolved = await ResolveCoversAsync(missing, cancellation).ConfigureAwait(false);
                complete &= resolved.Count == missing.Length;
                var rows = display.RelatedWorks.Select(row => row.ImageUrl is null &&
                    resolved.TryGetValue(row.Id, out var url) ? row with { ImageUrl = url } : row).ToImmutableArray();
                work = work with { Presentation = display with { RelatedWorks = rows } };
            }
        }

        // The schema tracks resolved metadata. A missing image still needs warming,
        // but must not cause another related-works request.
        var updated = coverEntry with
        {
            Current = ReferenceEquals(work, coverEntry.Work) ? coverEntry.Current : CachedCatalogWork.From(work),
            MediaSchema = complete ? MediaSchemaVersion : 0
        };
        complete &= await WarmImagesAsync(work, entry.Banner, cancellation).ConfigureAwait(false);
        updated = updated with { MediaPrepared = complete };
        var committed = await CommitPreparationAsync(identity, entry, updated, cancellation).ConfigureAwait(false);
        if (committed is not null) Prepared?.Invoke(id);
        return committed;
    }

    // Key present with null means the catalog knows there is no cover.
    // Omitted rows and failed requests stay absent and will be retried.
    private async Task<Dictionary<string, string?>> ResolveCoversAsync(string[] ids, CancellationToken token)
    {
        var resolved = new Dictionary<string, string?>();
        foreach (var id in ids)
        {
            if (relatedCovers.TryPeek(id, out var url))
            {
                resolved[id] = url;
                continue;
            }
            var known = Cached(id);
            if (known is not null)
            {
                if (known.ValidFor(id)) resolved[id] = known.Work.CoverUrl;
            }
            else if (await ReadStoredAsync(id, token).ConfigureAwait(false) is { } saved)
                resolved[id] = saved.Work.CoverUrl;
        }

        var needed = ids.Where(id => !resolved.ContainsKey(id)).ToImmutableArray();
        if (!needed.IsEmpty)
        {
            try
            {
                if (catalog is ICatalogCoverSource covers)
                {
                    var batch = await covers.CoversAsync(needed, token).ConfigureAwait(false);
                    lock (gate) catalogLoads++;
                    foreach (var id in needed)
                        if (batch.TryGetValue(id, out var url)) resolved[id] = url;
                }
                else
                {
                    foreach (var id in needed)
                    {
                        var detail = await catalog.DetailsAsync(id, false, token).ConfigureAwait(false);
                        lock (gate) catalogLoads++;
                        if (detail.Id == id) resolved[id] = detail.CoverUrl;
                    }
                }
            }
            catch (OnlineException) { /* Keep the rows that did arrive. */ }
        }

        // Only the serialized analysis worker reads or writes this cache.
        foreach (var (id, url) in resolved) relatedCovers.Put(id, url);
        return resolved;
    }

    private async Task<bool> WarmImagesAsync(WorkMetadata work, BannerChoice? banner, CancellationToken cancellation)
    {
        bool complete = true;
        // Cache the images that these game pages actually display, not every unselected CG.
        var urls = new List<(string? Url, int Edge)> { (work.CoverUrl, 512) };
        // Unchosen cover variants are fetched when the picker opens, not during every import.
        foreach (var character in (work.Presentation?.Characters ?? []).Take(100))
            urls.Add((character.Entity.ImageUrl, 256));
        if (work.Presentation is null)
            foreach (var character in work.Characters.Take(100)) urls.Add((character.ImageUrl, 256));
        foreach (var related in CatalogRelatedWorks.Visible(work.Presentation))
            urls.Add((related.ImageUrl, 320));
        if (banner is not null) urls.Add((banner.Url, ArtworkSizing.MaximumEdge));
        foreach (var (url, edge) in urls.Where(u => u.Url is { Length: > 0 }).DistinctBy(u => u.Url))
        {
            cancellation.ThrowIfCancellationRequested();
            var key = ImageAddress.Remote(url, work.FetchedAt);
            if (key is null)
            {
                complete = false;
                continue;
            }
            var result = await images.LoadAsync(key, edge, cancellation).ConfigureAwait(false);
            if (result.Pixels is null || originals is not null &&
                !await originals.EnsureCachedAsync(key, cancellation).ConfigureAwait(false))
                complete = false;
        }
        return complete;
    }
}
