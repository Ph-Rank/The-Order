using System.Text.Json;

namespace TheOrder.Platform.Windows;

// Disposable relations scoped by access. This directory is not a library component
// and can never supply identification evidence or modify the user's library.
public sealed class IsolatedBangumiRelationsCache(NativeConfiguration configuration,
    Func<PersistenceStage, Task>? persistenceProbe = null) : IBangumiRelationsCache
{
    public const string DirectoryName = "native-bangumi-relations-v1";
    public const int MaximumFiles = 128, MaximumPayloadBytes = 1024 * 1024;
    public const long MaximumBytes = 32 * 1024 * 1024;
    private const int MaximumEnvelopeBytes = 1500000;
    private readonly ProfileMetadataCache storage = new(configuration, DirectoryName, MaximumFiles,
        MaximumBytes, persistenceProbe);

    private sealed record StoredIdentity(string LocalGameId, string NextMoeId, string SubjectId, string Fingerprint)
    {
        public string AccessScope { get; init; } = "anonymous";

        public BangumiRelationIdentity Current() =>
            new(LocalGameId, "cache-validation", NextMoeId, SubjectId, Fingerprint)
            {
                AccessScope = AccessScope
            };

        public static StoredIdentity From(BangumiRelationIdentity value) =>
            new(value.LocalGameId, value.NextMoeId, value.SubjectId, value.Fingerprint)
            {
                AccessScope = value.AccessScope
            };
    }

    private sealed record Envelope(int Version, Guid ProfileId, Guid StoreId, StoredIdentity Identity,
        string Hash, byte[] Payload)
        : MetadataEnvelope(Version, ProfileId, StoreId, Hash, Payload);

    public Task<BangumiRelationsSnapshot?> ReadAsync(BangumiRelationIdentity identity, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!BangumiRelationsService.ValidIdentity(identity))
            return Task.FromResult<BangumiRelationsSnapshot?>(null);
        return storage.ReadAsync(identity.CacheKey + ".json",
            (path, profile) => ReadVerified(path, profile, StoredIdentity.From(identity)), cancellation);
    }

    public Task RemoveAsync(BangumiRelationIdentity identity, CancellationToken cancellation, Func<bool> canCommit)
    {
        cancellation.ThrowIfCancellationRequested();
        return BangumiRelationsService.ValidIdentity(identity) ? storage.RemoveAsync(identity.CacheKey + ".json",
            (path, profile) => ReadVerified(path, profile, StoredIdentity.From(identity)) is not null,
            canCommit, cancellation) : Task.CompletedTask;
    }

    public async Task WriteAsync(BangumiRelationIdentity identity, BangumiRelationsSnapshot snapshot,
        CancellationToken cancellation, Func<bool>? canCommit = null)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!BangumiRelationsService.Valid(identity, snapshot)) return;
        var payload = JsonSerializer.SerializeToUtf8Bytes(snapshot, ProfileJson.Strict);
        if (payload.Length > MaximumPayloadBytes) return;
        try
        {
            await storage.StoreAsync(identity.CacheKey + ".json",
                profile => new Envelope(BangumiRelationsService.SchemaVersion, profile.Manifest.ProfileId,
                    profile.Manifest.StoreId, StoredIdentity.From(identity), Sha256Hex.Bytes(payload), payload),
                MaximumEnvelopeBytes, Owned, Owned, "关联缓存", cancellation, canCommit).ConfigureAwait(false);
        }
        catch (Exception e) when (e is NativeProfileException or DataIsolationException)
        {
            throw new IOException("关联缓存资料路径不可用。", e);
        }
    }

    private static bool Owned(string path, NativeProfileStore profile) => ReadVerified(path, profile) is not null;

    private static BangumiRelationsSnapshot? ReadVerified(string path, NativeProfileStore profile,
        StoredIdentity? expected = null)
        => MetadataEnvelope.Read<Envelope,
            BangumiRelationsSnapshot>(path, profile, BangumiRelationsService.SchemaVersion,
            MaximumEnvelopeBytes, MaximumPayloadBytes,
            e =>
            {
                if (e.Identity is null || expected is not null && expected != e.Identity) return false;
                var id = e.Identity.Current();
                return BangumiRelationsService.ValidIdentity(id) && Path.GetFileName(path) == id.CacheKey + ".json";
            },
            (e, snapshot) => BangumiRelationsService.Valid(e.Identity.Current(), snapshot));
}
