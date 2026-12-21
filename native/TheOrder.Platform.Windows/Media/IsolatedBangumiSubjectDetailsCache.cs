using System.Text.Json;
using TheOrder.Domain;

namespace TheOrder.Platform.Windows;

// Rebuildable metadata beside the existing Native Profile caches, never a library
// component. A token's one-way scope separates access epochs without storing secrets.
public sealed class IsolatedBangumiSubjectDetailsCache(NativeConfiguration configuration,
    Func<PersistenceStage, Task>? persistenceProbe = null) : IBangumiSubjectDetailsCache
{
    public const string DirectoryName = "native-bangumi-subjects-v1";
    public const int MaximumFiles = 128, MaximumPayloadBytes = 1024 * 1024;
    public const long MaximumBytes = 32 * 1024 * 1024;
    private const int MaximumEnvelopeBytes = 1500000;
    private readonly ProfileMetadataCache storage = new(configuration, DirectoryName, MaximumFiles,
        MaximumBytes, persistenceProbe);

    private sealed record Envelope(int Version, Guid ProfileId, Guid StoreId, string Scope,
        string SubjectId, BangumiRelationKind Kind, string Hash, byte[] Payload)
        : MetadataEnvelope(Version, ProfileId, StoreId, Hash, Payload);

    private static bool Identity(string scope, string id, BangumiRelationKind kind)
        => BangumiAccessContext.ValidScope(scope) && CatalogIds.IsNumber(id) &&
            Enum.IsDefined(kind);

    private static string Key(string scope, string id, BangumiRelationKind kind)
        => Sha256Hex.Utf8(scope + ":" + id + ":" + (int)kind);

    public Task<BangumiSubjectDetails?> ReadAsync(string scope, string subjectId, BangumiRelationKind kind,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!Identity(scope, subjectId, kind)) return Task.FromResult<BangumiSubjectDetails?>(null);
        return storage.ReadAsync(Key(scope, subjectId, kind) + ".json",
            (path, profile) => ReadVerified(path, profile, scope, subjectId, kind), cancellation);
    }

    public async Task WriteAsync(string scope, BangumiSubjectDetails value, Func<bool> canCommit,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!Identity(scope, value.Id, value.Kind) || !BangumiSubjectDetailsService.Valid(value.Id, value.Kind, value))
            throw new InvalidDataException("Bangumi 作品缓存无效。");
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, ProfileJson.Strict);
        if (payload.Length > MaximumPayloadBytes) throw new IOException("作品缓存超过限制。");
        try
        {
            var stored = await storage.StoreAsync(Key(scope, value.Id, value.Kind) + ".json",
                profile => new Envelope(1, profile.Manifest.ProfileId, profile.Manifest.StoreId,
                    scope, value.Id, value.Kind, Sha256Hex.Bytes(payload), payload), MaximumEnvelopeBytes,
                (path, profile) => ReadVerified(path, profile, scope, value.Id, value.Kind) is not null,
                (path, profile) => ReadVerified(path, profile) is not null,
                "作品缓存", cancellation, canCommit).ConfigureAwait(false);
            if (!stored) throw new IOException("作品离线缓存不可写。");
        }
        catch (Exception e) when (e is NativeProfileException or DataIsolationException)
        {
            throw new IOException("作品缓存路径不可用。", e);
        }
    }

    public Task RemoveAsync(string scope, string subjectId, BangumiRelationKind kind, Func<bool> canCommit,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return Identity(scope, subjectId, kind) ? storage.RemoveAsync(Key(scope, subjectId, kind) + ".json",
            (path, profile) => ReadVerified(path, profile, scope, subjectId, kind) is not null,
            canCommit, cancellation) : Task.CompletedTask;
    }

    private static BangumiSubjectDetails? ReadVerified(string path, NativeProfileStore profile,
        string? scope = null, string? subject = null, BangumiRelationKind? kind = null)
        => MetadataEnvelope.Read<Envelope,
            BangumiSubjectDetails>(path, profile, 1, MaximumEnvelopeBytes, MaximumPayloadBytes,
            e => Identity(e.Scope, e.SubjectId, e.Kind) && (scope is null || e.Scope == scope)
                && (subject is null || e.SubjectId == subject) && (kind is null || e.Kind == kind)
                && Path.GetFileName(path) == Key(e.Scope, e.SubjectId, e.Kind) + ".json",
            (e, value) => BangumiSubjectDetailsService.Valid(e.SubjectId, e.Kind, value));
}
