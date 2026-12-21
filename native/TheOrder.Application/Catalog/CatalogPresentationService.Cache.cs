using System.Text.Json;
using static TheOrder.Application.CatalogPresentationEntry;

namespace TheOrder.Application;

public sealed partial class CatalogPresentationService
{
    // A disk receipt does not prove that its image files are still available this run.
    // Evict the verification state together with the facts it describes.
    private sealed class Resident(CatalogPresentationEntry entry, bool fromDisk)
    {
        // Never measure a large payload while holding the account or cache lock.
        public int Size { get; } = JsonSize.Bytes(entry);
        public CatalogPresentationEntry Entry => entry;
        public bool Warm => !fromDisk && entry.MediaPrepared;
        public bool Enrich = fromDisk && entry.NeedsDisplayRefresh();
    }

    // A disk read can outlive an entire turn of the LRU. Only live reads need
    // to retain the replacement while they are waiting for the old bytes.
    private sealed class PendingRead(string id)
    {
        public string Id => id;
        public CatalogPresentationEntry? Replacement;
    }

    private readonly List<PendingRead> reading = [];
    private readonly RecentCache<string, Resident> memory = new(MemoryItems, MemoryBytes);

    public WorkMetadata? PreparedWork(string id)
    {
        lock (gate) return memory.Peek(id)?.Entry.Work;
    }

    private CatalogPresentationEntry? Cached(string id)
    {
        lock (gate) return GetLocked(id);
    }

    private CatalogPresentationEntry? GetLocked(string id)
    {
        if (memory.Get(id) is not { } value) return null;
        cacheHits++;
        return value.Entry;
    }

    private void RememberLocked(Resident value)
    {
        var id = value.Entry.Work.Id;
        foreach (var read in reading)
            if (read.Id == id) read.Replacement = value.Entry;

        if (value.Size <= MaximumEntryBytes) memory.Put(id, value, value.Size);
        else memory.Remove(id);
    }

    private bool Publish(OnlineAuthSnapshot identity, CatalogPresentationEntry entry,
        CancellationToken token, CatalogPresentationEntry? expected = null)
    {
        var value = new Resident(entry, fromDisk: false);
        return auth.Accept(identity, () =>
        {
            token.ThrowIfCancellationRequested();
            lock (gate)
            {
                if (expected is not null && !ReferenceEquals(memory.Peek(entry.Work.Id)?.Entry, expected))
                    return false;
                RememberLocked(value);
                return true;
            }
        });
    }

    private async Task<CatalogPresentationEntry?> ReadStoredAsync(string id, CancellationToken token)
    {
        CatalogPresentationEntry? saved;
        try
        {
            saved = await disk.ReadAsync(id, token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or
            DataIsolationException)
        {
            // Public display data is disposable. Leave unreadable files to the store's recovery policy.
            saved = null;
        }
        token.ThrowIfCancellationRequested();
        return saved is not null && saved.ValidFor(id) ? saved : null;
    }

    private static CatalogPresentationEntry Rebind(CatalogPresentationEntry entry)
    {
        if (entry.Banner is not { } banner) return entry;
        var source = banner.SourceWorkId == entry.Work.Id ? entry.Work : entry.ReferenceWork!;
        var key = ImageAddress.Remote(banner.Url, source.FetchedAt);
        return key is null ? entry with { Banner = null, Prepared = false } : entry with
        {
            Banner = banner with { Key = key }
        };
    }

    private async Task<CatalogPresentationEntry?> ReadCachedAsync(string id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        PendingRead read;
        lock (gate)
        {
            if (GetLocked(id) is { } cached) return cached;
            reading.Add(read = new(id));
        }
        // Disk hits must not queue behind an unrelated cold network request.
        try
        {
            var saved = await ReadStoredAsync(id, token).ConfigureAwait(false);
            var value = saved is null ? null : new Resident(Rebind(saved), fromDisk: true);
            lock (gate)
            {
                if (read.Replacement is { } latest) return latest;
                if (value is null) return null;
                RememberLocked(value);
                return value.Entry;
            }
        }
        finally
        {
            lock (gate) reading.Remove(read);
        }
    }

    private async Task<bool> SaveAsync(CatalogPresentationEntry entry, CancellationToken cancellation)
    {
        try
        {
            return await disk.WriteAsync(entry, cancellation).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DataIsolationException)
        {
            return false;
        }
    }

    // The live instance is the generation. Equal display facts do not mean that
    // an explicit refresh can reuse an old analysis. Eviction also invalidates it.
    private async Task<CatalogPresentationEntry?> CommitPreparationAsync(OnlineAuthSnapshot identity,
        CatalogPresentationEntry expected,
        CatalogPresentationEntry updated, CancellationToken cancellation)
    {
        using var operation = await SemaphoreLease.EnterAsync(operations, cancellation).ConfigureAwait(false);
        if (!ReferenceEquals(updated.Current, expected.Current) ||
            !ReferenceEquals(updated.Reference, expected.Reference))
            updated = updated with { Signature = ComputeSignature(updated.Current, updated.Reference) };
        if (!Publish(identity, updated, cancellation, expected)) return null;
        if (!await SaveAsync(updated, cancellation).ConfigureAwait(false) && updated.MediaPrepared)
        {
            // Do not promise offline availability if the optional store declined the write.
            updated = updated with { MediaPrepared = false };
            var value = new Resident(updated, fromDisk: false);
            lock (gate) RememberLocked(value);
        }
        return updated;
    }
}
