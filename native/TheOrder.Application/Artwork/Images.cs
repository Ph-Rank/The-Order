using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheOrder.Application;

public sealed record ImageOptions(int DecodeConcurrency = 2, long MemoryBytes = 64 * 1024 * 1024,
    long DiskBytes = 128 * 1024 * 1024, int MaximumEdge = 1600, int MemoryItems = 512, int PendingRequests = 256);

public sealed record RasterPixels(int Width, int Height, byte[] Bgra)
{
    public long Bytes => Bgra.LongLength;
}

public sealed record ImageResult(RasterPixels? Pixels, string Status);

public sealed record ImageMetrics(long Requests, long Loads, long Hits, long Misses, long Errors,
    int Outstanding, int ActiveDecodes, int MaximumActiveDecodes, long CachedBytes, int CachedItems,
    int PendingOperations = 0, long Coalesced = 0, long Rejected = 0, int PendingWaiters = 0);

public interface IRasterCodec
{
    Task<RasterPixels> DecodeAsync(ReadOnlyMemory<byte> encoded, int edge, CancellationToken cancellation);

    Task<LocalCover> NormalizePhotoAsync(string path, CancellationToken cancellation);
}

public interface IThumbnailDiskCache
{
    Task<RasterPixels?> ReadAsync(string key, CancellationToken cancellation);

    Task WriteAsync(string key, RasterPixels pixels, long maximumBytes, CancellationToken cancellation);
}

public interface IImageSourceProvider
{
    Task<byte[]?> ReadAsync(ImageAddress image, CancellationToken cancellation);
}

public interface IImagePipeline : IAsyncDisposable
{
    bool TryGet(string key, int edge, out RasterPixels? pixels)
    {
        pixels = null;
        return false;
    }

    Task<ImageResult> LoadAsync(ImageAddress? image, int edge, CancellationToken cancellation);

    ImageMetrics Metrics { get; }
}

// Cache owns immutable decoded buffers. Views own only currently realized image surfaces.
// Decoder slots bound simultaneous IO/decode; realized views cancel recycled requests.
public sealed class ImagePipeline(IImageSourceProvider source, IRasterCodec codec, IThumbnailDiskCache disk,
    ImageOptions options) : IImagePipeline
{
    public bool TryGet(string key, int edge, out RasterPixels? pixels)
    {
        lock (gate)
        {
            pixels = TryCachedImage(key, edge);
            if (pixels is not null) hits++;
            return pixels is not null;
        }
    }

    private readonly SemaphoreSlim slots = new(Math.Clamp(options.DecodeConcurrency, 1, 8));
    private readonly CancellationTokenSource stopping = new();
    private readonly object gate = new();

    private readonly record struct Thumbnail(string Source, int Edge)
    {
        public string DiskKey => Source + "-" + Edge;
    }

    private readonly RecentCache<Thumbnail, RasterPixels> cache = new(options.MemoryItems, options.MemoryBytes);

    private sealed class SharedRequest(CancellationToken stopping)
    {
        public readonly CancellationTokenSource Cancellation = CancellationTokenSource
            .CreateLinkedTokenSource(stopping);
        public Task<ImageResult> Work = null!;
        public int Waiters;
    }

    private readonly Dictionary<Thumbnail, SharedRequest> operations = [];
    private long requests, loads, hits, misses, errors;
    private int outstanding, active, maximum, waiters;
    private bool disposed;
    private Task? disposal;
    private long coalesced, rejected;

    public ImageMetrics Metrics
    {
        get
        {
            lock (gate)
                return new(requests, loads, hits, misses, errors, outstanding, active, maximum,
                    cache.Bytes, cache.Count, operations.Count, coalesced, rejected, waiters);
        }
    }

    public Task<ImageResult> LoadAsync(ImageAddress? image, int edge, CancellationToken cancellation)
        => LoadRequestAsync(image, edge, cancellation, countRequest: true);

    private Task<ImageResult> LoadRequestAsync(ImageAddress? image, int edge, CancellationToken cancellation,
        bool countRequest)
    {
        lock (gate)
        {
            if (disposed) return Task.FromResult(new ImageResult(null, "cancelled"));
            if (countRequest) requests++;
            if (cancellation.IsCancellationRequested)
                return Task.FromResult(new ImageResult(null, "cancelled"));
            if (image?.Key is not { Length: > 0 } key)
                return Task.FromResult(new ImageResult(null, "placeholder"));
            edge = Math.Clamp(edge, 16, Math.Clamp(options.MaximumEdge, 16, ArtworkSizing.MaximumEdge));
            var cacheKey = new Thumbnail(key, edge);
            if (TryCachedImage(key, edge) is { } cached)
            {
                hits++;
                return Task.FromResult(new ImageResult(cached, "memory"));
            }
            if (waiters >= Math.Clamp(options.PendingRequests, 1, 1024))
            {
                rejected++;
                return Task.FromResult(new ImageResult(null, "busy"));
            }
            operations.TryGetValue(cacheKey, out var shared);
            // A completed abandoned request may still be waiting for its cleanup continuation.
            if (shared is not null && shared.Work.IsCompleted && shared.Cancellation.IsCancellationRequested)
            {
                operations.Remove(cacheKey);
                shared = null;
            }
            if (shared is null)
            {
                if (operations.Count >= Math.Clamp(options.PendingRequests, 1, 1024))
                {
                    rejected++;
                    return Task.FromResult(new ImageResult(null, "busy"));
                }
                shared = new(stopping.Token);
                operations.Add(cacheKey, shared);
                var request = shared;
                request.Work = Task.Run(() => LoadCoreAsync(cacheKey, image, request.Cancellation.Token));
                _ = request.Work.ContinueWith(completed =>
                {
                    // A recycled/cancelled view may no longer await an unexpected decoder fault.
                    if (completed.IsFaulted) _ = completed.Exception;
                    lock (gate)
                    {
                        if (operations.TryGetValue(cacheKey, out var current) && ReferenceEquals(current, request))
                            operations.Remove(cacheKey);
                        request.Cancellation.Dispose();
                    }
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            else coalesced++;
            shared.Waiters++;
            waiters++;
            return WaitAsync(shared, image, edge, shared.Cancellation.IsCancellationRequested, cancellation);
        }
    }

    private async Task<ImageResult> WaitAsync(SharedRequest request, ImageAddress image, int edge,
        bool abandoned, CancellationToken cancellation)
    {
        ImageResult result;
        try
        {
            result = await request.Work.WaitAsync(cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new(null, "cancelled");
        }
        finally
        {
            lock (gate)
            {
                request.Waiters--;
                waiters--;
                if (request.Waiters == 0 && !request.Work.IsCompleted) request.Cancellation.Cancel();
            }
        }
        // New consumers wait within the same waiter budget until abandoned IO/decode drains,
        // then enter ordinary admission again. Never inherit another view's cancellation.
        if (abandoned && result.Status == "cancelled" && !cancellation.IsCancellationRequested)
            return await LoadRequestAsync(image, edge, cancellation, countRequest: false).ConfigureAwait(false);
        return result;
    }

    private async Task<ImageResult> LoadCoreAsync(Thumbnail address, ImageAddress image, CancellationToken token)
    {
        var (key, edge) = address;
        bool acquired = false, decoding = false;
        lock (gate) outstanding++;
        try
        {
            token.ThrowIfCancellationRequested();
            lock (gate)
                if (TryCachedImage(key, edge) is { } cached)
                {
                    hits++;
                    return new(cached, "memory");
                }
            await slots.WaitAsync(token).ConfigureAwait(false);
            acquired = true;
            lock (gate)
                if (TryCachedImage(key, edge) is { } cached)
                {
                    hits++;
                    return new(cached, "memory");
                }
            lock (gate) misses++;
            RasterPixels? pixels = null;
            var cacheKey = address.DiskKey;
            try
            {
                pixels = await disk.ReadAsync(cacheKey, token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or DataIsolationException) { }
            // Import prepares full-resolution CGs. Reuse them after reopening instead of
            // decoding a second bitmap for every window/DPI bucket. Cover requests stay small.
            if (pixels is null && options.MaximumEdge >= ArtworkSizing.MaximumEdge && edge >= 1200 &&
                edge < ArtworkSizing.MaximumEdge)
                try
                {
                    pixels = await disk.ReadAsync(new Thumbnail(key, ArtworkSizing.MaximumEdge).DiskKey,
                        token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or DataIsolationException) { }
            if (pixels is null)
            {
                var encoded = await source.ReadAsync(image, token).ConfigureAwait(false);
                if (encoded is null) return new(null, "unavailable");
                lock (gate)
                {
                    active++;
                    maximum = Math.Max(maximum, active);
                    decoding = true;
                }
                pixels = await codec.DecodeAsync(encoded, edge, token).ConfigureAwait(false);
                lock (gate)
                {
                    loads++;
                    active--;
                    decoding = false;
                }
                try
                {
                    await disk.WriteAsync(cacheKey, pixels, options.DiskBytes, token).ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or DataIsolationException) { }
            }
            token.ThrowIfCancellationRequested();
            lock (gate)
                if (cache.Peek(address) is null) cache.Put(address, pixels, pixels.Bytes);
            return new(pixels, "loaded");
        }
        catch (OperationCanceledException)
        {
            return new(null, "cancelled");
        }
        catch (Exception e) when (e is IOException or InvalidDataException or DataIsolationException or
            ArgumentException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            lock (gate) errors++;
            return new(null, "invalid");
        }
        finally
        {
            lock (gate)
            {
                outstanding--;
                if (decoding) active--;
            }
            if (acquired) slots.Release();
        }
    }

    private RasterPixels? TryCachedImage(string key, int edge)
    {
        if (cache.Get(new(key, edge)) is { } exact) return exact;
        if (edge >= 1200 && edge < ArtworkSizing.MaximumEdge)
            foreach (var larger in (ReadOnlySpan<int>)[ArtworkSizing.MaximumEdge, 2560, 1920, 1600])
                if (larger > edge && cache.Get(new(key, larger)) is { } prepared) return prepared;
        return null;
    }

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposal is not null) return new(disposal);
            disposed = true;
            stopping.Cancel();
            return new(disposal = DrainAsync([.. operations.Values.Select(r => r.Work)]));
        }
    }

    private async Task DrainAsync(Task[] pending)
    {
        try
        {
            await Task.WhenAll(pending).ConfigureAwait(false);
        }
        finally
        {
            lock (gate) cache.Clear();
            stopping.Dispose();
            slots.Dispose();
        }
    }
}

// A projected image carries its own source. Only the opaque key enters the
// thumbnail cache, persisted banner choices and diagnostic snapshots.
[JsonConverter(typeof(Converter))]
public sealed record ImageAddress(string Key)
{
    public string Key { get; } = Key;
    private string? Url { get; init; }
    public Uri? RemoteUri => Validate(Url);
    internal string? Embedded { get; private init; }

    public override string ToString() => Key;
    public bool Equals(ImageAddress? other) => other is not null && Key == other.Key;
    public override int GetHashCode() => Key.GetHashCode(StringComparison.Ordinal);

    // Multiple edits and projections can share the same immutable JPEG.
    private static readonly ConditionalWeakTable<string, string> keys = new();

    // Defer URI parsing on the shelf until a visible card actually misses
    // the thumbnail caches. The transport only receives validated RemoteUri.
    public static ImageAddress? For(LibraryEntry entry) => entry.LocalCover is { } local
        ? new(keys.GetValue(local.DataUrl, Sha256Hex.Utf8)) { Embedded = local.DataUrl }
        : Address(CoverSources.Selected(entry), entry.Metadata?.FetchedAt ?? "");

    public static ImageAddress? Remote(string? url, string revision) => Validate(url) is null
        ? null
        : Address(url, revision);

    private static ImageAddress? Address(string? url, string revision) => string.IsNullOrWhiteSpace(url) ? null :
        new(Sha256Hex.Utf8("remote\n" + url + "\n" + revision)) { Url = url };

    private static Uri? Validate(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && Allowed(uri)
        ? uri
        : null;

    public static bool Allowed(Uri uri) => uri.Scheme == "https" && uri.IsDefaultPort &&
        uri.UserInfo.Length == 0 && uri.Fragment.Length == 0
        && uri.AbsoluteUri.Length <= 8192 && uri.HostNameType == UriHostNameType.Dns && uri.Host.Contains('.')
        && !uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase) &&
        !uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
        && !uri.Host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase);

    // Reading a cached key alone never grants a network request. Rebind the
    // verified banner to its original metadata in CatalogPresentationService.
    private sealed class Converter : JsonConverter<ImageAddress>
    {
        public override ImageAddress Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            new(reader.GetString()!);

        public override void Write(Utf8JsonWriter writer, ImageAddress value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.Key);
    }
}

public sealed class CombinedCoverSources(IImageSourceProvider remote, IPersonalBannerStore? personalBanners = null)
    : IImageSourceProvider
{
    public Task<byte[]?> ReadAsync(ImageAddress image, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (image.Key.StartsWith("local-banner-", StringComparison.Ordinal))
            return personalBanners?.ReadAsync(image.Key, cancellation) ?? Task.FromResult<byte[]?>(null);
        if (image.Embedded is not { } data) return remote.ReadAsync(image, cancellation);

        const string prefix = "data:image/jpeg;base64,";
        return Task.FromResult(data.StartsWith(prefix, StringComparison.Ordinal)
            ? Convert.FromBase64String(data[prefix.Length..])
            : null);
    }
}
