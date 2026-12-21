using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace TheOrder.Domain;

public sealed record LocalCover(string DataUrl, int Width, int Height);

public sealed record CoverPreference(bool IsSpecified, string? Mode);

public sealed record CoverChoice(string WorkId, WorkCover Cover);

// The library codec owns the persisted format. Transient catalog enrichment
// never becomes part of the user's library record.
[method: JsonConstructor]
public sealed record LibraryEntry(
    string Id, string Name, bool? NameIsCustom, WorkMetadata? Metadata,
    ImmutableArray<Installation> Installations, string? PreferredInstallationId,
    string Status, double? PersonalRating, bool Favorite, ImmutableArray<string> Categories,
    ImmutableArray<string> CustomTags, string Notes, long TotalPlaySeconds, long PlayCount,
    ImmutableArray<PlaySession> Sessions, string AddedAt, string? LastPlayedAt,
    LocalCover? LocalCover, CoverChoice? CoverChoice, CoverPreference CoverDisplay)
{
    // A new local install and a catalog-only entry start with the same personal state.
    // Unknown legacy values (e.g. NameIsCustom == null) are set explicitly by the reader.
    public LibraryEntry(string id, string name, string addedAt)
        : this(id, name, NameIsCustom: false, Metadata: null, Installations: [], PreferredInstallationId: null,
            Status: "planned", PersonalRating: null, Favorite: false, Categories: [], CustomTags: [], Notes: "",
            TotalPlaySeconds: 0, PlayCount: 0, Sessions: [], AddedAt: addedAt, LastPlayedAt: null,
            LocalCover: null, CoverChoice: null, CoverDisplay: new(false, null)) { }

    public ImmutableArray<ManualPlaytime> ManualPlaytime { get; init; } = [];
    public ImmutableArray<string> GuidePaths { get; init; } = [];
    public MetadataMix? MetadataMix { get; init; }
    public CollectionBindings? CollectionBindings { get; init; }
    public RatingAspects? RatingAspects { get; init; }
    public ImmutableArray<MigrationOrigin> MigrationOrigins { get; init; } = [];

    // A live invocation still owns the installation before the history minimum.
    public bool HasOpenSession() => Sessions.Any(s => s.Native is { IsTerminal: false });
    public bool HasRecordedSessions() => Sessions.Any(s => s.IsRecorded());

    public ImmutableArray<PlaySession> RecordedSessions => Sessions.RemoveAll(s => !s.IsRecorded());
    // Process accounting remains an immutable fact. Corrections are a separate, undoable ledger.
    public long EffectivePlaySeconds => checked(TotalPlaySeconds + Domain.ManualPlaytime.SumActive(ManualPlaytime));

    // The legacy codec already validates the original fields. Both readers and
    // writers check these additions, including links between multiple fields.
    public void ValidateExtensions()
    {
        MigrationLineage.Validate(MigrationOrigins);
        if (RatingAspects is { } aspects && (!aspects.IsValid || PersonalRating != aspects.Average))
            throw new InvalidDataException("八维评分须为 1 至 10 的整数，且总分须与八项均分一致。");
        CollectionBindings?.Validate();

        if (GuidePaths.IsDefault || GuidePaths.Length > 20 ||
            GuidePaths.Distinct(StringComparer.OrdinalIgnoreCase).Count() != GuidePaths.Length)
            throw new InvalidDataException("攻略记录无效。");
        foreach (var guide in GuidePaths) ValidateLocalPath(guide);

        Domain.ManualPlaytime.Validate(ManualPlaytime);
        if (TotalPlaySeconds is < 0 or > 1_000_000_000_000 || EffectivePlaySeconds is < 0 or > 1_000_000_000_000)
            throw new InvalidDataException("修正后的累计时长不能为负数或超过上限。");

        foreach (var installation in Installations) installation.ValidateLaunchSettings();
        MetadataMix?.Validate();
    }

    public static void ValidateLocalPath(string? value)
    {
        if (value == null) return;
        if (value.Length is < 3 or > 32768 || value.Contains('\0') || !Path.IsPathFullyQualified(value))
            throw new InvalidDataException("请选择完整的本地路径。");
    }
}
