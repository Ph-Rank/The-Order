using System.Collections.Immutable;

namespace TheOrder.Domain;

// Domain objects deliberately have no JSON attributes or file/network dependencies.
public sealed record Installation(string Id, string Folder, string? Executable, ImmutableArray<string> Arguments, string? WorkingDirectory = null)
{
    public string? SaveFolder { get; init; }
    public string? SteamAppId { get; init; }
    public LaunchCompatibility? Compatibility { get; init; }
}
public sealed record PlaySession(string Id, string StartedAt, string EndedAt, long Seconds, NativeSession? Native = null);
public sealed record LocalCover(string DataUrl, int Width, int Height);
public sealed record CoverPreference(bool IsSpecified, string? Mode);
public sealed record WorkCover(string Id, string Url, int? Width, int? Height, long? Votes, string? Sexual);
public sealed record CoverChoice(string WorkId, WorkCover Cover);
public sealed record TitleEvidence(string Text, string Kind, bool IsMachine, string? Language);
public sealed record SourceRating(string Source, double Score, double Scale, double? Votes);
public sealed record WorkCharacter(string Id, string Name, string OriginalName, string? ImageUrl, string Role, ImmutableArray<string> VoiceActors);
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
    [System.Text.Json.Serialization.JsonIgnore]
    public CatalogWorkIdentity? CatalogIdentity { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public CatalogPresentation? Presentation { get; init; }
}

public sealed record LibraryEntry(
    string Id, string Name, bool? NameIsCustom, WorkMetadata? Metadata,
    ImmutableArray<Installation> Installations, string? PreferredInstallationId,
    string Status, double? PersonalRating, bool Favorite, ImmutableArray<string> Categories,
    ImmutableArray<string> CustomTags, string Notes, long TotalPlaySeconds, long PlayCount,
    ImmutableArray<PlaySession> Sessions, string AddedAt, string? LastPlayedAt,
    LocalCover? LocalCover, CoverChoice? CoverChoice, CoverPreference CoverDisplay)
{
    public ImmutableArray<ManualPlaytime> ManualPlaytime { get; init; } = [];
    public ImmutableArray<string> GuidePaths { get; init; } = [];
    public MetadataMix? MetadataMix { get; init; }
    public CollectionBindings? CollectionBindings { get; init; }
    public RatingAspects? RatingAspects { get; init; }
    public ImmutableArray<MigrationOrigin> MigrationOrigins { get; init; } = [];
    public ImmutableArray<PlaySession> RecordedSessions
        => Sessions.RemoveAll(session => session.Native?.AwaitingRecordingMinimum == true);
    // Process accounting remains an immutable fact. Corrections are a separate, undoable ledger.
    public long EffectivePlaySeconds => checked(TotalPlaySeconds + Domain.ManualPlaytime.SumActive(ManualPlaytime));
}
