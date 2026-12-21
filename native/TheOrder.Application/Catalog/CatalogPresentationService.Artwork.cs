using static TheOrder.Application.CatalogPresentationEntry;

namespace TheOrder.Application;

public sealed partial class CatalogPresentationService
{
    private async Task<CatalogPresentationEntry?> SupplementAsync(CatalogPresentationEntry entry,
        CancellationToken cancellation)
    {
        var identity = await auth.CaptureAsync(cancellation).ConfigureAwait(false);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellation, identity.Changed);
        var extra = artwork is null
            ? new ArtworkSupplement([], true)
            : await artwork.ReadAsync(entry.Work, request.Token).ConfigureAwait(false);
        // Offline/public-provider failures preserve already screened media. A failed request
        // remains retryable and cannot masquerade as a successfully empty image catalogue.
        if (!extra.Complete && extra.Art.IsDefaultOrEmpty && extra.Covers.IsDefaultOrEmpty)
            return entry;
        var current = CachedCatalogWork.From(MergeArtwork(entry.Work, extra, entry.Banner?.SourceWorkId == entry.Work.Id
            ? entry.Banner.Url
            : null));
        var retainedBanner = entry.Banner is { } prior && (prior.SourceWorkId != entry.Work.Id ||
            BannerSelection.Eligible(current.Metadata).Any(a => a.Url == prior.Url))
            ? entry.Banner
            : null;
        var updated = entry with
        {
            Current = current,
            Banner = retainedBanner,
            ArtworkSchema = extra.Complete ? ArtworkSchemaVersion : 0,
            Prepared = false,
            MediaPrepared = false
        };
        return await CommitPreparationAsync(identity, entry, updated, request.Token).ConfigureAwait(false);
    }

    private static WorkMetadata MergeArtwork(WorkMetadata work, ArtworkSupplement extra, string? retainedUrl = null)
    {
        var covers = (work.Covers ?? []).Concat(extra.Covers.IsDefault ? [] : extra.Covers)
            .DistinctBy(c => c.Url).Take(500).ToImmutableArray();
        // At most 64 scene candidates. Keep own artwork and a bounded set from this exact VNDB ID.
        var original = work.Presentation?.Art ?? [];
        var added = extra.Art.IsDefault
            ? []
            : extra.Art.OrderByDescending(a => a.Kind == "vndb-curated").Take(24).ToImmutableArray();
        var own = original.Where(a => !a.Kind.StartsWith("vndb-", StringComparison.Ordinal) ||
            a.Kind == ArtworkSources.VndbPromoKind && a.Url == retainedUrl).Take(64).ToArray();
        var budget = 64 - added.Length;
        var selected = own.Length <= budget
            ? own
            : Enumerable.Range(0, budget).Select(i => own[(int)Math.Round(i * (own.Length - 1d) / (budget - 1))])
                .ToArray();
        if (retainedUrl is not null && selected.Length > 0 && !selected.Any(a => a.Url == retainedUrl) &&
            own.FirstOrDefault(a => a.Url == retainedUrl) is { } screened)
            selected[^1] = screened;
        var art = selected.Concat(added).DistinctBy(a => a.Url).ToImmutableArray();
        var presentation = work.Presentation is { } p ? p with { Art = art } : null;
        return work with
        {
            Covers = covers,
            CoverUrl = CoverQuality.Select(covers, work.CoverUrl),
            Presentation = presentation
        };
    }

    // Prefer this work's own scenes. An eligible promo can fill an empty result.
    // A different edition is always the last resort and must be the declared reference.
    private async Task<bool> PrepareBannerAsync(CatalogPresentationEntry entry, CancellationToken token)
    {
        var expected = entry;
        bool screened = entry.Prepared && entry.BannerSchema == BannerSchemaVersion;
        if (screened && !entry.NeedsVndbPromo()) return entry.MediaPrepared;
        var identity = await auth.CaptureAsync(token).ConfigureAwait(false);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, identity.Changed);
        await using var detector = detectorFactory();
        lock (gate) analyses++;
        var result = screened
            ? new BannerSelection.Outcome(null, true) { Assessments = entry.BannerAssessments }
            : await BannerSelection.AnalyzeAsync(entry.Work, null, images, request.Token,
                detector).ConfigureAwait(false);

        if (result.Choice is null && entry.NeedsVndbPromo())
            (entry, result) = await TryPromoAsync(entry, result, detector, request.Token).ConfigureAwait(false);

        var relation = CatalogReferences.Preferred(entry.Work);
        if (result.Choice is null && !screened && relation is not null)
        {
            if (entry.Reference is null)
            {
                var related = await ReadReferenceAsync(relation.Id, request.Token).ConfigureAwait(false);
                if (related is not null) entry = entry with { Reference = related };
            }
            if (entry.ReferenceWork is { } referenceWork)
                result = await BannerSelection.ContinueWithReferenceAsync(entry.Work, result,
                    referenceWork, images, request.Token, detector).ConfigureAwait(false);
        }

        // Incomplete analysis may keep a previously screened picture but remains retryable.
        bool complete = result.Choice is not null ||
            result.Complete && (relation is null || entry.Reference is not null);
        var updated = entry with
        {
            Banner = result.Choice ?? (result.Complete ? null : entry.Banner),
            BannerSchema = complete ? BannerSchemaVersion : 0,
            BannerAssessments = result.Assessments,
            Prepared = complete && entry.ArtworkSchema == ArtworkSchemaVersion
        };
        if (result.Choice is { } choice)
            updated = await PrimeBannerAsync(updated, choice, request.Token).ConfigureAwait(false);

        var committed = await CommitPreparationAsync(identity, expected, updated, request.Token).ConfigureAwait(false);
        if (committed is null) return false;
        lock (gate)
        {
            if (committed.Prepared) prepared++;
            else failed++;
        }
        Prepared?.Invoke(committed.Work.Id);
        return committed.Prepared && committed.MediaPrepared && !committed.NeedsVndbPromo();
    }

    private async Task<(CatalogPresentationEntry Entry, BannerSelection.Outcome Result)> TryPromoAsync(
        CatalogPresentationEntry entry, BannerSelection.Outcome result, IArtworkTextDetector detector,
        CancellationToken token)
    {
        var display = entry.Work.Presentation!;
        var extra = artwork is null
            ? new ArtworkSupplement([], true)
            : await artwork.ReadPromoAsync(entry.Work, token).ConfigureAwait(false);
        if (extra.Art.IsDefaultOrEmpty)
            return (entry with { VndbPromoChecked = extra.Complete }, result);

        var promoWork = entry.Work with
        {
            BannerUrl = null,
            Covers = [],
            Presentation = display with { Art = extra.Art }
        };
        var promo = await BannerSelection.AnalyzeAsync(promoWork, null, images, token, detector).ConfigureAwait(false);
        entry = entry with { VndbPromoChecked = extra.Complete && (promo.Complete || promo.Choice is not null) };
        if (promo.Choice is { } chosen)
        {
            var art = extra.Art.First(a => a.Url == chosen.Url);
            var kept = display with { Art = [art, .. display.Art.Where(a => a.Url != art.Url).Take(63)] };
            entry = entry with { Current = CachedCatalogWork.From(entry.Work with { Presentation = kept }) };
        }
        return (entry, result with
        {
            Choice = promo.Choice,
            Assessments = [.. result.Assessments.Where(a => a.Kind != ArtworkSources.VndbPromoKind),
                .. promo.Assessments]
        });
    }

    private async Task<CachedCatalogWork?> ReadReferenceAsync(string id, CancellationToken token)
    {
        try
        {
            var reference = await catalog.DetailsAsync(id, false, token).ConfigureAwait(false);
            lock (gate) catalogLoads++;
            if (reference.Id != id) return null;
            if (artwork is not null)
                reference = MergeArtwork(reference, await artwork.ReadAsync(reference, token).ConfigureAwait(false));
            return CachedCatalogWork.From(reference);
        }
        catch (OnlineException)
        {
            return null;
        }
    }

    private async Task<CatalogPresentationEntry> PrimeBannerAsync(CatalogPresentationEntry updated,
        BannerChoice choice, CancellationToken token)
    {
        // Prime the displayed size too, so the first click does not need another download.
        var full = await images.LoadAsync(choice.Key, ArtworkSizing.MaximumEdge, token).ConfigureAwait(false);
        if (full.Pixels is { } pixels)
            updated = updated with { Banner = choice with { Width = pixels.Width, Height = pixels.Height } };
        else
            updated = updated with { Prepared = false };
        if (originals is not null && !await originals.EnsureCachedAsync(choice.Key, token).ConfigureAwait(false))
            updated = updated with { MediaPrepared = false };
        return updated;
    }
}
