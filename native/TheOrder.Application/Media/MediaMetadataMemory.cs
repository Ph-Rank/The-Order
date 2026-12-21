namespace TheOrder.Application;

// Provider-specific exceptions delimit which source failed. One rule determines whether
// a refresh failure can fall back to previously accepted metadata across these sources.
public enum MetadataFailure
{
    Offline,
    Timeout,
    RateLimited,
    Server,
    Unavailable,
    InvalidResponse,
    ResponseTooLarge,
    Unauthorized
}

public abstract class MetadataException(MetadataFailure failure, string message) : Exception(message)
{
    public MetadataFailure Failure { get; } = failure;
    public bool Transient => Failure is MetadataFailure.Offline or MetadataFailure.Timeout or
        MetadataFailure.RateLimited or MetadataFailure.Server;

    // The result itself is missing or unusable. Authorization failures concern
    // access to a source and are handled separately by that source.
    public bool InvalidatesContent => Failure is MetadataFailure.Unavailable
        or MetadataFailure.InvalidResponse or MetadataFailure.ResponseTooLarge;
}

// Provider values carry their own key. Hand-confirmed choices have a separate persistence contract.
public interface IMediaMetadataCache<T> where T : class
{
    Task<T?> ReadAsync(string key, CancellationToken cancellation);

    Task WriteAsync(T value, CancellationToken cancellation);
}

// A forced refresh outranks a concurrent passive read. Retire the claim at the
// end of the request, not at eviction: a replaced request never gets it back.
// Lock this set when also publishing an in-memory result.
internal sealed class MetadataRequests
{
    private readonly Dictionary<string, Request> latest = new(StringComparer.Ordinal);

    public Request Claim(string key, bool refresh)
    {
        var request = new Request(this, key, refresh);
        lock (this)
            if (refresh || latest.GetValueOrDefault(key) is not { Refresh: true })
                latest[key] = request;
        return request;
    }

    public sealed class Request(MetadataRequests owner, string key, bool refresh) : IDisposable
    {
        public bool Refresh => refresh;

        public bool Current { get { lock (owner) return owner.latest.GetValueOrDefault(key) == this; } }

        public void Dispose()
        {
            lock (owner)
                if (Current) owner.latest.Remove(key);
        }
    }
}

// Only public metadata participates. The three records retain their original
// serialized members. A confirmed association has no expiry or eviction here.
internal interface IMetadataEntry
{
    string Key { get; }
    DateTimeOffset CachedAtUtc { get; }
    bool Rejected { get; }
    bool Incomplete => false;

    bool Usable(DateTimeOffset now, TimeSpan maximumAge) =>
        !Rejected && CachedAtUtc - now <= TimeSpan.FromMinutes(5) && now - CachedAtUtc <= maximumAge;
}

// Per-service ownership of memory, request generations and the atomic disk writer.
// Entries are deeply immutable. Validate untrusted data on admission, then only recheck age on hits.
internal sealed class MediaMetadataMemory<T, TError>(
    IMediaMetadataCache<T>? disk, Func<DateTimeOffset>? clock, TimeSpan maximumAge,
    Func<T, bool> validate, Func<string, DateTimeOffset, T> rejection,
    Func<TError> invalid, Func<TError, string> offline)
    where T : class, IMetadataEntry where TError : MetadataException
{
    private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;
    private readonly MetadataRequests requests = new();
    private readonly SemaphoreSlim writer = new(1);
    private readonly RecentCache<string, T> values = new(64);
    private long revision;

    public async Task WriteProofAsync(T value, CancellationToken cancellation)
    {
        using var lease = await SemaphoreLease.EnterAsync(writer, cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        if (!validate(value)) throw new InvalidDataException("自动关联凭据无效。");
        if (disk is not null) await disk.WriteAsync(value, cancellation).ConfigureAwait(false);
        // A completed atomic replacement is committed even if cancellation arrived late.
        Commit(value);
    }

    private void Commit(T value)
    {
        lock (requests)
        {
            values.Put(value.Key, value);
            revision++;
        }
    }

    public async Task<(T Value, bool Cached, bool Stale, string? Warning)> LoadAsync(string key, bool refresh,
        TimeSpan fresh, Func<CancellationToken, Task<T>> fetch, CancellationToken cancellation,
        bool preservePreviousOnFailure = false)
    {
        cancellation.ThrowIfCancellationRequested();
        using var request = requests.Claim(key, refresh);
        var prior = await ReadAsync(key, cancellation).ConfigureAwait(false);
        if ((!refresh || !request.Current) && prior is { Incomplete: false } && Now - prior.CachedAtUtc < fresh)
            return (prior, true, false, null);

        try
        {
            var value = await fetch(cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            if (value.Key != key || !value.Usable(Now, maximumAge) || !validate(value)) throw invalid();
            // Save owns the cancellation boundary. An atomic replacement may already have committed.
            await SaveIfCurrentAsync(request, value, cancellation).ConfigureAwait(false);
            return (value, false, false, null);
        }
        catch (TError error)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!error.Transient && !preservePreviousOnFailure)
            {
                await SaveIfCurrentAsync(request, rejection(key, Now), cancellation).ConfigureAwait(false);
                throw;
            }
            // A different refresh may have replaced or retired this release while we were offline.
            if (!request.Current) prior = await ReadAsync(key, cancellation).ConfigureAwait(false);
            var now = Now;
            if (prior is null || !prior.Usable(now, maximumAge)) throw;
            return (prior, true, prior.Incomplete || now - prior.CachedAtUtc >= fresh, offline(error));
        }
    }

    private async Task SaveIfCurrentAsync(MetadataRequests.Request request, T value, CancellationToken cancellation)
    {
        using var writerLease = await SemaphoreLease.EnterAsync(writer, cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        if (!request.Current) return;
        bool persisted = false;
        if (disk is not null)
            try
            {
                await disk.WriteAsync(value, cancellation).ConfigureAwait(false);
                persisted = true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        // Retire known-invalid metadata even when the disposable disk cache
        // is unavailable. An acknowledged atomic write always becomes the in-memory state.
        if (!persisted && !value.Rejected) cancellation.ThrowIfCancellationRequested();
        lock (requests)
            if (persisted || value.Rejected || request.Current) Commit(value);
    }

    private async Task<T?> ReadAsync(string key, CancellationToken cancellation)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            long observedRevision;
            lock (requests)
            {
                if (values.Get(key) is { } current) return current.Usable(Now, maximumAge) ? current : null;
                observedRevision = revision;
            }

            if (disk is null) return null;
            T? value = null;
            try
            {
                value = await disk.ReadAsync(key, cancellation).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }

            cancellation.ThrowIfCancellationRequested();
            var accepted = value is not null && value.Key == key && validate(value);
            lock (requests)
            {
                // A newer commit may already have been evicted while this read was pending.
                if (revision != observedRevision) continue;
                if (!accepted || !value!.Usable(Now, maximumAge)) return null;
                values.Put(key, value!);
                return value;
            }
        }
    }
}
