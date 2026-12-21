using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheOrder.Platform.Windows;

// The three v1 formats differ in their key fields. Keep their existing wire order
// (identity between StoreId and Hash) and verify ownership before parsing any payload.
internal abstract record MetadataEnvelope(
    [property: JsonPropertyOrder(-1)] int Version,
    [property: JsonPropertyOrder(-1)] Guid ProfileId,
    [property: JsonPropertyOrder(-1)] Guid StoreId,
    [property: JsonPropertyOrder(1)] string Hash,
    [property: JsonPropertyOrder(1)] byte[] Payload)
{
    public static T? Read<E, T>(string path, NativeProfileStore profile, int version, int fileLimit, int payloadLimit,
        Func<E, bool> matches, Func<E, T, bool> valid) where E : MetadataEnvelope where T : class
    {
        try
        {
            using var file = WindowsFilesystemIdentity.OpenChecked(path);
            if (file.Length < 1 || file.Length > fileLimit) return null;
            var saved = JsonSerializer.Deserialize<E>(file, ProfileJson.Strict);
            if (saved is null || saved.Version != version || saved.ProfileId != profile.Manifest.ProfileId
                || saved.StoreId != profile.Manifest.StoreId || !matches(saved)
                || saved.Payload is not { Length: > 0 } || saved.Payload.Length > payloadLimit
                || saved.Hash != Sha256Hex.Bytes(saved.Payload))
                return null;
            var value = JsonSerializer.Deserialize<T>(saved.Payload, ProfileJson.Strict);
            return value is not null && valid(saved, value) ? value : null;
        }
        catch (Exception error) when (ProfileMetadataCache.IsReadFailure(error))
        {
            return null;
        }
    }
}

// Public metadata caches share directory ownership and replacement rules.
// Each cache supplies its own envelope, identity checks and eviction policy.
internal sealed class ProfileMetadataCache(NativeConfiguration configuration, string directoryName,
    int maximumFiles, long maximumBytes, Func<PersistenceStage, Task>? probe, int? scanLimit = null)
{
    private readonly CacheSpace space = new(maximumFiles, maximumBytes, scanLimit);
    private readonly SemaphoreSlim serial = new(1);

    public async Task<T?> ReadAsync<T>(string name, Func<string, NativeProfileStore, T?> read,
        CancellationToken cancellation)
        where T : class
    {
        try
        {
            return await InDirectoryAsync((root, profile) =>
                Task.FromResult(read(Path.Combine(root, name), profile)), false, cancellation).ConfigureAwait(false);
        }
        catch (Exception e) when (IsReadFailure(e))
        {
            return null;
        }
    }

    public async Task<T?> InDirectoryAsync<T>(Func<string, NativeProfileStore, Task<T>> action, bool create,
        CancellationToken cancellation)
    {
        // Path-only test configurations have no profile/store identity to bind.
        if (configuration.Profile is not { } profile) return default;
        return await NativeProfileAccess.RunFileAsync(configuration, serial,
            _ => NativeProfileAccess.InChildAsync(profile, directoryName, create, default!, action, cancellation),
            cancellation).ConfigureAwait(false);
    }

    public Task<bool> StoreAsync<E>(string name, Func<NativeProfileStore, E> create, int fileLimit,
        Func<string, NativeProfileStore, bool> canReplace, Func<string, NativeProfileStore, bool> canEvict,
        string label, CancellationToken cancellation, Func<bool>? canCommit = null) where E : MetadataEnvelope =>
        InDirectoryAsync((root, profile) =>
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(create(profile), ProfileJson.Strict);
            if (bytes.Length > fileLimit) return Task.FromResult(false);
            var target = Path.Combine(root, name);
            void RequireCommit()
            {
                cancellation.ThrowIfCancellationRequested();
                if (canCommit?.Invoke() == false) throw new OperationCanceledException(label + "请求已更新。");
            }
            return space.StoreMetadataAsync(target, bytes, path => canReplace(path, profile),
                path => canEvict(path, profile), RequireCommit, label, probe);
        }, true, cancellation);

    public async Task RemoveAsync(string name, Func<string, NativeProfileStore, bool> owned,
        Func<bool> canCommit, CancellationToken cancellation)
    {
        try
        {
            await InDirectoryAsync((root, profile) =>
            {
                var path = Path.Combine(root, name);
                if (owned(path, profile))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (canCommit()) File.Delete(path);
                }
                return Task.FromResult(true);
            }, false, cancellation).ConfigureAwait(false);
        }
        catch (Exception e) when (e is NativeProfileException or DataIsolationException)
        {
            throw new IOException("资料缓存路径不可用。", e);
        }
    }

    internal static bool IsReadFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or JsonException
        or InvalidDataException or NativeProfileException or DataIsolationException or ArgumentException;
}
