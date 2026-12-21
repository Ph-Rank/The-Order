using System.Text.Json;

namespace TheOrder.Platform.Windows;

// The v1 envelope is shared by AniList media, MusicBrainz releases and game video results.
internal static class MediaCacheEnvelope
{
    public const int MaximumPayload = 4 * 1024 * 1024;
    public const int MaximumBytes = 6 * 1024 * 1024;
    public const int MaximumKeyLength = 100;

    private sealed record Envelope(int Version, Guid ProfileId, Guid StoreId, string Key, string Hash, byte[] Payload)
        : MetadataEnvelope(Version, ProfileId, StoreId, Hash, Payload);

    public static string FileName(string key) =>
        Sha256Hex.Utf8(key) + ".json";

    public static Task<T?> ReadAsync<T>(ProfileMetadataCache storage, string key,
        Func<string, NativeProfileStore, string?, T?> verify, CancellationToken cancellation) where T : class
    {
        cancellation.ThrowIfCancellationRequested();
        if (key is null || key.Length > MaximumKeyLength) return Task.FromResult<T?>(null);
        return storage.ReadAsync(FileName(key), (path, profile) => verify(path, profile, key), cancellation);
    }

    public static async Task WriteAsync<T>(ProfileMetadataCache storage, string key, T value,
        Func<string, NativeProfileStore, string?, T?> verify, Func<T, bool> evictable,
        string label, string writeFailure, CancellationToken cancellation,
        int maximumPayload = MaximumPayload) where T : class
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, ProfileJson.Strict);
        if (payload.Length > maximumPayload) throw new IOException(label + "超过大小限制。");
        try
        {
            var stored = await storage.StoreAsync(FileName(key),
                profile => new Envelope(1, profile.Manifest.ProfileId, profile.Manifest.StoreId,
                    key, Sha256Hex.Bytes(payload), payload), MaximumBytes,
                (path, profile) => verify(path, profile, key) is not null,
                (path, profile) => verify(path, profile, null) is { } saved && evictable(saved),
                label, cancellation).ConfigureAwait(false);
            if (!stored) throw new IOException(writeFailure);
        }
        catch (Exception e) when (e is NativeProfileException or DataIsolationException)
        {
            throw new IOException(label + "资料路径不可用。", e);
        }
    }

    public static T? ReadVerified<T>(string path, NativeProfileStore profile, string? expected,
        Func<string, T, bool> valid, int maximumBytes = MaximumBytes,
        int maximumPayload = MaximumPayload) where T : class
        => MetadataEnvelope.Read<Envelope, T>(path, profile, 1, maximumBytes, maximumPayload,
            saved => saved.Key is { Length: <= MaximumKeyLength } key && (expected is null || key == expected)
                && Path.GetFileName(path) == FileName(key),
            (saved, value) => valid(saved.Key, value));
}
