using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace TheOrder.Domain;

public sealed record WorkCover(string Id, string Url, int? Width, int? Height, long? Votes, string? Sexual);

public sealed record TitleEvidence(string Text, string Kind, bool IsMachine, string? Language);

public sealed record SourceRating(string Source, double Score, double Scale, double? Votes);

public sealed record WorkCharacter(string Id, string Name, string OriginalName, string? ImageUrl,
    string Role, ImmutableArray<string> VoiceActors);

public sealed record WorkReference(string Source, string Id, string? Url);

// Bounded catalog facts for recognition only. Library projection does not persist these facts;
// restored recognition suggestions must fetch current details before making a new decision.
public sealed record CatalogWorkIdentity(ImmutableArray<string> Companies, ImmutableArray<string> OfficialSites);

public sealed record WorkMetadata(
    string Id, string Title, string OriginalTitle, ImmutableArray<string> Aliases,
    ImmutableArray<TitleEvidence>? TitleEvidence, string? CoverUrl, ImmutableArray<WorkCover>? Covers,
    string? BannerUrl, string Description, string? ReleaseDate, string? ReleaseDatePrecision,
    ImmutableArray<string> Developers, ImmutableArray<string> Tags, ImmutableArray<SourceRating> Ratings,
    ImmutableArray<WorkCharacter> Characters, ImmutableArray<WorkReference> References,
    string? WebUrl, string? ContentRating, string FetchedAt)
{
    [JsonIgnore]
    public CatalogWorkIdentity? CatalogIdentity { get; init; }

    [JsonIgnore]
    public CatalogPresentation? Presentation { get; init; }

    // ImmutableArray record equality is identity-based. Compare the persisted values,
    // excluding transient catalog enrichment. Order and the sign of a saved zero matter.
    public static bool SameLibraryFacts(WorkMetadata? x, WorkMetadata? y)
    {
        if (ReferenceEquals(x, y)) return true;
        if (x is null || y is null) return false;
        if (!x.Aliases.SequenceEqual(y.Aliases) || !x.Developers.SequenceEqual(y.Developers)
            || !x.Tags.SequenceEqual(y.Tags) || !x.References.SequenceEqual(y.References)
            || !Same(x.Covers, y.Covers) || !Same(x.TitleEvidence, y.TitleEvidence)
            || x.Characters.Length != y.Characters.Length || x.Ratings.Length != y.Ratings.Length)
            return false;
        for (int i = 0; i < x.Characters.Length; i++)
        {
            var a = x.Characters[i];
            var b = y.Characters[i];
            if (a with { VoiceActors = b.VoiceActors } != b || !a.VoiceActors.SequenceEqual(b.VoiceActors))
                return false;
        }
        for (int i = 0; i < x.Ratings.Length; i++)
        {
            var a = x.Ratings[i];
            var b = y.Ratings[i];
            if (a != b || double.IsNegative(a.Score) != double.IsNegative(b.Score)
                || double.IsNegative(a.Scale) != double.IsNegative(b.Scale)
                || double.IsNegative(a.Votes ?? 0) != double.IsNegative(b.Votes ?? 0))
                return false;
        }
        // Let record equality cover the scalar fields, including any added later.
        return x with
        {
            Aliases = y.Aliases,
            Developers = y.Developers,
            Tags = y.Tags,
            References = y.References,
            Covers = y.Covers,
            TitleEvidence = y.TitleEvidence,
            Characters = y.Characters,
            Ratings = y.Ratings,
            CatalogIdentity = y.CatalogIdentity,
            Presentation = y.Presentation
        } == y;

        static bool Same<T>(ImmutableArray<T>? a, ImmutableArray<T>? b) =>
            a is { } left ? b is { } right && left.SequenceEqual(right) : b is null;
    }
}
