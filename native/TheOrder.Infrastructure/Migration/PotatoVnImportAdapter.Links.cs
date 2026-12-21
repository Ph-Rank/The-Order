using TheOrder.Application.Migrations;
using TheOrder.Domain;

namespace TheOrder.Infrastructure.Migration;

public sealed partial class PotatoVnImportAdapter
{
    // Both files refer to the original game list. Never resolve a link through an earlier link.
    private sealed class ExportLinks(ImportDataset dataset)
    {
        private readonly ILookup<string, ImportGame> bySource =
            dataset.Games.ToLookup(game => game.SourceId, StringComparer.OrdinalIgnoreCase);
        private readonly ILookup<ImportedIdentity, ImportGame> byIdentity = dataset.Games
            .SelectMany(game => game.Identities, (game, id) => (game, id)).ToLookup(x => x.id, x => x.game);
        private readonly Dictionary<string, List<ImportInstallation>> installations = [];
        private readonly Dictionary<string, List<string>> categories = [];
        private readonly ImmutableArray<ImportIssue>.Builder issues = dataset.Issues.ToBuilder();

        public ImportDataset Join(Dictionary<string, JsonElement> data, CancellationToken cancellation)
        {
            if (data.TryGetValue("data.galgameSources.json", out var sources))
                ReadSources(sources, cancellation);
            if (data.TryGetValue("data.categoryGroups.json", out var groups))
                ReadCategories(groups, cancellation);
            return dataset with { Games = [.. dataset.Games.Select(Apply)], Issues = issues.ToImmutable() };
        }

        private ImportGame Apply(ImportGame game)
        {
            if (categories.TryGetValue(game.SourceId, out var labels))
                game = game with { Categories = [.. labels] };
            if (!installations.TryGetValue(game.SourceId, out var list)) return game;

            // Modern entries replace the obsolete game-level Path. Keep the first configuration
            // for each folder and require review if another one claims that same location.
            var unique = list.DistinctBy(i => ImportPaths.Key(i.Folder)).ToImmutableArray();
            if (unique.Length == list.Count) return game with { Installations = unique };
            return game with
            {
                Installations = unique,
                NeedsReview = true,
                Issues = game.Issues.Add(new(ImportHash.Key(Manager, game.SourceId), "Galgames.Path",
                    "DUPLICATE_INSTALLATION_CONFIG_REQUIRES_REVIEW"))
            };
        }

        private void ReadSources(JsonElement sources, CancellationToken cancellation)
        {
            if (sources.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("POTATOVN_SOURCES_LAYOUT_UNSUPPORTED");
            foreach (var source in sources.EnumerateArray())
            {
                var kind = source.At("SourceType").Int(100);
                if (kind is 0 or 2 or 3) continue;
                if (kind is not (1 or 4))
                {
                    issues.Add(new("", "SourceType", "UNSUPPORTED_LIBRARY_KIND"));
                    continue;
                }
                foreach (var row in source.At("Galgames").Items())
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (Find(row.At("Galgame")) is { } game)
                        AddInstallation(row, game);
                    else
                        issues.Add(new("", "Galgames.Galgame", "UNRESOLVED_OR_AMBIGUOUS_SOURCE_LINK"));
                }
            }
        }

        private void AddInstallation(JsonElement row, ImportGame game)
        {
            var key = ImportHash.Key(Manager, game.SourceId);
            var folder = ImportPaths.Folder(Text(row.At("Path"), 2048));
            if (folder is null)
            {
                issues.Add(new(key, "Galgames.Path", "INVALID_OR_UNRESOLVED_INSTALLATION_PATH"));
                return;
            }
            var config = row.At("LocalConfig");
            var raw = Text(config.At("ExePath"), 2048);
            if (raw.Length == 0 && game.Installations.FirstOrDefault(i =>
                ImportPaths.Key(i.Folder) == ImportPaths.Key(folder)) is { } legacy)
                raw = legacy.Executable ?? "";
            var exe = ImportPaths.Executable(folder, raw);
            if (raw.Length > 0 && exe is null)
                issues.Add(new(key, "LocalConfig.ExePath", "UNSAFE_EXECUTABLE_NOT_IMPORTED"));
            if (Text(config.At("ExeArguments"), 2000).Length > 0)
                issues.Add(new(key, "LocalConfig.ExeArguments", "LAUNCH_ARGUMENTS_REQUIRE_MANUAL_COMPATIBILITY_REVIEW"));
            var entryId = Text(row.At("EntryId"), 200);
            if (entryId.Length == 0) entryId = ImportHash.Text(ImportPaths.Key(folder));
            if (!installations.TryGetValue(game.SourceId, out var list)) installations[game.SourceId] = list = [];
            list.Add(new(entryId, folder, exe));
            issues.Add(new(key, "LocalConfig", "AUXILIARY_SETTINGS_NOT_IMPORTED"));
            issues.Add(new(key, "Galgames.Path", "PATH_EXISTENCE_NOT_PROBED"));
        }

        private void ReadCategories(JsonElement groups, CancellationToken cancellation)
        {
            if (groups.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("POTATOVN_CATEGORIES_LAYOUT_UNSUPPORTED");
            foreach (var group in groups.EnumerateArray())
            {
                // 0 developer / 1 status / 2 user custom / 3 engine. Only custom groups are personal.
                if (group.At("Type").Int(100) != 2) continue;
                var groupName = Text(group.At("Name"), 200);
                foreach (var category in group.At("Categories").Items())
                {
                    var label = Text(category.At("Name"), 200);
                    if (label.Length == 0) continue;
                    var full = groupName.Length == 0 ? label : groupName + " / " + label;
                    foreach (var link in category.At("GalgamesX").Items())
                    {
                        cancellation.ThrowIfCancellationRequested();
                        if (Find(link) is not { } game)
                        {
                            issues.Add(new("", "Categories.GalgamesX", "UNRESOLVED_OR_AMBIGUOUS_CATEGORY_LINK"));
                            continue;
                        }
                        if (!categories.TryGetValue(game.SourceId, out var list)) categories[game.SourceId] = list = [];
                        if (!list.Contains(full)) list.Add(full);
                    }
                }
            }
        }

        private ImportGame? Find(JsonElement link)
        {
            if (link.ValueKind == JsonValueKind.String)
            {
                var matches = bySource[link.GetString()!];
                return matches.Count() == 1 ? matches.First() : null;
            }
            if (link.ValueKind != JsonValueKind.Object) return null;

            // Start with the smallest known ID group (VNDB wins ties). A second ID may rule
            // out a contradiction, but a missing ID on a candidate is not a contradiction.
            var ids = new List<ImportedIdentity>(2);
            if (NormalizeId("vndb", Text(link.At("VndbId"), 200)) is { } vndb)
                ids.Add(new("vndb", vndb));
            if (NormalizeId("bangumi", Text(link.At("BangumiId"), 200)) is { } bangumi)
                ids.Add(new("bangumi", bangumi));
            var candidates = ids.Select(id => byIdentity[id]).Where(group => group.Any()).MinBy(group => group.Count());
            if (candidates is null || candidates.Count() > 2) return null;

            bool Contradicts(ImportedIdentity known) =>
                ids.Any(id => id.Provider == known.Provider && id.Id != known.Id);
            ImportGame? match = null;
            foreach (var game in candidates)
            {
                if (game.Identities.Any(Contradicts)) continue;
                if (match is not null) return null;
                match = game;
            }
            return match;
        }
    }
}
