namespace TheOrder.Platform.Windows;

// IGDB keys describe a query, not one result. A miss can therefore contain zero games.
// User decisions are never part of the evictable metadata cache.
public sealed class IsolatedGameVideoCache(NativeConfiguration configuration) : IGameVideoCache
{
    public const string DirectoryName = "native-game-videos-v1";
    private const int MaximumPayload = 262144, MaximumFile = 400000;
    private readonly ProfileMetadataCache storage = new(configuration, DirectoryName, 64, 64L * MaximumFile,
        null, scanLimit: 128);

    private static bool Key(string key) => key is { Length: 72 }
        && (key.StartsWith("igdb-v2:", StringComparison.Ordinal) ||
            key.StartsWith("igdb-v1:", StringComparison.Ordinal))
        && key.AsSpan(8).IndexOfAnyExcept("0123456789abcdefABCDEF") < 0;

    public Task<IgdbResult?> ReadAsync(string key, CancellationToken cancellation) => Key(key)
        ? MediaCacheEnvelope.ReadAsync<IgdbResult>(storage, key, ReadVerified, cancellation)
        : Task.FromResult<IgdbResult?>(null);

    public Task WriteAsync(string key, IgdbResult value, CancellationToken cancellation)
    {
        if (!GameVideos.Valid(value)) throw new InvalidDataException();
        if (!Key(key) || configuration.Profile is null) return Task.CompletedTask;
        return MediaCacheEnvelope.WriteAsync(storage, key, value, ReadVerified, static _ => true,
            "游戏影像缓存", "游戏影像缓存不可写，已保留原文件。", cancellation, MaximumPayload);
    }

    private static IgdbResult? ReadVerified(string path, NativeProfileStore profile, string? expected) =>
        MediaCacheEnvelope.ReadVerified<IgdbResult>(path, profile, expected,
            static (key, result) => Key(key) && GameVideos.Valid(result), MaximumFile, MaximumPayload);
}
