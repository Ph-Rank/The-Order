using static TheOrder.Application.CatalogPresentationEntry;

namespace TheOrder.Application;

public sealed record CoverRecommendation(string? Url, string? Signature, bool Ready);

public interface ICoverRecommendationSource
{
    Task<CoverRecommendation> RecommendationAsync(string workId, CancellationToken cancellation);
}

// Reads a saved display decision only: no catalog request, image load or preparation.
// Missing means no usable saved decision. A present null intentionally clears the cover.
public interface ICachedCoverRecommendationSource
{
    Task<Dictionary<string, ImageAddress?>> ReadCoversAsync(IReadOnlyCollection<string> ids,
        CancellationToken cancellation);
}

public sealed partial class CatalogPresentationService : ICoverRecommendationSource, ICachedCoverRecommendationSource
{
    public async Task<Dictionary<string, ImageAddress?>> ReadCoversAsync(
        IReadOnlyCollection<string> ids, CancellationToken cancellation)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        var token = stop.Token;
        token.ThrowIfCancellationRequested();
        if (!ids.Any(ValidId)) return [];
        HashSet<string>? stored = null;
        if (ids.Count > 1)
            try
            {
                stored = await disk.FindStoredAsync(ids, token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or DataIsolationException) { }
        var found = new Dictionary<string, ImageAddress?>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            token.ThrowIfCancellationRequested();
            if (!ValidId(id)) continue;
            // A directory miss can still have an in-process result after an optional disk write failed.
            var entry = stored is not null && !stored.Contains(id)
                ? Cached(id)
                : await ReadCachedAsync(id, token).ConfigureAwait(false);
            if (entry is null || !entry.CoverReady()) continue;
            var work = entry.Work;
            var address = ImageAddress.Remote(work.CoverUrl, work.FetchedAt);
            if (work.CoverUrl is null || address is not null) found[id] = address;
        }
        token.ThrowIfCancellationRequested();
        return found;
    }

    public async Task<CoverRecommendation> RecommendationAsync(string workId, CancellationToken cancellation)
    {
        var entry = await GetAsync(workId, cancellation: cancellation).ConfigureAwait(false);
        bool ready = entry.CoverReady();
        if (!ready) Queue([workId], priority: true);
        return ready ? new(entry.Work.CoverUrl, entry.CoverDecision!.InputSignature, true) : new(null, null, false);
    }

    private async Task<CatalogPresentationEntry> PrepareCoverAsync(CatalogPresentationEntry entry,
        CancellationToken cancellation)
    {
        var work = entry.Work;
        if (!entry.CatalogCoverKnown)
        {
            try
            {
                var fresh = await catalog.DetailsAsync(work.Id, false, cancellation).ConfigureAwait(false);
                lock (gate) catalogLoads++;
                if (fresh.Id != work.Id) throw new OnlineException(OnlineFailure.InvalidResponse);
                entry = entry with { CatalogCover = CoverAesthetics.CatalogDefault(fresh), CatalogCoverKnown = true };
            }
            catch (OnlineException)
            {
                // v21's verified result can remain while the primary is offline.
                // An unclassified legacy scan must never become an aesthetic candidate.
                var fallback = CoverAesthetics.Candidates(work, null);
                work = work with
                {
                    CoverUrl = fallback.Any(c => c.Cover.Url == work.CoverUrl)
                        ? work.CoverUrl
                        : fallback.FirstOrDefault()?.Cover.Url
                };
                var incomplete = CachedCatalogWork.From(work);
                return entry with { Current = incomplete, CoverSchema = 0 };
            }
        }
        var candidates = CoverAesthetics.Candidates(work, entry.CatalogCover);
        var input = CoverAesthetics.Signature(candidates);
        if (entry.CoverReady()) return entry;

        var rows = ImmutableArray.CreateBuilder<CoverAssessment>();
        bool complete = true;
        foreach (var candidate in candidates)
        {
            cancellation.ThrowIfCancellationRequested();
            var key = ImageAddress.Remote(candidate.Cover.Url, work.FetchedAt);
            if (key is null)
            {
                complete = false;
                continue;
            }
            var result = await images.LoadAsync(key, CoverAesthetics.AnalysisEdge, cancellation).ConfigureAwait(false);
            if (result.Pixels is not { } pixels)
            {
                complete = false;
                continue;
            }
            rows.Add(CoverAesthetics.Assess(candidate, pixels));
        }
        var assessments = rows.ToImmutable();
        var selected = CoverAesthetics.Choose(assessments, work.CoverUrl)?.Candidate.Cover.Url;
        // If no image could be read, keep a validated candidate rather than
        // destroying a useful offline cover. The incomplete result is retryable.
        selected ??= candidates.FirstOrDefault(c => c.Cover.Url == work.CoverUrl)?.Cover.Url ??
            candidates.FirstOrDefault()?.Cover.Url;
        work = work with { CoverUrl = selected };
        var current = CachedCatalogWork.From(work);
        return entry with
        {
            Current = current,
            CoverSchema = complete ? CoverSchemaVersion : 0,
            CoverDecision = new(CoverAesthetics.Algorithm, input, assessments, selected, complete)
        };
    }
}
