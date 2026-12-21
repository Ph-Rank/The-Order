using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheOrder.Application;

// Public, derived display facts only. This cache is never an identity/recognition authority,
// never part of library.json, and contains no paths, personal fields, sessions or credentials.
// The shelf omits Presentation. This separate cache keeps the original two JSON
// fields, but joins them once at the wire boundary, not on every access.
public sealed class CachedCatalogWork(WorkMetadata metadata, CatalogPresentation? presentation)
{
    public WorkMetadata Metadata { get; } = metadata is null ? throw new JsonException("Missing catalog metadata")
        : ReferenceEquals(metadata.Presentation, presentation) ? metadata : metadata with
        {
            Presentation = presentation
        };

    public CatalogPresentation? Presentation => Metadata.Presentation;

    public static CachedCatalogWork From(WorkMetadata work) => new(work, work.Presentation);
}

public sealed record CatalogPresentationEntry(string Algorithm, CachedCatalogWork Current, CachedCatalogWork? Reference,
    string Signature, BannerChoice? Banner, bool Prepared)
{
    public const string CurrentAlgorithm = "cg-ppocrv3-03f550c6-v1";
    internal const int ArtworkSchemaVersion = 4;
    internal const int CoverSchemaVersion = 2;
    internal const int BannerSchemaVersion = 1;
    public const int MaximumEntryBytes = 1024 * 1024;
    internal const int MediaSchemaVersion = 6;
    private const int MaximumIdLength = 16;

    public static bool ValidId(string id) => id is { Length: <= MaximumIdLength } && CatalogIds.IsNextMoe(id);

    public static string? WorkIdFor(LibraryEntry entry) =>
        MetadataMixing.NextMoeId(entry) is { Length: <= MaximumIdLength } id ? id : null;

    public int MediaSchema { get; init; }
    public bool MediaPrepared { get; init; }
    public int ArtworkSchema { get; init; }
    public int CoverSchema { get; init; }
    public int BannerSchema { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool VndbPromoChecked { get; init; }

    public BannerAssessment[] BannerAssessments { get; init; } = [];
    public bool CatalogCoverKnown { get; init; }
    public WorkCover? CatalogCover { get; init; }
    public CoverDecision? CoverDecision { get; init; }

    [JsonIgnore]
    public WorkMetadata Work => Current.Metadata;

    [JsonIgnore]
    public WorkMetadata? ReferenceWork => Reference?.Metadata;

    internal bool NeedsDisplayRefresh()
    {
        return Stale(Current.Presentation) || Stale(Reference?.Presentation);

        static bool Stale(CatalogPresentation? display) => display is not null &&
            ((display.LanguageSchema ?? 0) < CatalogLanguage.DisplaySchema || CatalogRelatedWorks.NeedsRefresh(display));
    }

    internal bool CoverReady() => CoverSchema == CoverSchemaVersion && CatalogCoverKnown &&
        CoverDecision is { Complete: true } decision && decision.Algorithm == CoverAesthetics.Algorithm &&
        decision.SelectedUrl == Work.CoverUrl &&
        decision.InputSignature == CoverAesthetics.Signature(CoverAesthetics.Candidates(Work, CatalogCover));

    internal bool NeedsVndbPromo() => Banner is null && !VndbPromoChecked && Work.Presentation is not null &&
        ArtworkSources.VndbWorkId(Work) is not null;

    public bool NeedsPreparation() =>
        !Prepared || BannerSchema != BannerSchemaVersion || NeedsVndbPromo() ||
        !MediaPrepared || MediaSchema != MediaSchemaVersion || !CoverReady() ||
        ArtworkSchema != ArtworkSchemaVersion || NeedsDisplayRefresh();

    public static string ComputeSignature(CachedCatalogWork current, CachedCatalogWork? reference)
        => Sha256Hex.Json(new { Algorithm = CurrentAlgorithm, Current = current, Reference = reference });

    public bool ValidFor(string id)
    {
        if (Current?.Metadata is not { } work || !WellFormed(Current) ||
            Reference is { } r && !WellFormed(r) ||
            Algorithm != CurrentAlgorithm || work.Id != id || !ValidId(id) ||
            Signature != ComputeSignature(Current, Reference))
            return false;
        if (Reference is { } related && CatalogReferences.Preferred(Work)?.Id != related.Metadata.Id)
            return false;
        if (Banner is not { } banner) return true;
        if (!banner.TextScreened || !double.IsFinite(banner.Score)) return false;
        var source = banner.SourceWorkId == id ? Work : ReferenceWork;
        return source is not null && source.Id == banner.SourceWorkId &&
            BannerSelection.Eligible(source).Any(a => a.Url == banner.Url);
    }

    private static bool WellFormed(CachedCatalogWork cached)
    {
        var w = cached.Metadata;
        if (w is null || w.Title is null || w.OriginalTitle is null || w.Description is null || w.FetchedAt is null ||
            w.Aliases.IsDefault || w.Developers.IsDefault || w.Tags.IsDefault || w.Ratings.IsDefault ||
            w.Characters.IsDefault || w.References.IsDefault)
            return false;
        return cached.Presentation is not { } p || !(p.Art.IsDefault || p.Companies.IsDefault || p.Engines.IsDefault ||
            p.Series.IsDefault || p.Tags.IsDefault || p.Characters.IsDefault || p.Credits.IsDefault ||
            p.RelatedWorks.IsDefault);
    }
}

public interface ICatalogPresentationCache
{
    Task<CatalogPresentationEntry?> ReadAsync(string id, CancellationToken cancellation);

    // A protected foreign entry or full cache can decline a write without throwing.
    Task<bool> WriteAsync(CatalogPresentationEntry entry, CancellationToken cancellation);

    // Optional, short-lived hint. A listed entry still goes through the ordinary guarded read.
    Task<HashSet<string>?> FindStoredAsync(IReadOnlyCollection<string> ids, CancellationToken cancellation) =>
        Task.FromResult<HashSet<string>?>(null);
}

public sealed record CatalogPreparationMetrics(long CacheHits, long CatalogLoads, long Analyses,
    long Prepared, long Failed, int Queued);
