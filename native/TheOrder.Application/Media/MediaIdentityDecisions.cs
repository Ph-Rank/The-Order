namespace TheOrder.Application;

// User decisions, not an entity graph. Provider/resource namespaces are part of
// identity; titles and remote-cache revisions are deliberately absent from Key.
public enum MediaIdentityPurpose
{
    AniListMedia,
    MusicRelease,
    CatalogWork,
    MusicListening,
    GameVideo,
    GameVideoSelection
}

public enum MediaIdentityDecisionKind { Confirmed, Rejected, Withdrawn }

public enum MediaIdentityDecisionOrigin { User, LegacyConfirmation }

public sealed record MediaIdentityReference(string Provider, string Resource, string Id)
{
    public bool IsValid => (Provider, Resource) switch
    {
        ("Bangumi", "Subject") => CatalogIds.IsNumber(Id),
        ("AniList" or "MyAnimeList", "Anime" or "Manga") => int.TryParse(Id, out var n) && n > 0 &&
            Id == n.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ("MusicBrainz", "Release" or "ReleaseGroup") => MusicBrainzReference.ValidId(Id),
        ("NextMoe", "Work") => CatalogIds.IsCanonicalNextMoe(Id),
        ("IGDB", "Game") => GameVideos.ValidId(Id),
        ("YouTube", "Video") => AniListPlayback.ValidTrailer(new("youtube", Id)),
        ("Native", "LibraryEntry") => MediaFields.Line(Id, 256, empty: false),
        ("iTunes", "Album:JP" or "Album:CN" or "Album:US") => MusicOutlets.Digits(Id),
        _ => false
    };
}

public sealed record MediaIdentityAnchor(MediaIdentityReference Source, MediaIdentityPurpose Purpose, string Medium)
{
    public string Key => Sha256Hex.Json(new { Source, Purpose, Medium });
    private bool IsGameSource => Source is { Provider: "Native", Resource: "LibraryEntry" } or
    {
        Provider: "NextMoe",
        Resource: "Work"
    };

    public bool IsValid => Source is { IsValid: true } && (Purpose, Source.Provider, Source.Resource, Medium) switch
    {
        (MediaIdentityPurpose.CatalogWork, "Native", "LibraryEntry", "Game") => true,
        (MediaIdentityPurpose.GameVideo, _, _, "Game") => IsGameSource,
        (MediaIdentityPurpose.GameVideoSelection, _, _, _) when IsGameSource =>
            Medium == "Manual" || Medium is { Length: > 5 } && Medium.StartsWith("IGDB:", StringComparison.Ordinal) &&
                GameVideos.ValidId(Medium[5..]),
        (MediaIdentityPurpose.MusicListening, "MusicBrainz", "Release", "Music") => true,
        (MediaIdentityPurpose.MusicRelease, "Bangumi", "Subject", "Music") => true,
        (MediaIdentityPurpose.AniListMedia, "Bangumi", "Subject", "Anime" or "Book") => true,
        _ => false
    };
}

public sealed record MediaIdentityContext(MediaIdentityAnchor Anchor, string Fingerprint,
    string Granularity, string Format)
{
    public bool IsValid => Anchor is { IsValid: true } && Sha256Hex.IsValid(Fingerprint)
        && MediaFields.Text(Granularity, 100, false) && MediaFields.Text(Format, 100);

    public static MediaIdentityContext From(AniListSource source) => new(
        new(new("Bangumi", "Subject", source.BangumiId), MediaIdentityPurpose.AniListMedia,
            source.Kind == AniListMediaKind.Anime
            ? "Anime"
            : "Book"),
        source.Fingerprint, source.Kind == AniListMediaKind.Anime
            ? "Work"
            : (source.BookLevel ?? BookEntityLevel.Unknown).ToString(), source.ExpectedFormat ?? "");

    public static MediaIdentityContext From(MusicAlbumSource source) => new(
        new(new("Bangumi", "Subject", source.BangumiId), MediaIdentityPurpose.MusicRelease, "Music"),
        source.Fingerprint, "Release", "");

    public static MediaIdentityContext ForLibraryEntry(string id) =>
        new(new(new("Native", "LibraryEntry", id), MediaIdentityPurpose.CatalogWork, "Game"),
        Sha256Hex.Utf8("library-entry:" + id), "Work", "GAME");

    public static MediaIdentityContext ForMusicOutlet(MusicBrainzReference release)
    {
        if (release is not { Kind: MusicBrainzEntityKind.Release } || !MusicBrainzReference.ValidId(release.Id))
            throw new InvalidDataException("商店关联的来源必须是具体发行版。");
        return new(new(new("MusicBrainz", "Release", release.Id), MediaIdentityPurpose.MusicListening, "Music"),
            Sha256Hex.Utf8("music-outlets:" + release.Id), "Release", "Release");
    }
}

public sealed record MediaIdentityDecision(MediaIdentityReference Target, MediaIdentityDecisionKind Kind,
    MediaIdentityContext Context, string TargetFormat, string? TargetParentId, DateTimeOffset DecidedAtUtc,
    MediaIdentityDecisionOrigin Origin, string Evidence);

public sealed record MediaIdentityDecisionDocument(MediaIdentityAnchor Anchor, long Revision,
    ImmutableArray<MediaIdentityDecision> Decisions)
{
    public bool HasLegacyConflict { get; init; }
    public MediaIdentityDecision? Confirmed =>
        Decisions.SingleOrDefault(d => d.Kind == MediaIdentityDecisionKind.Confirmed);

    public bool HasOverrides() =>
        Decisions.Any(d => d.Kind is MediaIdentityDecisionKind.Confirmed or MediaIdentityDecisionKind.Rejected);

    public bool Rejects(MediaIdentityReference target) =>
        Decisions.Any(d => d.Target == target && d.Kind == MediaIdentityDecisionKind.Rejected);

    public static MediaIdentityDecisionDocument Empty(MediaIdentityAnchor anchor) => new(anchor, 0, []);
}

// Legacy cache bindings lack a stable source ID. Preserve them independently,
// then attach only when the exact old source fingerprint is encountered.
public sealed record LegacyMediaIdentityChoice(MediaIdentityPurpose Purpose, string Fingerprint,
    MediaIdentityReference Target, DateTimeOffset ConfirmedAtUtc, string Evidence, bool Automatic = false,
    bool NeedsReview = false,
    MediaIdentityAnchor? SourceAnchor = null);

public interface IMediaIdentityDecisions
{
    Task<MediaIdentityDecisionDocument> ReadAsync(MediaIdentityContext source, CancellationToken cancellation);

    Task<MediaIdentityDecisionDocument> ApplyAsync(MediaIdentityDecision decision, long expectedRevision,
        CancellationToken cancellation);

    Task<MediaUserLinks> ReadLinksAsync(MediaIdentityContext source, CancellationToken cancellation);

    Task<MediaUserLinks> ChangeLinkAsync(MediaIdentityContext source, MediaUserLink? link,
        MediaIdentityReference target, long expectedRevision, CancellationToken cancellation);

    Task<MediaIdentityDecisionDocument> ResetAsync(MediaIdentityContext source, long expectedRevision,
        CancellationToken cancellation);
}

public sealed class MediaDecisionConflict() : IOException("关联选择已被其他操作更新，请重新读取后再确认。");

public static class MediaIdentityDecisionRules
{
    public const int MaximumDecisions = 256;

    public static MediaIdentityReference Target(AniListMedia media) =>
        new("AniList", media.Kind == AniListMediaKind.Anime
        ? "Anime"
        : "Manga", media.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public static MediaIdentityReference Target(string releaseId) => new("MusicBrainz", "Release", releaseId);

    public static bool Compatible(MediaIdentityAnchor anchor, MediaIdentityReference target) =>
        anchor.IsValid && Accepts(anchor, target);

    private static bool Accepts(MediaIdentityAnchor anchor, MediaIdentityReference target) =>
        target is { IsValid: true }
        && (anchor.Purpose == MediaIdentityPurpose.AniListMedia && target.Provider == "AniList"
            && target.Resource == (anchor.Medium == "Anime" ? "Anime" : "Manga")
            || anchor.Purpose == MediaIdentityPurpose.MusicRelease && target is
            {
                Provider: "MusicBrainz",
                Resource: "Release"
            }
            || anchor.Purpose == MediaIdentityPurpose.GameVideo && target is { Provider: "IGDB", Resource: "Game" }
            || anchor.Purpose == MediaIdentityPurpose.GameVideoSelection && target is
            {
                Provider: "YouTube",
                Resource: "Video"
            });

    public static bool Valid(MediaIdentityDecision? decision) => decision is { Context.IsValid: true }
        && Accepts(decision.Context.Anchor, decision.Target) && Enum.IsDefined(decision.Kind) &&
        Enum.IsDefined(decision.Origin)
        && MediaFields.Text(decision.TargetFormat, 100) && (decision.TargetParentId is null
            || decision.Context.Anchor.Purpose == MediaIdentityPurpose.MusicRelease &&
                MusicBrainzReference.ValidId(decision.TargetParentId)
            || decision.Context.Anchor.Purpose == MediaIdentityPurpose.GameVideo &&
                GameVideos.ValidId(decision.TargetParentId))
        && decision.DecidedAtUtc != default && MediaFields.Text(decision.Evidence, 1000, false);

    public static bool Valid(MediaIdentityDecisionDocument? document) => document is
    {
        Anchor.IsValid: true,
        Revision: >= 0, Decisions: { IsDefault: false, Length: <= MaximumDecisions }
    }
        && document.Decisions.All(d => Valid(d) && d.Context.Anchor == document.Anchor)
        && document.Decisions.Select(d => d.Target).Distinct().Count() == document.Decisions.Length
        && document.Decisions.Count(d => d.Kind == MediaIdentityDecisionKind.Confirmed) <= 1;

    public static MediaIdentityDecisionDocument Apply(MediaIdentityDecisionDocument current,
        MediaIdentityDecision decision, long expectedRevision)
    {
        if (!Valid(current) || !Valid(decision) || current.Anchor != decision.Context.Anchor)
            throw new InvalidDataException("跨站关联的身份或类型无效。");
        if (current.Revision != expectedRevision) throw new MediaDecisionConflict();
        // Replacing a choice is an explicit user action. Keep the former target
        // excluded from automatic matching; it can still be chosen manually.
        var rows = current.Decisions.Where(d => d.Target != decision.Target).Select(d =>
            decision.Kind == MediaIdentityDecisionKind.Confirmed && d.Kind == MediaIdentityDecisionKind.Confirmed
                ? d with
                {
                    Kind = MediaIdentityDecisionKind.Rejected,
                    DecidedAtUtc = decision.DecidedAtUtc
                } : d).Append(decision).ToImmutableArray();
        if (rows.Length > MaximumDecisions || current.Revision == long.MaxValue)
            throw new IOException("该作品的关联决定已达保存边界，原记录保留。");
        return new(current.Anchor, current.Revision + 1, rows);
    }

    public static MediaIdentityDecisionDocument Reset(MediaIdentityDecisionDocument current, long expectedRevision)
    {
        if (current.Revision != expectedRevision) throw new MediaDecisionConflict();
        if (expectedRevision == long.MaxValue) throw new IOException("关联已改变，请重新读取。");
        return new(current.Anchor, expectedRevision + 1,
            [.. current.Decisions.Select(x => x with { Kind = MediaIdentityDecisionKind.Withdrawn })]);
    }

    public static bool NeedsReview(MediaIdentityContext current, MediaIdentityDecision decision) =>
        current.Anchor != decision.Context.Anchor
        || current.Anchor.Purpose is MediaIdentityPurpose.GameVideo or MediaIdentityPurpose.GameVideoSelection &&
            current.Fingerprint != decision.Context.Fingerprint
        || current.Granularity != decision.Context.Granularity
        || current.Format.Length > 0 && decision.Context.Format.Length > 0 && current.Format != decision.Context.Format;
}
