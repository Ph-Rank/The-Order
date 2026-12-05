using System.Collections.Immutable;
using TheOrder.Domain;

namespace TheOrder.Infrastructure.Legacy;

// The legacy envelope and these three rows differ from the domain in field names,
// JS number semantics, or the distinction between an absent and a null display mode.
internal sealed record LegacyLibraryDto(string Format, int Version, LegacyGameDto[] Games);
internal sealed record LegacyInstallationDto(string Id, string FolderPath, string? ExecutablePath,
    ImmutableArray<string> Arguments, string? WorkingDirectory = null);
internal sealed record LegacySessionDto(string Id, string StartedAt, string EndedAt, double Seconds);
internal sealed record LegacyGameDto(
    string Id, string Name, bool? NameIsCustom, WorkMetadata? Metadata,
    LegacyInstallationDto[] Installations, string? PreferredInstallationId, string Status,
    double? PersonalRating, bool Favorite, ImmutableArray<string> Categories, ImmutableArray<string> CustomTags, string Notes,
    double TotalPlaySeconds, double PlayCount, LegacySessionDto[] Sessions, string AddedAt, string? LastPlayedAt,
    LocalCover? LocalCover, CoverChoice? CoverChoice, string? NonPortraitCoverDisplay)
{
    internal LibraryEntry ToEntry(bool displaySpecified) => new(
        Id, Name, NameIsCustom, Metadata,
        [.. Installations.Select(i => new Installation(i.Id, i.FolderPath, i.ExecutablePath, i.Arguments, i.WorkingDirectory))],
        PreferredInstallationId, Status, PersonalRating, Favorite, Categories, CustomTags, Notes,
        (long)Math.Floor(TotalPlaySeconds), (long)Math.Floor(PlayCount),
        [.. Sessions.Select(s => new PlaySession(s.Id, s.StartedAt, s.EndedAt, (long)Math.Floor(s.Seconds)))],
        AddedAt, LastPlayedAt, LocalCover, CoverChoice, new(displaySpecified, NonPortraitCoverDisplay));
}
