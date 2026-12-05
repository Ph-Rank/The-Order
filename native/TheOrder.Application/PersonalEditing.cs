using TheOrder.Application;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using TheOrder.Domain;

namespace TheOrder.Application;

public sealed record PersonalValues(string Name, string Status, double? Rating, bool Favorite,
    string Notes, ImmutableArray<string> Categories, ImmutableArray<string> Tags)
{
    public RatingAspects? AspectScores { get; init; }

    public static PersonalValues From(LibraryEntry e) => new(e.Name, e.Status, e.PersonalRating, e.Favorite, e.Notes, e.Categories, e.CustomTags)
        { AspectScores = e.RatingAspects };
    public static double? ParseRating(string input)
    {
        if (input.Length == 0) return null;
        if (!double.TryParse(input, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out var parsed)
            || !double.IsFinite(parsed) || parsed is < 0 or > 10)
            throw new InvalidDataException(UiText.Get("个人评分须为 0 至 10，留空表示未评分。"));
        return parsed;
    }
    public static bool TryParseAspectScores(ReadOnlySpan<string> input, [NotNullWhen(true)] out RatingAspects? aspects)
    {
        aspects = null;
        if (input.Length != RatingAspects.Count) return false;
        Span<int> scores = stackalloc int[RatingAspects.Count];
        for (int i = 0; i < scores.Length; i++)
            if (!int.TryParse(input[i]?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out scores[i]) || scores[i] is < 1 or > 10)
                return false;
        aspects = new(scores[0], scores[1], scores[2], scores[3], scores[4], scores[5], scores[6], scores[7]);
        return true;
    }

    public static Change<RatingAspects?> ParseAspectChange(Change<ImmutableArray<string>> input)
    {
        if (!input.IsSpecified) return default;
        if (!input.Value.IsDefault && input.Value.IsEmpty) return new(true, null);
        if (TryParseAspectScores(input.Value.AsSpan(), out var scores)) return new(true, scores);
        throw new InvalidDataException(UiText.Get("请为八个维度分别填写 1 至 10 的整数。"));
    }

    public bool Matches(PersonalValues other) => Name == other.Name && Status == other.Status && Rating == other.Rating
        && AspectScores == other.AspectScores && Favorite == other.Favorite && Notes == other.Notes
        && Categories.SequenceEqual(other.Categories) && Tags.SequenceEqual(other.Tags);
}
public sealed record PersonalEditToken(Guid Epoch, string Id, Guid Generation, PersonalValues Original);
public sealed record GameDetails(string Id, PersonalValues Personal, string MetadataTitle, string OriginalTitle, string Relationship,
    string Installations, string Playtime, string CoverDescription, PersonalEditToken Token)
{
    public string? CoverKey { get; init; }
    public CoverEditToken? CoverToken { get; init; }
    public string? WorkId { get; init; }
    public string? NextMoeCollectionId { get; init; }
    // Read-only detail projection. These values never participate in a personal edit patch.
    public WorkMetadata? Metadata { get; init; }
    public string? BackdropKey { get; init; }
    public string? BackdropDescription { get; init; }
    public string? LastPlayedAt { get; init; }
    public bool HasPlayHistory { get; init; }
}
public sealed record CoverEditToken(Guid Epoch, string Id, Guid Generation, LocalCover? Original, CoverChoice? Choice, string? WorkId = null);
public sealed record BulkPersonalPatch
{
    public Change<string> Status { get; init; }
    public Change<double?> Rating { get; init; }
    public Change<RatingAspects?> AspectScores { get; init; }
    public Change<bool> Favorite { get; init; }
    public ImmutableArray<string> AddCategories { get; init; } = [];
    public ImmutableArray<string> RemoveCategories { get; init; } = [];
    public ImmutableArray<string> AddTags { get; init; } = [];
    public ImmutableArray<string> RemoveTags { get; init; } = [];
}

public sealed partial class TransactionalLibrary
{
    public Task<GameDetails> DetailsAsync(string id, CancellationToken cancellation = default) => Enqueue(() =>
    {
        var e = Find(id); var personal = PersonalValues.From(e);
        int recordedCount = e.RecordedSessions.Length;
        long seconds = e.EffectivePlaySeconds;
        return Task.FromResult(new GameDetails(e.Id, personal, e.Metadata?.Title ?? UiText.Get("未关联作品资料"), e.Metadata?.OriginalTitle ?? "",
            e.Metadata is null ? UiText.Get("尚未关联目录作品") : UiText.Format($"目录作品 {e.Metadata.Id} · {string.Join(" / ", e.Metadata.Developers)}"),
            e.Installations.IsEmpty ? UiText.Get("愿望条目 · 尚无安装") : string.Join("\n", e.Installations.Select(i => $"{(i.Id == e.PreferredInstallationId ? UiText.Get("首选 · ") : "")}{i.Folder}\n{i.Executable ?? UiText.Get("尚未设置启动程序")}")),
            UiText.Format($"累计 {seconds / 3600} 小时 {seconds % 3600 / 60} 分钟 · {e.PlayCount} 次 · {recordedCount} 条历史记录"),
            e.LocalCover is not null ? UiText.Get("个人本地封面 · 保存在书架资料中") : e.CoverChoice?.WorkId == e.Metadata?.Id && e.CoverChoice is not null ? UiText.Get("个人选择的作品封面") : e.Metadata?.CoverUrl is not null ? UiText.Get("自动推荐封面") : UiText.Get("暂无封面"),
            new(epoch, id, lifecycles[id].Generation, personal)) { WorkId = e.Metadata?.Id, NextMoeCollectionId = CollectionUpdate.NextMoeWorkId(e), Metadata = e.Metadata,
                CoverKey = ImageSourceKeys.For(e), BackdropKey = ArtworkSources.Key(e), BackdropDescription = ArtworkSources.Description(e),
                LastPlayedAt = e.LastPlayedAt, HasPlayHistory = recordedCount > 0 || seconds > 0 || e.PlayCount > 0,
                CoverToken = new(epoch, id, lifecycles[id].Generation, e.LocalCover, e.CoverChoice, e.Metadata?.Id) });
    }, cancellation);

    public Task<CommitResult<LibraryEntry>> SaveLocalCoverAsync(CoverEditToken token, LocalCover? cover, CancellationToken cancellation = default)
        => MutateEntry(token.Id, entry =>
        {
            ValidateCoverToken(token, entry);
            return entry with { LocalCover = cover, CoverChoice = null };
        }, cancellation);

    private void ValidateCoverToken(CoverEditToken token, LibraryEntry entry)
    {
        if (token.Epoch != epoch || token.Generation != lifecycles[entry.Id].Generation || token.Original != entry.LocalCover
            || token.Choice != entry.CoverChoice || token.WorkId != entry.Metadata?.Id) throw new StaleLibraryRequestException();
    }

    // The caller supplies revalidated catalog data, never a URL taken from a View.
    // Personal fields and accounting remain untouched; only the cover part of metadata is refreshed.
    public Task<CommitResult<LibraryEntry>> SaveRemoteCoverAsync(CoverEditToken token, WorkMetadata work, string? coverId,
        CancellationToken cancellation = default, Action? precommit = null) => MutateEntry(token.Id, entry =>
        {
            ValidateCoverToken(token, entry);
            if (entry.Metadata is null || work.Id != token.WorkId) throw new StaleLibraryRequestException();
            work = codec.NormalizeWork(work);
            var selected = coverId is null ? null : work.Covers?.FirstOrDefault(c => c.Id == coverId)
                ?? throw new InvalidDataException(UiText.Get("这张封面已不可用，请重新打开封面选择。"));
            var changed = entry with { LocalCover = null, CoverChoice = selected is null ? null : new(work.Id, selected),
                Metadata = entry.Metadata with { CoverUrl = work.CoverUrl, Covers = work.Covers, FetchedAt = work.FetchedAt } };
            return changed;
        }, cancellation, precommit: precommit);

    public Task<CommitResult<LibraryEntry>> SavePersonalAsync(PersonalEditToken token, PersonalPatch patch, CancellationToken cancellation = default)
        => Mutate(games =>
        {
            if (token.Epoch != epoch || !lifecycles.TryGetValue(token.Id, out var lifecycle) || token.Generation != lifecycle.Generation) throw new StaleLibraryRequestException();
            var e = games[lifecycle.Index];
            if (!token.Original.Matches(PersonalValues.From(e))) throw new StaleLibraryRequestException();
            var changed = ApplyPersonalPatch(e, patch, e.PreferredInstallationId);
            return (games.SetItem(lifecycle.Index, changed), changed);
        }, cancellation);

    private LibraryEntry ApplyPersonalPatch(LibraryEntry entry, PersonalPatch patch, string? preferredInstallationId)
    {
        var changed = ApplyRating(entry, patch.Rating, patch.AspectScores) with
        {
            Name = patch.Name.IsSpecified ? patch.Name.Value : entry.Name, NameIsCustom = patch.Name.IsSpecified ? true : entry.NameIsCustom,
            Status = patch.Status.IsSpecified ? patch.Status.Value : entry.Status,
            Favorite = patch.Favorite.IsSpecified ? patch.Favorite.Value : entry.Favorite, Notes = patch.Notes.IsSpecified ? patch.Notes.Value : entry.Notes,
            Categories = patch.Categories.IsSpecified ? patch.Categories.Value : entry.Categories, CustomTags = patch.Tags.IsSpecified ? patch.Tags.Value : entry.CustomTags,
            PreferredInstallationId = preferredInstallationId
        };
        // Single-entry edit results include the same normalization as the persisted library.
        return codec.Decode(codec.Encode([changed], now()))[0];
    }

    private static LibraryEntry ApplyRating(LibraryEntry entry, Change<double?> legacyRating, Change<RatingAspects?> aspects)
    {
        if (aspects.IsSpecified)
            return entry with { PersonalRating = aspects.Value?.Average, RatingAspects = aspects.Value };
        if (legacyRating.IsSpecified)
            return entry with { PersonalRating = legacyRating.Value, RatingAspects = null };
        return entry;
    }

    // One immutable candidate and one durable transaction, even for 1000 selected games.
    public Task<CommitResult<ImmutableArray<CollectionEdit>>> UpdateBatchAsync(ImmutableArray<string> ids, BulkPersonalPatch patch, CancellationToken cancellation = default)
        => Mutate(games =>
        {
            if (ids.Length is < 1 or > 1000 || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length) throw new InvalidDataException(UiText.Get("批量修改请选择 1 至 1000 个不重复条目。"));
            var template = new LibraryEntry("add", "labels", false, null, [], null, "planned", null, false, patch.AddCategories, patch.AddTags, "", 0, 0, [], now(), null, null, null, new(false, null));
            var normalized = codec.Decode(codec.Encode([template, template with { Id = "remove", Categories = patch.RemoveCategories, CustomTags = patch.RemoveTags }], now()));
            var add = normalized[0]; var remove = normalized[1];
            if (add.Categories.Intersect(remove.Categories).Any() || add.CustomTags.Intersect(remove.CustomTags).Any()) throw new InvalidDataException(UiText.Get("同一分类或标签不能同时添加和移除。"));
            if (!patch.Status.IsSpecified && !patch.Rating.IsSpecified && !patch.AspectScores.IsSpecified && !patch.Favorite.IsSpecified && add.Categories.IsEmpty && remove.Categories.IsEmpty && add.CustomTags.IsEmpty && remove.CustomTags.IsEmpty) throw new InvalidDataException(UiText.Get("请选择至少一项批量修改。"));
            var selected = ids.ToHashSet(StringComparer.Ordinal);
            if (games.Count(e => selected.Contains(e.Id)) != ids.Length) throw new StaleLibraryRequestException();
            ImmutableArray<string> Labels(ImmutableArray<string> original, ImmutableArray<string> additions, ImmutableArray<string> removals)
                => [.. original.Where(s => !removals.Contains(s)).Concat(additions).Distinct(StringComparer.Ordinal)];
            var edits = ImmutableArray.CreateBuilder<CollectionEdit>();
            var candidate = games.Select(entry =>
            {
                if (!selected.Contains(entry.Id)) return entry;
                var updated = ApplyRating(entry, patch.Rating, patch.AspectScores) with
                {
                    Status = patch.Status.IsSpecified ? patch.Status.Value : entry.Status,
                    Favorite = patch.Favorite.IsSpecified ? patch.Favorite.Value : entry.Favorite,
                    Categories = Labels(entry.Categories, add.Categories, remove.Categories),
                    CustomTags = Labels(entry.CustomTags, add.CustomTags, remove.CustomTags)
                };
                var edit = CollectionEdit.From(updated, entry.Status, entry.PersonalRating, entry.RatingAspects);
                if (edit.Fields != CollectionFields.None) edits.Add(edit);
                return updated;
            }).ToImmutableArray();
            return (candidate, edits.ToImmutable());
        }, cancellation);
}
