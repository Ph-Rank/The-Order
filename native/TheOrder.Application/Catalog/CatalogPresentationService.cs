using static TheOrder.Application.CatalogPresentationEntry;

namespace TheOrder.Application;

// One bounded background worker shared by import, existing-library warming and catalog browsing.
// GetAsync NEVER screens pictures: opening a cover renders cached/local facts immediately.
// First screening belongs to PrepareAsync (import) or Queue (existing/online works).
public sealed partial class CatalogPresentationService(IOnlineCatalog catalog, IImagePipeline images,
    IRemoteArtworkPreparation? originals,
    ICatalogPresentationCache disk, Func<IArtworkTextDetector> detectorFactory, OnlineAuthContext auth,
    IPublicArtworkSource? artwork = null) : IAsyncDisposable
{
    private const int MemoryItems = 128, MemoryBytes = 16 * 1024 * 1024, MaximumQueue = 2000;
    private readonly object gate = new();

    private readonly Queue<string> waiting = [];
    private readonly HashSet<string> queued = [];
    private readonly SemaphoreSlim operations = new(1), analysis = new(1);
    private readonly CancellationTokenSource lifetime = new();
    private Task? worker;
    private bool disposed;
    private long cacheHits, catalogLoads, analyses, prepared, failed;
    public event Action<string>? Prepared;

    public CatalogPreparationMetrics Metrics
    {
        get
        {
            lock (gate) return new(cacheHits, catalogLoads, analyses, prepared, failed, queued.Count);
        }
    }

    public async Task<CatalogPresentationEntry> GetAsync(string id, bool refresh = false,
        CancellationToken cancellation = default)
    {
        if (!ValidId(id)) throw new InvalidDataException("Invalid public work identifier");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        var token = stop.Token;
        token.ThrowIfCancellationRequested();
        if (!refresh && await ReadCachedAsync(id, token).ConfigureAwait(false) is { } cached)
            return cached;
        var prior = refresh ? Cached(id) : null;
        using var operationsLease = await SemaphoreLease.EnterAsync(operations, token).ConfigureAwait(false);
        if (!refresh && Cached(id) is { } again) return again;
        var identity = await auth.CaptureAsync(token).ConfigureAwait(false);
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, identity.Changed);
        var work = await catalog.DetailsAsync(id, refresh, request.Token).ConfigureAwait(false);
        lock (gate) catalogLoads++;
        // A version fallback is fetched by the preparation worker only if own CGs fail.
        var current = CachedCatalogWork.From(work);
        var entry = new CatalogPresentationEntry(CurrentAlgorithm, current, null,
            ComputeSignature(current, null), null, false)
        { CatalogCoverKnown = true, CatalogCover = CoverAesthetics.CatalogDefault(work) };
        // Enrich old display caches once in the existing import/warming worker.
        // The CG algorithm is unchanged: reuse its already screened picture when
        // the new public metadata still contains that same source/version/URL.
        if (prior is { Prepared: true } && prior.NeedsDisplayRefresh() &&
            work.Presentation?.LanguageSchema == CatalogLanguage.DisplaySchema)
        {
            var upgraded = entry with
            {
                Banner = prior.Banner,
                Prepared = true,
                ArtworkSchema = prior.ArtworkSchema,
                BannerSchema = prior.BannerSchema,
                BannerAssessments = prior.BannerAssessments
            };
            if (upgraded.ValidFor(id)) entry = upgraded;
        }
        Publish(identity, entry, token);
        await SaveAsync(entry, token).ConfigureAwait(false);
        return entry;
    }

    public async Task<bool> PrepareAsync(string id, CancellationToken cancellation = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        var token = stop.Token;
        using var analysisLease = await SemaphoreLease.EnterAsync(analysis, token).ConfigureAwait(false);
        var entry = await GetAsync(id, cancellation: token).ConfigureAwait(false);
        if (TakeDisplayRefresh(entry))
        {
            // One background attempt per resident disk entry. A network failure does not
            // discard an already screened CG or break offline reopening.
            try
            {
                entry = await GetAsync(id, refresh: true, cancellation: token).ConfigureAwait(false);
            }
            catch (OnlineException) { /* Keep the verified CG; cached media can still be warmed offline. */ }
        }
        // A failed reference request must be retryable, and may not silently change version identity.
        if (entry.ArtworkSchema != ArtworkSchemaVersion)
            entry = await SupplementAsync(entry, token).ConfigureAwait(false);
        if (entry is null) return false;
        entry = await PrepareMediaAsync(entry, token).ConfigureAwait(false);
        if (entry is null) return false;
        return await PrepareBannerAsync(entry, token).ConfigureAwait(false);
    }

    private bool TakeDisplayRefresh(CatalogPresentationEntry entry)
    {
        lock (gate)
        {
            var resident = memory.Peek(entry.Work.Id);
            if (resident is not { Enrich: true } || !ReferenceEquals(resident.Entry, entry)) return false;
            resident.Enrich = false;
            return true;
        }
    }

    public void Queue(IEnumerable<string> ids, bool priority = false)
    {
        lock (gate)
            if (disposed) return;

        // Library projections can be lazy. Enumerate them outside the reader lock.
        var ordered = ids.Where(ValidId).Distinct(StringComparer.Ordinal).Take(MaximumQueue).ToArray();
        lock (gate)
        {
            if (disposed) return;
            foreach (var id in ordered)
            {
                if (queued.Count >= MaximumQueue) break;
                if (queued.Add(id)) waiting.Enqueue(id);
            }

            // Promote requests in their original queue order. The active id remains in queued.
            if (priority && waiting.Count > 1)
            {
                var requested = ordered.ToHashSet(StringComparer.Ordinal);
                var pending = waiting.ToArray();
                waiting.Clear();
                foreach (var id in pending)
                    if (requested.Contains(id)) waiting.Enqueue(id);
                foreach (var id in pending)
                    if (!requested.Contains(id)) waiting.Enqueue(id);
            }
            if (waiting.Count > 0) worker ??= Task.Run(DrainAsync);
        }
    }

    private async Task DrainAsync()
    {
        while (true)
        {
            string id;
            lock (gate)
            {
                if (disposed || !waiting.TryDequeue(out id!))
                {
                    worker = null;
                    return;
                }
            }
            try
            {
                await PrepareAsync(id, lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (lifetime.IsCancellationRequested) return;
            }
            catch (Exception)
            {
                // A failed warm-up is retryable and must not strand the remaining queue.
                lock (gate) failed++;
            }
            finally
            {
                lock (gate) queued.Remove(id);
            }
        }
    }

    public Task WhenIdleAsync()
    {
        lock (gate) return worker ?? Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        Task work;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            waiting.Clear();
            queued.Clear();
            work = worker ?? Task.CompletedTask;
        }
        lifetime.Cancel();
        try
        {
            await work.ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        await analysis.WaitAsync().ConfigureAwait(false);
        analysis.Release();
        await operations.WaitAsync().ConfigureAwait(false);
        operations.Release();
    }
}
