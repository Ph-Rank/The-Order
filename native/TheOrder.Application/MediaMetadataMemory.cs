namespace TheOrder.Application;

// Provider values carry their own key. Hand-confirmed choices have a separate persistence contract.
public interface IMediaMetadataCache<T> where T : class
{
    Task<T?> ReadAsync(string key, CancellationToken cancellation);
    Task WriteAsync(T value, CancellationToken cancellation);
}

// Per-service ownership of memory, request generations and the atomic disk writer.
// MusicBrainz supplies a snapshot function to isolate its mutable arrays.
internal sealed class MediaMetadataMemory<T>(IMediaMetadataCache<T>? disk, Func<T, string> keyOf, Func<T, T> snapshot) where T : class
{
    private readonly object gate = new();
    public SemaphoreSlim Writer { get; } = new(1);
    private readonly Dictionary<string, long> latest = new(StringComparer.Ordinal);
    private long sequence;
    private readonly OrderedDictionary<string, T> values = new(StringComparer.Ordinal);
    private long revision;

    public void Commit(T value)
    {
        lock (gate) { Remember(value); revision++; }
    }
    public long Begin(string key) { lock (gate) return latest[key] = ++sequence; }
    public void End(string key, long version)
    {
        lock (gate) if (latest.GetValueOrDefault(key) == version) latest.Remove(key);
    }

    public async Task SaveIfCurrentAsync(long version, T value, CancellationToken cancellation, bool retainRejection = false)
    {
        var key = keyOf(value);
        await Writer.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            lock (gate) if (latest.GetValueOrDefault(key) != version) return;
            bool persisted = false;
            if (disk is not null)
                try { await disk.WriteAsync(snapshot(value), cancellation).ConfigureAwait(false); persisted = true; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            // MusicBrainz retires known-invalid releases even when its disposable disk cache
            // is unavailable. An acknowledged atomic write always becomes the in-memory state.
            if (!persisted && !retainRejection) cancellation.ThrowIfCancellationRequested();
            lock (gate)
                if (persisted || retainRejection || latest.GetValueOrDefault(key) == version) Commit(value);
        }
        finally { Writer.Release(); }
    }

    public async Task<T?> ReadAsync(string key, Func<T?, bool> valid, CancellationToken cancellation)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            long observedRevision;
            lock (gate)
            {
                if (values.TryGetValue(key, out var current))
                {
                    if (!valid(current)) return null;
                    Remember(current);
                    return snapshot(current);
                }
                observedRevision = revision;
            }

            if (disk is null) return null;
            T? value = null;
            try { value = await disk.ReadAsync(key, cancellation).ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }

            cancellation.ThrowIfCancellationRequested();
            lock (gate)
            {
                // A newer commit may already have been evicted while this read was pending.
                if (revision != observedRevision) continue;
                if (!valid(value)) return null;
                var owned = snapshot(value!);
                Remember(owned);
                return snapshot(owned);
            }
        }
    }

    private void Remember(T value)
    {
        string key = keyOf(value);
        values.Remove(key);
        values.Add(key, value);
        if (values.Count > 64) values.RemoveAt(0);
    }
}
