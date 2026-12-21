using System.Text.RegularExpressions;
using TheOrder.Application.Migrations;
using TheOrder.Domain;

namespace TheOrder.Infrastructure.Migration;

public sealed class ManagerImportAdapter(ITitleIndex? index = null, TimeZoneInfo? sourceTimeZone = null)
    : ILibraryMigrationAdapter
{
    public async Task<ImportDataset> ReadAsync(Stream source, string documentDigest,
        CancellationToken cancellation = default)
    {
        if (!MigrationLineage.Digest(documentDigest))
            throw new InvalidDataException("INVALID_SOURCE_DIGEST");
        using var archive = new InterchangeArchive(source, cancellation);
        // Identify all matching layouts before opening any database.
        var readers = new List<Func<ImportDataset>>(1);
        if (archive.Has("data.galgames.json"))
            readers.Add(() => new PotatoVnImportAdapter(sourceTimeZone).ReadArchive(archive,
                documentDigest, cancellation));
        if (archive.Has("game/CURRENT"))
            readers.Add(() => VniteArchive.Read(archive, documentDigest, cancellation));
        if (archive.Has("library/games.db") && archive.Has("library/database.json"))
            readers.Add(() => PlayniteArchive.Read(archive, documentDigest, cancellation));
        if (archive.Has("database/games.csv") && archive.Has("database/schema.sql") ||
            archive.Has("games.csv") && archive.Has("schema.sql"))
            readers.Add(() => LunaArchive.Read(archive, documentDigest, cancellation));
        foreach (var name in archive.Entries.Keys)
            if (Regex.IsMatch(name, @"(^|/)reina_manager(?:_[a-zA-Z0-9_-]+)?\.db$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            {
                readers.Add(() => ReinaArchive.Read(archive, name, documentDigest, cancellation));
                if (readers.Count > 1) break;
            }
        if (readers.Count != 1)
            throw new InvalidDataException("UNKNOWN_OR_AMBIGUOUS_MANAGER_BACKUP");
        cancellation.ThrowIfCancellationRequested();
        var dataset = readers[0]();
        // A mixed general-purpose library is not a Galgame library merely because
        // a backup can be parsed. Never infer eligibility from a title substring.
        var games = ImmutableArray.CreateBuilder<ImportGame>();
        var issues = dataset.Issues.ToBuilder();
        var exclusions = ImmutableArray.CreateBuilder<ImportExclusion>();
        var indexUnavailable = false;
        foreach (var game in dataset.Games)
        {
            cancellation.ThrowIfCancellationRequested();
            var eligible = game.IsKnownGalgame();
            if (!eligible && index is not null && !indexUnavailable)
                try
                {
                    foreach (var id in game.Identities)
                        if (await index.ContainsReferenceAsync(id.Provider + ":" + id.Id,
                            cancellation).ConfigureAwait(false))
                        {
                            eligible = true;
                            break;
                        }
                }
                catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException)
                {
                    indexUnavailable = true;
                    issues.Add(new("", "eligibility", "TITLE_INDEX_UNAVAILABLE_STRONG_EVIDENCE_ONLY"));
                }
            if (eligible)
                games.Add(game);
            else
            {
                var key = ImportHash.Key(dataset.Manager, game.SourceId);
                issues.Add(new(key, "eligibility", "NON_GALGAME_OR_UNVERIFIED_IDENTITY_EXCLUDED"));
                exclusions.Add(new(key, game.Name, "NON_GALGAME_OR_UNVERIFIED_IDENTITY_EXCLUDED"));
            }
        }
        dataset = dataset with
        {
            Games = games.ToImmutable(),
            Issues = issues.ToImmutable(),
            Exclusions = exclusions.ToImmutable()
        };
        ImportValidation.Validate(dataset);
        return dataset;
    }
}
