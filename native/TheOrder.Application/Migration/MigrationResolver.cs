using System.Text;

namespace TheOrder.Application.Migrations;

public sealed class MigrationResolver
{
    private const string PreviewTime = "2000-01-01T00:00:00.000Z";
    private const int CandidateLimit = 20;

    private readonly string manager;
    private readonly ImmutableArray<LibraryEntry> target;
    private readonly Dictionary<string, int> targetIds;
    private readonly Dictionary<(string Manager, string Id), List<LibraryEntry>> origins;
    private readonly Dictionary<(string Provider, string Id), List<LibraryEntry>> identities;
    private readonly Dictionary<string, List<LibraryEntry>> paths;
    private readonly Dictionary<string, List<LibraryEntry>> names;
    private readonly HashSet<string> duplicateRecords;
    private readonly HashSet<string> duplicateIds;
    private readonly HashSet<string> duplicatePaths;
    private readonly HashSet<string> overlappingPaths;

    public static MigrationPlan Preview(ImportDataset dataset, ImmutableArray<LibraryEntry> target, ILibraryCodec codec,
        CancellationToken cancellation = default, string targetScope = "unbound",
        ImmutableArray<ImportReviewDecision> reviews = default)
    {
        ImportValidation.Validate(dataset);
        if (targetScope != "unbound" && !MigrationLineage.Digest(targetScope))
            throw new InvalidDataException("Invalid target scope.");

        var digest = ImportHash.Snapshot(target, codec);
        var resolver = new MigrationResolver(dataset, target);
        var decisions = (reviews.IsDefault ? [] : reviews).ToDictionary(r => r.RecordKey, StringComparer.Ordinal);
        if (decisions.Count > dataset.Games.Length) throw new InvalidDataException("Invalid import review.");

        var rows = ImmutableArray.CreateBuilder<ImportRow>(dataset.Games.Length);
        foreach (var game in dataset.Games)
        {
            cancellation.ThrowIfCancellationRequested();
            rows.Add(resolver.Resolve(game, decisions));
        }
        if (decisions.Count > 0)
            throw new InvalidDataException("Review no longer applies to the source or target.");

        // Run the commit projection against the real target codec and size limit.
        var plan = new MigrationPlan(dataset, digest, targetScope, rows.MoveToImmutable(), reviews);
        var projected = plan.Project(target, static () => PreviewTime, cancellation);
        _ = codec.Decode(codec.Encode(projected, PreviewTime));
        return plan;
    }

    // Every decision in a preview must see exactly the same destination library.
    // Two different owners prove ambiguity. Title suggestions have a separate cap.
    private MigrationResolver(ImportDataset dataset, ImmutableArray<LibraryEntry> target)
    {
        manager = dataset.Manager;
        this.target = target;
        targetIds = LibrarySnapshot.Index(target);
        origins = Index(target.SelectMany(e => e.MigrationOrigins.Select(o => ((o.Manager, o.RecordId), e))));
        identities = Index(target.SelectMany(e => Identities(e).Select(i => ((i.Provider, i.Id), e))));
        paths = Index(target.SelectMany(e => e.Installations.Select(i => (ImportPaths.Key(i.Folder), e))));
        names = Index(target.SelectMany(e => Titles(e).Select(title => (Name(title), e))), CandidateLimit);

        duplicateRecords = Duplicates(dataset.Games.Select(game => game.SourceId));
        duplicateIds = Duplicates(dataset.Games.SelectMany(game => game.Identities.Select(ExternalKey)));
        var folders = dataset.Games.SelectMany(game => game.Installations.Select(i => ImportPaths.Key(i.Folder)));
        duplicatePaths = Duplicates(folders);
        overlappingPaths = OverlappingPaths(paths.Keys.Concat(folders));
    }

    private static IEnumerable<string> Titles(LibraryEntry entry)
    {
        if (entry.Name.Length > 0) yield return entry.Name;
        if (entry.Metadata is not { } work) yield break;
        if (work.Title is { Length: > 0 }) yield return work.Title;
        if (work.OriginalTitle is { Length: > 0 }) yield return work.OriginalTitle;
        foreach (var alias in work.Aliases)
            if (alias.Length > 0) yield return alias;
    }

    private static string ExternalKey(ImportedIdentity id) => id.Provider + ":" + id.Id;

    private ImportRow Resolve(ImportGame game, Dictionary<string, ImportReviewDecision> decisions)
    {
        var key = ImportHash.Key(manager, game.SourceId);
        var previous = origins.GetValueOrDefault((manager, game.SourceId)) ?? [];
        var byId = game.Identities.SelectMany(i => identities.GetValueOrDefault((i.Provider, i.Id)) ?? [])
            .DistinctBy(entry => entry.Id).ToArray();
        var byPath = game.Installations.SelectMany(i => paths.GetValueOrDefault(ImportPaths.Key(i.Folder)) ?? [])
            .DistinctBy(entry => entry.Id).ToArray();

        // Even blocked records pass through title normalization. The order of this
        // bounded pool is also the order presented to the user for manual review.
        var pool = previous.Concat(byPath).Concat(byId).Concat(TitleMatches(game))
            .DistinctBy(entry => entry.Id).Take(CandidateLimit).ToImmutableArray();

        if (game.NeedsReview || duplicateRecords.Contains(game.SourceId) ||
            game.Identities.Any(id => duplicateIds.Contains(ExternalKey(id))) ||
            game.Installations.Any(i => duplicatePaths.Contains(ImportPaths.Key(i.Folder))))
            return Conflict(key, "SOURCE_RECORD_OR_IDENTITY_CONFLICT");

        if (game.Installations.Any(i => overlappingPaths.Contains(ImportPaths.Key(i.Folder))))
            return Conflict(key, "PARENT_CHILD_INSTALLATION_CONFLICT");

        var match = new Match(this, game, key, pool, previous.Count);
        if (decisions.Remove(key, out var choice))
            return Confirm(game, choice, match.Candidates(), target);

        if (previous.Count > 1) return Conflict(key, "SOURCE_RECORD_CHANGED_OR_DUPLICATED");
        if (previous.Count == 1) return Reimport(match, previous[0]);

        if (byId.Length > 1 || byPath.Length > 1 ||
            byId.Length == 1 && byPath.Length == 1 && byId[0].Id != byPath[0].Id)
            return match.Skip(ImportMatch.Conflict, null, ["MULTIPLE_OR_CONTRADICTORY_TARGETS"],
                candidates: [.. byId.Concat(byPath).Select(ImportHash.TargetKey).Distinct()]);

        if (byId.Length == 1) return MatchWork(match, byId[0], byPath.Length == 1);
        if (byPath.Length == 1)
            return match.Skip(ImportMatch.Conflict, byPath[0], ["PATH_WITHOUT_CONFIRMED_IDENTITY"]);

        if (!pool.IsEmpty)
            return match.Skip(ImportMatch.Candidate, null,
                ["TITLE_ONLY_NEVER_MERGED", "BOUNDED_CANDIDATE_LIST_REPREVIEW_BEFORE_SELECTION"],
                candidates: [.. TitleMatches(game).Select(ImportHash.TargetKey).Distinct().Take(CandidateLimit)]);

        if (targetIds.ContainsKey("migration-" + key)) return Conflict(key, "TARGET_ID_REUSED");
        return new(key, ImportMatch.Unmatched, ImportAction.Create, null, ["NEW_ENTRY_NO_UNSAFE_IDENTITY_BINDING"],
            ["name", "status", "rating", "favorite", "categories", "tags", "notes",
             "installations", "history", "lastPlayed", "addedAt", "lineage"])
        {
            StatusBefore = GameProgress.Default,
            StatusAfter = game.Status
        };
    }

    private IEnumerable<LibraryEntry> TitleMatches(ImportGame game) =>
        new[] { game.Name, game.OriginalName }.Concat(game.Aliases)
            .Where(title => title.Length > 0).SelectMany(title => names.GetValueOrDefault(Name(title)) ?? []);

    private static ImportRow Conflict(string key, string reason)
        => new(key, ImportMatch.Conflict, ImportAction.Skip, null, [reason], []) { StatusBefore = GameProgress.Default };

    private ImportRow Reimport(Match match, LibraryEntry previous)
    {
        var game = match.Game;
        var origin = previous.MigrationOrigins.Single(o => o.Manager == manager && o.RecordId == game.SourceId);
        var (same, reviewed) = MigrationReview.RecordMatch(origin, game);
        bool advance = GameProgress.Higher(previous.Status, game.Status) != previous.Status;
        if (!same && (!advance || !ReliableProgressIdentity(previous, game)))
            return match.Skip(ImportMatch.Conflict, null, ["SOURCE_RECORD_CHANGED_OR_DUPLICATED"]);

        bool pending = !reviewed && HistoryConflict(previous, game) &&
            (!same || origin.Fields.Any(field => field.Target == "history-pending"));
        if (!advance && pending)
            return match.Skip(ImportMatch.Conflict, previous, ["PLAYTIME_OVERLAP_CONFLICT"], ["history"]);

        var changes = ImmutableArray.CreateBuilder<string>();
        if (advance) changes.Add("status");
        if (pending) changes.Add("history-pending");
        MigrationHistoryAddition? dates = null;
        if (MigrationHistoryDates.CanRepair(origin, reviewed, game))
        {
            dates = MigrationHistoryDates.Build(previous, manager, game);
            if (dates.NewlyDatedSeconds > 0)
            {
                changes.Add("history-dates");
                if (!advance) changes.Add("lineage");
                AddLastPlayed(changes, game, previous);
            }
        }
        if (changes.Count == 0)
            return match.Row(previous, ImportAction.AlreadyImported, ["SAME_SOURCE_RECORD_ALREADY_IMPORTED"], []);

        ImmutableArray<string> reasons = pending
            ? ["PLAYTIME_OVERLAP_CONFLICT", "HIGHER_PROGRESS_ONLY_OTHER_CONFLICTS_PRESERVED"]
            : advance ? ["HIGHER_PROGRESS_ONLY_PREVIOUS_DATA_PRESERVED"] : ["PREVIOUS_ADDITION_DATES_AVAILABLE"];
        return match.Row(previous, ImportAction.FillMissing, reasons, changes.ToImmutable(), pending, dates);
    }

    private static ImportRow MatchWork(Match match, LibraryEntry entry, bool sameFolder)
    {
        var game = match.Game;
        if (MigrationReview.ConflictingIds(game, Identities(entry)))
            return match.Skip(ImportMatch.Conflict, entry, ["EXTERNAL_ID_OR_EDITION_CONFLICT"]);
        if (MigrationReview.EditionDifference(game, entry))
            return match.Skip(ImportMatch.Candidate, entry, ["TITLE_EDITION_DIFFERENCE_REQUIRES_REVIEW"]);
        if (!sameFolder || !MigrationReview.ExactInstallation(entry, game))
            return match.Skip(ImportMatch.Candidate, entry, ["WORK_ID_ONLY_VERSION_OR_INSTALLATION_REVIEW_REQUIRED"]);

        var reasons = ImmutableArray.CreateBuilder<string>();
        var blocked = ImmutableArray.CreateBuilder<string>();
        void Block(string field, string reason)
        {
            blocked.Add(field);
            reasons.Add(reason);
        }

        bool live = entry.HasOpenSession();
        bool overlap = HistoryConflict(entry, game);
        if (live) Block("history", "LIVE_HISTORY_CONFLICT");
        if (MigrationReview.NotesConflict(entry, game)) Block("notes", "NOTES_CONFLICT");
        if (MigrationReview.RatingConflict(entry, game)) Block("rating", "RATING_CONFLICT");
        if (overlap) Block("history", "PLAYTIME_OVERLAP_CONFLICT");
        if (blocked.Count > 0)
        {
            if (live || GameProgress.Higher(entry.Status, game.Status) == entry.Status)
                return match.Skip(ImportMatch.Conflict, entry, reasons.ToImmutable(), blocked.ToImmutable());

            // Advancing progress does not resolve the other conflicts.
            reasons.Add("HIGHER_PROGRESS_ONLY_OTHER_CONFLICTS_PRESERVED");
            return match.Row(entry, ImportAction.FillMissing, reasons.ToImmutable(),
                overlap ? ["status", "lineage", "history-pending"] : ["status", "lineage"], offerReview: true);
        }

        var fields = MissingFields(entry, game, includePersonal: true);
        if (EmptyHistory(entry) && game.TotalSeconds > 0) fields.Add("history");
        else if (game.TotalSeconds > 0) reasons.Add("EXISTING_HISTORY_PRESERVED_NOT_ADDED");
        if (game.Status != entry.Status)
            reasons.Add(fields.Contains("status") ? "HIGHER_PROGRESS_SELECTED" : "HIGHER_EXISTING_PROGRESS_PRESERVED");
        if (game.Name != entry.Name) reasons.Add("EXISTING_NAME_PRESERVED");
        reasons.Add("EXTERNAL_ID_AND_EXACT_INSTALLATION");
        fields.Add("lineage");
        return match.Row(entry, ImportAction.FillMissing, reasons.ToImmutable(), fields.ToImmutable());
    }

    // One source game, one decision. Keep private entry ids out of the public preview.
    private readonly struct Match(MigrationResolver resolver, ImportGame game, string key,
        ImmutableArray<LibraryEntry> pool, int previousCount)
    {
        public ImportGame Game => game;

        public ImmutableArray<ImportReviewCandidate> Candidates(LibraryEntry? existing = null,
            MigrationHistoryAddition? dates = null)
        {
            if (previousCount > 1) return [];
            var result = ImmutableArray.CreateBuilder<ImportReviewCandidate>();
            foreach (var entry in pool)
            {
                if (entry.HasOpenSession()) continue;
                var history = ReferenceEquals(entry, existing) && dates is not null
                    ? dates : MigrationHistoryDates.Build(entry, resolver.manager, game);
                result.Add(MigrationReview.Candidate(entry, game, history, resolver.targetIds[entry.Id],
                    canFillPersonal: previousCount == 0));
            }
            return result.ToImmutable();
        }

        public ImportRow Skip(ImportMatch match, LibraryEntry? entry, ImmutableArray<string> reasons,
            ImmutableArray<string> fields = default, ImmutableArray<string> candidates = default)
            => Row(entry, ImportAction.Skip, reasons, fields.IsDefault ? [] : fields,
                offerReview: true, match: match, candidates: candidates);

        public ImportRow Row(LibraryEntry? entry, ImportAction action, ImmutableArray<string> reasons,
            ImmutableArray<string> fields, bool offerReview = false, MigrationHistoryAddition? dates = null,
            ImportMatch match = ImportMatch.Confirmed, ImmutableArray<string> candidates = default)
        {
            string? targetKey = entry is null ? null : ImportHash.TargetKey(entry);
            var history = fields.Contains("history-dates") ? dates : null;
            var before = entry?.Status;
            return new(key, match, action, targetKey, reasons, fields)
            {
                CandidateKeys = candidates.IsDefault ? targetKey is null ? [] : [targetKey] : candidates,
                ReviewCandidates = offerReview ? Candidates(entry, dates) : [],
                Destination = entry is null ? null : (resolver.targetIds[entry.Id], entry.Id),
                HistoryAdditionalSeconds = history?.AdditionalSeconds ?? 0,
                HistoryNewlyDatedSeconds = history?.NewlyDatedSeconds ?? 0,
                HistoryDeduplicatedSeconds = history?.DuplicateSeconds ?? 0,
                HistoryWarnings = history?.Warnings ?? [],
                StatusBefore = before ?? GameProgress.Default,
                StatusAfter = before is not null && fields.Contains("status") ? GameProgress.Higher(before, game.Status) : before
            };
        }
    }

    // The writer verifies consent and the exact immutable target before every edit.
    // Changing one choice cannot affect matching, but can invalidate the combined projection.
    internal static MigrationPlan Review(MigrationPlan plan, ImportReviewDecision decision,
        ImmutableArray<LibraryEntry> target, ILibraryCodec codec,
        CancellationToken cancellation)
    {
        var row = plan.Rows.SingleOrDefault(r => r.RecordKey == decision.RecordKey);
        if (row is null || row.ReviewCandidates.IsEmpty)
            throw new InvalidDataException("This record does not have a reviewable match.");
        int index = plan.Rows.IndexOf(row);
        var reviews = plan.Reviews.RemoveAll(r => r.RecordKey == decision.RecordKey);
        var replacement = row.Original;
        if (decision.TargetKey is not null)
        {
            replacement = Confirm(plan.Dataset.Games[index], decision, row.ReviewCandidates, target,
                row.Original ?? row);
            reviews = reviews.Add(decision);
        }
        else if (replacement is null) throw new InvalidDataException("No pending review to remove.");
        var updated = new MigrationPlan(plan.Dataset, plan.TargetDigest, plan.TargetScope,
            plan.Rows.SetItem(index, replacement), reviews);
        var projected = updated.Project(target, static () => PreviewTime, cancellation);
        codec.PrepareWrite(projected, PreviewTime, portable: true);
        return updated;
    }

    private static ImportRow Confirm(ImportGame g, ImportReviewDecision choice,
        ImmutableArray<ImportReviewCandidate> options,
        ImmutableArray<LibraryEntry> target, ImportRow? original = null)
    {
        if (choice.TargetKey is null || !choice.IdentityAndVersionConfirmed || !Enum.IsDefined(choice.History))
            throw new InvalidDataException("Invalid import review.");
        var candidate = options.SingleOrDefault(c => c.TargetKey == choice.TargetKey)
            ?? throw new InvalidDataException("Review target is unavailable or ambiguous.");
        var selected = target[candidate.Index];
        var fields = MissingFields(selected, g, candidate.CanFillPersonal);
        string reason;
        switch (choice.History)
        {
            case ImportHistoryChoice.UseSourceTotal:
                if (!candidate.CanUseSourceTotal)
                    throw new InvalidDataException("来源累计值小于需保留的已知会话或记录，不能采用。");
                if (g.TotalSeconds != selected.EffectivePlaySeconds)
                    fields.Add(EmptyHistory(selected) ? "history" : "history-total");
                reason = "USER_ADOPTED_SOURCE_TOTAL";
                break;
            case ImportHistoryChoice.AddSourceTotal:
                if (!candidate.CanAddSourceTotal)
                    throw new InvalidDataException("相加后的累计时长超出支持范围。");
                fields.Add("history-add");
                AddLastPlayed(fields, g, selected);
                reason = "USER_ADDED_SOURCE_TOTAL";
                break;
            default:
                reason = "USER_KEPT_EXISTING_HISTORY";
                break;
        }
        fields.Add("lineage");
        bool add = choice.History == ImportHistoryChoice.AddSourceTotal;
        return new(choice.RecordKey, ImportMatch.Confirmed, ImportAction.FillMissing, candidate.TargetKey,
            ["USER_CONFIRMED_IDENTITY_AND_VERSION", reason], fields.ToImmutable())
        {
            Original = original,
            Review = choice,
            ReviewCandidates = options,
            CandidateKeys = [candidate.TargetKey],
            Destination = (candidate.Index, selected.Id),
            StatusBefore = selected.Status,
            StatusAfter = GameProgress.Higher(selected.Status, g.Status),
            HistoryAdditionalSeconds = add ? candidate.AdditionalSourceSeconds : 0,
            HistoryNewlyDatedSeconds = add ? candidate.NewlyDatedSeconds : 0,
            HistoryDeduplicatedSeconds = add ? candidate.DuplicateSessionSeconds : 0,
            HistoryWarnings = add ? candidate.HistoryWarnings : []
        };
    }

    private static ImmutableArray<string>.Builder MissingFields(LibraryEntry target, ImportGame source,
        bool includePersonal)
    {
        var fields = ImmutableArray.CreateBuilder<string>();
        if (GameProgress.Higher(target.Status, source.Status) != target.Status)
            fields.Add("status");
        if (!includePersonal) return fields;
        if (target.Notes.Length == 0 && source.Notes.Length != 0) fields.Add("notes");
        if (target.PersonalRating is null && source.Rating is not null) fields.Add("rating");
        if (!target.Favorite && source.Favorite == true) fields.Add("favorite");
        if (source.Categories.Except(target.Categories).Any()) fields.Add("categories");
        if (source.Tags.Except(target.CustomTags).Any()) fields.Add("tags");
        if (target.LastPlayedAt is null && source.LastPlayed is not null) fields.Add("lastPlayed");
        return fields;
    }

    public static ImmutableArray<ImportedIdentity> Identities(LibraryEntry entry)
        => [.. (entry.Metadata?.References.Where(r => r.Source is "vndb" or "bangumi" or "nextmoe" or "steam")
            .Select(r => new ImportedIdentity(r.Source, r.Id)) ?? [])
            .Concat(entry.MigrationOrigins.Where(o => o.Review is null).SelectMany(o => o.Identities))
            .Where(MigrationLineage.Identity).Distinct()];

    private static bool EmptyHistory(LibraryEntry entry) => entry.TotalPlaySeconds == 0 && entry.ManualPlaytime.IsEmpty
        && entry.Sessions.IsEmpty && entry.PlayCount == 0;

    private static bool HistoryConflict(LibraryEntry entry, ImportGame game)
        => game.TotalSeconds > 0 && entry.EffectivePlaySeconds > 0 && game.TotalSeconds != entry.EffectivePlaySeconds;

    private static void AddLastPlayed(ImmutableArray<string>.Builder fields, ImportGame game, LibraryEntry entry)
    {
        if (!fields.Contains("lastPlayed") && MigrationHistoryDates.LastPlayed(game) is { } sourceLast
            && (entry.LastPlayedAt is null || DateTimeOffset.TryParse(entry.LastPlayedAt, out var targetLast) &&
                sourceLast > targetLast))
            fields.Add("lastPlayed");
    }

    private static bool ReliableProgressIdentity(LibraryEntry target, ImportGame game)
    {
        var ids = Identities(target);
        return !game.Identities.IsEmpty && game.Identities.Any(i => ids.Contains(i))
            && !MigrationReview.ConflictingIds(game, ids) && !MigrationReview.EditionDifference(game, target)
            && !game.Installations.IsEmpty && game.Installations
                .All(i => target.Installations.Any(x => ImportPaths.Key(x.Folder) == ImportPaths.Key(i.Folder)
                && (i.Executable is null || x.Executable is null ||
                    ImportPaths.Key(x.Executable) == ImportPaths.Key(i.Executable))))
            && !target.MigrationOrigins.Any(o => o.Edition is not null && game.Edition is not null &&
                o.Edition != game.Edition);
    }

    private static string Name(string value) => value.Trim().Normalize(NormalizationForm.FormKC).ToUpperInvariant();

    private static Dictionary<K, List<LibraryEntry>> Index<K>(IEnumerable<(K Key, LibraryEntry Entry)> data,
        int maximum = 2) where K : notnull
    {
        var result = new Dictionary<K, List<LibraryEntry>>();
        foreach (var (key, entry) in data)
        {
            if (!result.TryGetValue(key, out var list)) result[key] = list = [];
            if (list.Count < maximum && !list.Any(x => x.Id == entry.Id)) list.Add(entry);
        }
        return result;
    }

    private static HashSet<string> Duplicates(IEnumerable<string> keys)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in keys)
            if (!seen.Add(key)) duplicates.Add(key);
        return duplicates;
    }

    private static HashSet<string> OverlappingPaths(IEnumerable<string> paths)
    {
        var all = paths.ToHashSet(StringComparer.Ordinal);
        var result = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in all)
            for (var slash = path.IndexOf('\\', 3); slash >= 0; slash = path.IndexOf('\\', slash + 1))
                if (all.Contains(path[..slash]))
                {
                    result.Add(path);
                    result.Add(path[..slash]);
                }
        return result;
    }
}
