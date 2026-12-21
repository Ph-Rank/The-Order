namespace TheOrder.Application;

// Read-only specialist navigation. These facts never become album matching or library identity evidence.
public sealed record MusicBrainzEntityFact(string Label, string Value);

public sealed record MusicBrainzEntityRelation(string RelationType, string Direction, ImmutableArray<string> Attributes,
    MusicBrainzReference Target, string Title, string? Begin, string? End);

public sealed record MusicBrainzEntityDetail(MusicBrainzReference Reference, string Title, string? EntityType,
    string? Disambiguation, ImmutableArray<string> Aliases, ImmutableArray<MusicBrainzEntityFact> Facts,
    ImmutableArray<MusicBrainzEntityRelation> Relations,
    bool RelationsTruncated, DateTimeOffset FetchedAtUtc)
{
    public string Url => Reference.Url;
    public ImmutableArray<MusicBrainzArtistCredit> ArtistCredits { get; init; } = [];
}

public sealed record MusicBrainzEntityResult(MusicBrainzEntityDetail Detail, bool FromCache,
    bool IsStale, string? Warning);

public interface IMusicBrainzEntityReader
{
    Task<MusicBrainzEntityResult> LoadAsync(MusicBrainzReference reference, bool refresh,
        CancellationToken cancellation);
}

public static class MusicBrainzEntityValidation
{
    public const int MaximumRelations = 256;

    public static bool Reference(MusicBrainzReference? reference) => reference is not null
        && reference.Kind is MusicBrainzEntityKind.Work or MusicBrainzEntityKind.Artist or
            MusicBrainzEntityKind.Recording
        && MusicBrainzReference.ValidId(reference.Id);

    public static bool Detail(MusicBrainzEntityDetail? detail) => detail is not null && Reference(detail.Reference)
        && MediaFields.Line(detail.Title, 2000, false)
        && (detail.EntityType is null || MediaFields.Line(detail.EntityType, 100))
        && (detail.Disambiguation is null || MediaFields.Line(detail.Disambiguation, 1000))
        && MediaFields.Lines(detail.Aliases, 128, 2000)
        && MusicBrainzValidation.ArtistCredits(detail.ArtistCredits)
        && detail.Facts is { IsDefault: false, Length: <= 32 } && detail.Facts.All(f => f is not null
            && MediaFields.Line(f.Label, 100, false) && MediaFields.Line(f.Value, 4000, false))
        && detail.Relations is { IsDefault: false, Length: <= MaximumRelations } &&
        detail.Relations.All(r => r is not null
            && MediaFields.Line(r.RelationType, 200, false) && r.Direction is "forward" or "backward"
            && MediaFields.Lines(r.Attributes, 32, 200) && Reference(r.Target)
            && MediaFields.Line(r.Title, 2000, false)
            && (r.Begin is null || MusicBrainzValidation.Date(r.Begin))
                && (r.End is null || MusicBrainzValidation.Date(r.End)))
        && detail.FetchedAtUtc != default;
}
