namespace TheOrder.Platform.Windows;

// Disposable public metadata/automatic proofs. Manual v1 bindings are read only
// for migration into the separate Native Profile user-decision component.
public sealed class IsolatedAniListCache(IsolatedMediaIdentityDecisions decisions)
    : IMediaMetadataCache<AniListCacheValue>
{
    public const string DirectoryName = "native-anilist-v1";
    private readonly ProfileMetadataCache storage = decisions.MetadataCache(DirectoryName);

    public Task<AniListCacheValue?> ReadAsync(string key, CancellationToken cancellation) =>
        MediaCacheEnvelope.ReadAsync<AniListCacheValue>(storage, key, ReadVerified, cancellation);

    public async Task WriteAsync(AniListCacheValue value, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!AniListValidation.Cache(value)) throw new InvalidDataException("AniList缓存格式无效。");
        var archivedForEviction = value.Binding is null || value.Binding.AutomaticPolicyVersion > 0;
        if (archivedForEviction)
            await decisions.ArchiveLegacyAsync(MediaIdentityPurpose.AniListMedia, cancellation).ConfigureAwait(false);
        await MediaCacheEnvelope.WriteAsync(storage, value.Key, value, ReadVerified,
            saved => archivedForEviction || saved.Binding is null, "AniList缓存", "AniList缓存不可写，未保存此作品关联。",
            cancellation).ConfigureAwait(false);
    }

    internal static AniListCacheValue? ReadVerified(string path, NativeProfileStore profile, string? expected = null) =>
        MediaCacheEnvelope.ReadVerified<AniListCacheValue>(path, profile, expected,
            static (key, value) => value.Key == key && AniListValidation.Cache(value));
}
