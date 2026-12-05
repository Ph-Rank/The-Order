using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TheOrder.Application;

namespace TheOrder.Platform.Windows;

// The v1 envelope is shared by AniList media and MusicBrainz releases.
internal static class MediaCacheEnvelope
{
    public const int MaximumPayload = 4 * 1024 * 1024;
    public const int MaximumBytes = 6 * 1024 * 1024;
    public const int MaximumKeyLength = 100;

    private sealed record Envelope(int Version, Guid ProfileId, Guid StoreId, string Key, string Hash, byte[] Payload);

    public static string FileName(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json";

    public static byte[] Encode(NativeProfileStore profile, string key, byte[] payload) =>
        JsonSerializer.SerializeToUtf8Bytes(new Envelope(1, profile.Manifest.ProfileId, profile.Manifest.StoreId,
            key, Convert.ToHexString(SHA256.HashData(payload)), payload), ProfileMetadataCache.JsonOptions);

    public static async Task<T?> ReadAsync<T>(ProfileMetadataCache storage, string key,
        Func<string, NativeProfileStore, string?, T?> verify, CancellationToken cancellation) where T : class
    {
        cancellation.ThrowIfCancellationRequested();
        if (key is null || key.Length > MaximumKeyLength) return null;
        try
        {
            return await storage.InDirectoryAsync((root, profile) =>
                Task.FromResult(verify(Path.Combine(root, FileName(key)), profile, key)), false, cancellation).ConfigureAwait(false);
        }
        catch (Exception e) when (ProfileMetadataCache.IsReadFailure(e)) { return null; }
    }

    public static async Task WriteAsync<T>(ProfileMetadataCache storage, string key, T value,
        Func<string, NativeProfileStore, string?, T?> verify, Func<T, bool> evictable,
        string label, string writeFailure, CancellationToken cancellation) where T : class
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, ProfileMetadataCache.JsonOptions);
        if (payload.Length > MaximumPayload) throw new IOException(label + "超过大小限制。");
        try
        {
            var stored = await storage.InDirectoryAsync((root, profile) =>
            {
                var bytes = Encode(profile, key, payload);
                if (bytes.Length > MaximumBytes) return Task.FromResult(false);
                var target = Path.Combine(root, FileName(key));
                return storage.ReplaceAsync(target, bytes,
                    () => verify(target, profile, key) is not null,
                    path => verify(path, profile, null) is { } saved && evictable(saved),
                    cancellation.ThrowIfCancellationRequested, label + "身份已改变，保留原文件。", label + "维护条件已改变。");
            }, true, cancellation).ConfigureAwait(false);
            if (!stored) throw new IOException(writeFailure);
        }
        catch (Exception e) when (e is NativeProfileException or DataIsolationException)
        { throw new IOException(label + "资料路径不可用。", e); }
    }

    public static T? ReadVerified<T>(string path, NativeProfileStore profile, string? expected,
        Func<T, string> keyOf, Func<T?, bool> validate) where T : class
    {
        try
        {
            using var file = IsolatedLibrarySource.OpenChecked(path);
            if (file.Length is < 1 or > MaximumBytes) return null;
            var saved = JsonSerializer.Deserialize<Envelope>(file, ProfileMetadataCache.JsonOptions);
            if (saved is null || saved.Version != 1 || saved.ProfileId != profile.Manifest.ProfileId
                || saved.StoreId != profile.Manifest.StoreId || saved.Key is not { Length: <= MaximumKeyLength } key
                || expected is not null && key != expected || Path.GetFileName(path) != FileName(key)
                || saved.Payload is not { Length: > 0 and <= MaximumPayload }
                || saved.Hash != Convert.ToHexString(SHA256.HashData(saved.Payload))) return null;
            var value = JsonSerializer.Deserialize<T>(saved.Payload, ProfileMetadataCache.JsonOptions);
            return value is not null && keyOf(value) == key && validate(value) ? value : null;
        }
        catch (Exception error) when (ProfileMetadataCache.IsReadFailure(error)) { return null; }
    }
}
