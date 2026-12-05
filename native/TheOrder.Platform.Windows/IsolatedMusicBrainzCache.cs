using TheOrder.Application;

namespace TheOrder.Platform.Windows;

// Public display data and user-confirmed edition choices live outside library.json. The existing
// profile identity/path pins/atomic writer protect this disposable cache exactly like relations.
public sealed class IsolatedMusicBrainzCache(NativeConfiguration configuration,
    Func<PersistenceStage, Task>? persistenceProbe = null) : IMediaMetadataCache<MusicBrainzCacheValue>, IMediaIdentityDecisionOwner
{
    private readonly IsolatedMediaIdentityDecisions decisions = new(configuration, persistenceProbe);
    public IMediaIdentityDecisions IdentityDecisions => decisions;
    public const string DirectoryName = "native-musicbrainz-v1";
    private const int MaximumFiles = 128;
    private const long MaximumBytes = 64L * 1024 * 1024;
    private readonly ProfileMetadataCache storage = new(configuration, DirectoryName, MaximumFiles, MaximumBytes, persistenceProbe);
    public Task<MusicBrainzCacheValue?> ReadAsync(string key, CancellationToken cancellation) =>
        MediaCacheEnvelope.ReadAsync<MusicBrainzCacheValue>(storage, key, ReadVerified, cancellation);
    public async Task WriteAsync(MusicBrainzCacheValue value, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!MusicBrainzValidation.Cache(value)) throw new InvalidDataException("音乐缓存格式无效。");
        if (value.Binding is null)
            await decisions.ArchiveLegacyAsync(MediaIdentityPurpose.MusicRelease, cancellation).ConfigureAwait(false);
        await MediaCacheEnvelope.WriteAsync(storage, value.Key, value, ReadVerified,
            saved => value.Binding is null || saved.Binding is null, "音乐缓存", "音乐缓存不可写，未保存此发行版选择。", cancellation).ConfigureAwait(false);
    }
    internal static MusicBrainzCacheValue? ReadVerified(string path, NativeProfileStore profile, string? expected = null) =>
        MediaCacheEnvelope.ReadVerified<MusicBrainzCacheValue>(path, profile, expected, static value => value.Key, MusicBrainzValidation.Cache);
}
