namespace TheOrder.Application;

// The entry being edited keeps its identity. Linking it to an already collected
// work folds the other entry into it. Resolve every conflict before removing either entry.
internal static class EntryLink
{
    internal static LibraryEntry Apply(LibraryEntry source, LibraryEntry? target, WorkMetadata work, string? customName)
    {
        if (source.CoverChoice?.WorkId != work.Id) source = source with { CoverChoice = null };

        if (target is not null)
            source = Merge(source, target, work);
        else if (source.Metadata?.Id != work.Id) source = source with { MetadataMix = null };

        var mix = source.MetadataMix is { } previous ? previous with { Base = work } : null;
        return source with
        {
            MetadataMix = mix,
            Metadata = mix is null ? work : MetadataMixing.Compose(mix),
            Name = customName ?? work.Title,
            NameIsCustom = customName is not null
        };
    }

    private static LibraryEntry Merge(LibraryEntry source, LibraryEntry target, WorkMetadata work)
    {
        // Legacy single scores prefer the edited entry. Never discard dimensions
        // to resolve a conflicting score, even if two different sets have the same mean.
        var aspects = source.RatingAspects ?? target.RatingAspects;
        bool differentAspects = source.RatingAspects is not null && target.RatingAspects is not null &&
            source.RatingAspects != target.RatingAspects;
        if (aspects is not null && source.PersonalRating.HasValue && target.PersonalRating.HasValue &&
            (source.PersonalRating != target.PersonalRating || differentAspects))
            throw new InvalidDataException(UiText.Get("两条记录的个人评分不同。请核对两侧评分后再合并。"));

        var history = MergeHistory(source, target);
        bool inheritCover = source.LocalCover is null && source.CoverChoice is null;
        var notes = source.Notes;
        if (target.Notes.Length > 0 && target.Notes != notes)
            notes = notes.Length == 0 ? target.Notes : notes + "\n\n" + target.Notes;

        return source with
        {
            Installations = source.Installations.AddRange(target.Installations),
            PreferredInstallationId = source.PreferredInstallationId ?? target.PreferredInstallationId,
            Categories = [.. source.Categories.Union(target.Categories, StringComparer.Ordinal)],
            CustomTags = [.. source.CustomTags.Union(target.CustomTags, StringComparer.Ordinal)],
            Favorite = source.Favorite || target.Favorite,
            PersonalRating = source.PersonalRating ?? target.PersonalRating,
            RatingAspects = aspects,
            Status = GameProgress.Higher(source.Status, target.Status),
            Notes = notes,
            Sessions = history.Sessions,
            TotalPlaySeconds = history.Seconds,
            PlayCount = history.Count,
            ManualPlaytime = MergeLedger(source.ManualPlaytime, target.ManualPlaytime),
            MigrationOrigins = MigrationLineage.Merge(source.MigrationOrigins, target.MigrationOrigins),
            GuidePaths = [.. source.GuidePaths.Union(target.GuidePaths, StringComparer.OrdinalIgnoreCase)],
            MetadataMix = MetadataMixing.Merge(work, source.MetadataMix, target.MetadataMix),
            CollectionBindings = CollectionBindings.Merge(source.CollectionBindings, target.CollectionBindings),
            LastPlayedAt = string.CompareOrdinal(target.LastPlayedAt, source.LastPlayedAt) > 0
                ? target.LastPlayedAt : source.LastPlayedAt,
            LocalCover = inheritCover ? target.LocalCover : source.LocalCover,
            CoverChoice = inheritCover && target.LocalCover is null && target.CoverChoice?.WorkId == work.Id
                ? target.CoverChoice : source.CoverChoice,
            CoverDisplay = source.CoverDisplay.IsSpecified ? source.CoverDisplay : target.CoverDisplay
        };
    }

    // Older libraries can contain totals with no corresponding sessions. Start
    // from the stored totals and subtract only the overlap we can prove.
    private static (ImmutableArray<PlaySession> Sessions, long Seconds, long Count) MergeHistory(
        LibraryEntry source, LibraryEntry target)
    {
        long seconds = source.TotalPlaySeconds + target.TotalPlaySeconds;
        long count = source.PlayCount + target.PlayCount;
        if (target.Sessions.IsEmpty) return (source.Sessions, seconds, count);

        var sessions = source.Sessions.ToBuilder();
        var indices = new Dictionary<string, int>(sessions.Count, StringComparer.Ordinal);
        for (int i = 0; i < sessions.Count; i++) indices.Add(sessions[i].Id, i);

        foreach (var incoming in target.Sessions)
        {
            if (indices.TryAdd(incoming.Id, sessions.Count))
            {
                sessions.Add(incoming);
                continue;
            }

            int index = indices[incoming.Id];
            var existing = sessions[index];
            if (existing.Native is null && incoming.Native is null)
            {
                if (existing.StartedAt != incoming.StartedAt)
                    throw new InvalidDataException(UiText.Get("游玩记录编号冲突，未合并。"));
                if (existing.Seconds > 0 && incoming.Seconds > 0) count--;
                if (incoming.Seconds > existing.Seconds) sessions[index] = incoming;
            }
            else
            {
                if (existing.Native is not { IsTerminal: true } a || incoming.Native is not { IsTerminal: true } b ||
                    !a.SameLaunch(b) || a.StartedAtUtc != b.StartedAtUtc || a.EndedAtUtc != b.EndedAtUtc ||
                    a.Lifecycle != b.Lifecycle || a.Reason != b.Reason)
                    throw new SessionConflictException(UiText.Get("原生游玩记录冲突，未合并。"));
                count--;
                if (b.Accumulated100ns > a.Accumulated100ns) sessions[index] = incoming;
            }
            seconds -= Math.Min(existing.Seconds, incoming.Seconds);
        }
        return (sessions.ToImmutable(), seconds, count);
    }

    private static ImmutableArray<ManualPlaytime> MergeLedger(
        ImmutableArray<ManualPlaytime> left, ImmutableArray<ManualPlaytime> right)
    {
        if (right.IsEmpty) return left;
        var result = left.ToBuilder();
        var byId = left.ToDictionary(item => item.Id, StringComparer.Ordinal);
        foreach (var item in right)
        {
            if (byId.TryAdd(item.Id, item))
                result.Add(item);
            else if (byId[item.Id] != item) throw new InvalidDataException("人工记录编号冲突，未合并。");
        }
        return result.ToImmutable();
    }
}
