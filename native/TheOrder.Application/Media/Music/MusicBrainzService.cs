namespace TheOrder.Application;

// Public metadata remains disposable. User edition decisions use a stable typed
// Bangumi source in a separate Native Profile component.
public sealed partial class MusicBrainzService(IMusicBrainzProvider provider, IMediaIdentityDecisions identityDecisions,
    IMediaMetadataCache<MusicBrainzCacheValue>? disk = null,
    Func<DateTimeOffset>? clock = null, IAppleCatalogProvider? apple = null)
    : MediaUserLinkService(identityDecisions, clock,
        "已保存的发行版关联身份不可验证，未自动匹配。"), IMusicBrainzReader, IMusicListeningReader
{
    public static readonly TimeSpan SearchFreshFor = TimeSpan.FromHours(1), AlbumFreshFor = TimeSpan.FromDays(1),
        MaximumStaleAge = TimeSpan.FromDays(7);
    public const string EditionCachePrefix = "group-v2:"; // Browse includes media; legacy group pages omitted formats.
    private readonly MediaMetadataMemory<MusicBrainzCacheValue, MusicBrainzException> memory = new(
        disk, clock, MaximumStaleAge, MusicBrainzValidation.Cache, static (key, now) => new(key, now, Rejected: true),
        static () => new(MetadataFailure.InvalidResponse, "MusicBrainz 资料身份或格式不一致。"),
        static e => "暂时无法更新，显示已缓存的音乐资料。" + e.Message);

    public async Task<MusicBrainzMatchResult> MatchAsync(MusicAlbumSource source, bool refresh,
        CancellationToken cancellation)
    {
        if (!source.IsValid) throw new InvalidDataException("音乐匹配依据无效。");
        var context = MediaIdentityContext.From(source);
        var user = await ReadDecisions(context, cancellation).ConfigureAwait(false);
        if (!refresh && user.Confirmed is { } saved)
            return new(new([], 0, false, null, null), null, user, true, false, null)
            { NeedsReview = MediaIdentityDecisionRules.NeedsReview(context, saved) };
        var result = await SearchAsync(source, refresh, cancellation).ConfigureAwait(false);
        var current = await ReadDecisions(context, cancellation).ConfigureAwait(false);
        var automatic = current.Confirmed is null && !current.HasLegacyConflict && current.Revision == user.Revision
            ? new MusicBrainzMatching(source).Automatic(result.Search) : null;
        if (automatic is not null && current.Rejects(MediaIdentityDecisionRules.Target(automatic)))
            automatic = null;
        return result with
        {
            Decisions = current,
            AutomaticReleaseId = automatic,
            NeedsReview = current.Confirmed is { } selected &&
                MediaIdentityDecisionRules.NeedsReview(context, selected),
            Warning = current.HasLegacyConflict ? "历史发行版关联存在冲突，原记录保留，请重新核对。" : result.Warning
        };
    }

    // A typed title or URL is a retrieval hint. It cannot authorize attaching a legacy choice.
    public async Task<MusicBrainzMatchResult> SearchAsync(MusicAlbumSource source, bool refresh,
        CancellationToken cancellation)
    {
        if (!source.IsValid) throw new InvalidDataException("音乐匹配依据无效。");
        // Retrieval revisions invalidate negative/partial search caches without invalidating confirmed identities.
        // Keep legacy source fingerprints/user choices stable. Aliases affect
        // retrieval only, and are included separately in the new cache generation.
        var hints = System.Text.Json.JsonSerializer.Serialize(source.Facts.TitleAliases);
        var key = "search:" + Sha256Hex.Utf8(source.Fingerprint + ":retrieval-5:" + hints);
        var result = await memory.LoadAsync(key, refresh, SearchFreshFor, async token =>
            new(key, Now, Search: await provider.SearchAsync(source, token).ConfigureAwait(false)),
            cancellation).ConfigureAwait(false);
        return new(result.Value.Search!, null, null, result.Cached, result.Stale, result.Warning);
    }

    public async Task<MusicBrainzAlbumResult> LoadAlbumAsync(string releaseId, bool refresh,
        CancellationToken cancellation)
    {
        if (!MusicBrainzReference.ValidId(releaseId))
            throw new InvalidDataException("MusicBrainz 发行版编号无效。");
        var key = "release:" + releaseId;
        var result = await memory.LoadAsync(key, refresh, AlbumFreshFor, async token =>
            new(key, Now, Album: await provider.FetchAlbumAsync(releaseId, token).ConfigureAwait(false)),
            cancellation).ConfigureAwait(false);
        return new(result.Value.Album!, result.Cached, result.Stale, result.Warning);
    }

    public async Task<MusicBrainzSearchResult> EditionsAsync(string releaseGroupId, CancellationToken cancellation)
    {
        if (!MusicBrainzReference.ValidId(releaseGroupId))
            throw new InvalidDataException("MusicBrainz 专辑组编号无效。");
        var key = EditionCachePrefix + releaseGroupId;
        var result = await memory.LoadAsync(key, false, SearchFreshFor, async token => new(key, Now,
            Search: await provider.EditionsAsync(releaseGroupId, token).ConfigureAwait(false)),
            cancellation).ConfigureAwait(false);
        return result.Value.Search! with { Notice = result.Warning ?? result.Value.Search!.Notice };
    }

    public Task<MediaIdentityDecisionDocument> ConfirmAsync(MusicAlbumSource source, MusicBrainzAlbum album,
        long expectedRevision, CancellationToken cancellation)
    {
        if (!source.IsValid || !MusicBrainzValidation.Album(album) ||
            new MusicBrainzMatching(source).Assess(album.Release).HasIdentityConflict)
            throw new InvalidDataException("音乐发行版或专辑组的明确编号存在冲突，未保存此关联。");
        return SetDecisionAsync(MediaIdentityContext.From(source), MediaIdentityDecisionRules.Target(album.Release.Id),
            MediaIdentityDecisionKind.Confirmed,
            "Release", album.Release.ReleaseGroupId, "用户核对发行版 · Bangumi → MusicBrainz", expectedRevision, cancellation);
    }

    public Task<MediaIdentityDecisionDocument> RejectAsync(MusicAlbumSource source,
        MusicBrainzReleaseCandidate release, long expectedRevision, CancellationToken cancellation)
    {
        if (!source.IsValid || !MusicBrainzValidation.Candidate(release))
            throw new InvalidDataException("排除发行版的身份无效。");
        return SetDecisionAsync(MediaIdentityContext.From(source), MediaIdentityDecisionRules.Target(release.Id),
            MediaIdentityDecisionKind.Rejected,
            "Release", release.ReleaseGroupId, "用户排除此发行版 · 不再自动关联", expectedRevision, cancellation);
    }

    public Task<MediaIdentityDecisionDocument> RevokeAsync(MusicAlbumSource source, string expectedReleaseId,
        long expectedRevision, CancellationToken cancellation)
    {
        if (!source.IsValid || !MusicBrainzReference.ValidId(expectedReleaseId))
            throw new InvalidDataException("待解除的发行版身份无效。");
        return RevokeDecisionAsync(MediaIdentityContext.From(source), expectedReleaseId,
            "已保存的发行版已改变，请重新读取后再解除。", "用户解除发行版关联 · 不再自动接受", expectedRevision, cancellation);
    }
}
