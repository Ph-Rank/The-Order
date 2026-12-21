using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace TheOrder.Application;

public readonly record struct Change<T>(bool IsSpecified, T Value)
{
    public T Or(T unchanged) => IsSpecified ? Value : unchanged;
    public static implicit operator Change<T>(T value) => new(true, value);
}

public sealed record PersonalPatch
{
    public Change<string> Name { get; init; }
    public Change<string> Status { get; init; }
    public Change<double?> Rating { get; init; }
    public Change<RatingAspects?> AspectScores { get; init; }
    public Change<bool> Favorite { get; init; }
    public Change<ImmutableArray<string>> Categories { get; init; }
    public Change<ImmutableArray<string>> Tags { get; init; }
    public Change<string> Notes { get; init; }
    public Change<string?> PreferredInstallationId { get; init; }

    internal LibraryEntry ApplyTo(LibraryEntry entry, string? preferredInstallationId)
    {
        var rating = ResolveRating(entry, Rating, AspectScores);
        return entry with
        {
            Name = Name.Or(entry.Name),
            NameIsCustom = Name.IsSpecified ? true : entry.NameIsCustom,
            Status = Status.Or(entry.Status),
            Favorite = Favorite.Or(entry.Favorite),
            PersonalRating = rating.Score,
            RatingAspects = rating.Aspects,
            Notes = Notes.Or(entry.Notes),
            Categories = Categories.Or(entry.Categories),
            CustomTags = Tags.Or(entry.CustomTags),
            PreferredInstallationId = preferredInstallationId
        };
    }

    // An explicit clear is different from a missing edit. Eight dimensions always win
    // over a simultaneous legacy total, including when clearing the dimensions.
    internal static (double? Score, RatingAspects? Aspects) ResolveRating(LibraryEntry entry,
        Change<double?> total, Change<RatingAspects?> aspects)
    {
        if (aspects.IsSpecified) return (aspects.Value?.Average, aspects.Value);
        if (total.IsSpecified) return (total.Value, null);
        return (entry.PersonalRating, entry.RatingAspects);
    }
}

public readonly record struct PersonalInput(string Name, string Status, string Rating, bool Favorite,
    string Notes, string Categories, string Tags)
{
    public Change<ImmutableArray<string>> AspectScores { get; init; }

    public static PersonalInput From(LibraryEntry entry) => new(entry.Name, entry.Status,
        entry.PersonalRating?.ToString(CultureInfo.CurrentCulture) ?? "", entry.Favorite, entry.Notes,
        string.Join(", ", entry.Categories), string.Join(", ", entry.CustomTags));

    public static double? ParseRating(string input)
    {
        if (input.Length == 0) return null;
        if (!double.TryParse(input, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.CurrentCulture, out var parsed)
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
            if (!int.TryParse(input[i]?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out scores[i]) ||
                scores[i] is < 1 or > 10)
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
}

// The editor, installation view and supplemental tools read one immutable row and version.
// Only compare the fields owned by the particular edit when committing a change.
public sealed record GameDetails(LibraryEntry Entry, EntryVersion Version)
{
    public LibraryEntry Entry { get; } = Entry;
    public string Id => Entry.Id;
    public WorkMetadata? Metadata => Entry.Metadata;
    public string? WorkId => Metadata?.Id;
    public string? CatalogWorkId => CatalogPresentationEntry.WorkIdFor(Entry);
    public string? NextMoeCollectionId => CollectionIdentity.NextMoe(Entry);
    public ImageAddress? CoverKey { get; } = ImageAddress.For(Entry);

    public string Relationship => Metadata is null ? UiText.Get("尚未关联目录作品")
        : UiText.Format($"目录作品 {Metadata.Id} · {string.Join(" / ", Metadata.Developers)}");

    public string CoverDescription => Entry.LocalCover is not null ? UiText.Get("个人本地封面 · 保存在书架资料中")
        : Entry.CoverChoice is { } choice && choice.WorkId == WorkId ? UiText.Get("个人选择的作品封面")
        : Metadata?.CoverUrl is not null ? UiText.Get("自动推荐封面") : UiText.Get("暂无封面");

    public string? BackdropDescription => ArtworkSources.Description(Entry);

    private readonly int recorded = Entry.Sessions.Count(s => s.IsRecorded());
    private readonly long seconds = Entry.EffectivePlaySeconds;

    public string Playtime =>
        UiText.Format($"累计 {seconds / 3600} 小时 {seconds % 3600 / 60} 分钟 · {Entry.PlayCount} 次 · {recorded} 条历史记录");
    public bool HasPlayHistory => recorded > 0 || seconds > 0 || Entry.PlayCount > 0;

    internal bool MatchesPersonal(LibraryEntry current) => ReferenceEquals(Entry, current)
        || Entry.Name == current.Name && Entry.Status == current.Status &&
            Entry.PersonalRating == current.PersonalRating
        && Entry.RatingAspects == current.RatingAspects && Entry.Favorite == current.Favorite &&
            Entry.Notes == current.Notes
        && Entry.Categories.SequenceEqual(current.Categories) && Entry.CustomTags.SequenceEqual(current.CustomTags);
}

public sealed record BulkPersonalPatch
{
    public static BulkPersonalPatch Parse(Change<string> status, Change<bool> favorite, string categoriesText,
        string tagsText, bool remove, string ratingText, Change<ImmutableArray<string>> aspectScores)
    {
        var categories = LibraryText.SplitLabels(categoriesText);
        var tags = LibraryText.SplitLabels(tagsText);
        var rating = PersonalInput.ParseRating(ratingText.Trim());
        return new()
        {
            Status = status,
            Favorite = favorite,
            Rating = new(rating.HasValue, rating),
            AspectScores = PersonalInput.ParseAspectChange(aspectScores),
            AddCategories = remove ? [] : categories,
            RemoveCategories = remove ? categories : [],
            AddTags = remove ? [] : tags,
            RemoveTags = remove ? tags : []
        };
    }

    public Change<string> Status { get; init; }
    public Change<double?> Rating { get; init; }
    public Change<RatingAspects?> AspectScores { get; init; }
    public Change<bool> Favorite { get; init; }
    public ImmutableArray<string> AddCategories { get; init; } = [];
    public ImmutableArray<string> RemoveCategories { get; init; } = [];
    public ImmutableArray<string> AddTags { get; init; } = [];
    public ImmutableArray<string> RemoveTags { get; init; } = [];

    public const int MaxEntries = 1000;
    public static bool SupportsCount(int count) => count is >= 1 and <= MaxEntries;

    // Validate the whole edit once before looking up the selected rows.
    internal BulkPersonalPatch Normalize()
    {
        var addCategories = LibraryText.Labels(AddCategories, "categories");
        var addTags = LibraryText.Labels(AddTags, "customTags");
        var removeCategories = LibraryText.Labels(RemoveCategories, "categories");
        var removeTags = LibraryText.Labels(RemoveTags, "customTags");
        if (addCategories.Intersect(removeCategories).Any() || addTags.Intersect(removeTags).Any())
            throw new InvalidDataException(UiText.Get("同一分类或标签不能同时添加和移除。"));
        if (!Status.IsSpecified && !Rating.IsSpecified && !AspectScores.IsSpecified && !Favorite.IsSpecified &&
            addCategories.IsEmpty && removeCategories.IsEmpty && addTags.IsEmpty && removeTags.IsEmpty)
            throw new InvalidDataException(UiText.Get("请选择至少一项批量修改。"));
        return this with
        {
            AddCategories = addCategories,
            AddTags = addTags,
            RemoveCategories = removeCategories,
            RemoveTags = removeTags
        };
    }

    internal LibraryEntry ApplyTo(LibraryEntry entry)
    {
        var rating = PersonalPatch.ResolveRating(entry, Rating, AspectScores);
        return entry with
        {
            Status = Status.Or(entry.Status),
            Favorite = Favorite.Or(entry.Favorite),
            PersonalRating = rating.Score,
            RatingAspects = rating.Aspects,
            Categories = EditLabels(entry.Categories, AddCategories, RemoveCategories),
            CustomTags = EditLabels(entry.CustomTags, AddTags, RemoveTags)
        };
    }

    private static ImmutableArray<string> EditLabels(ImmutableArray<string> original,
        ImmutableArray<string> additions, ImmutableArray<string> removals) =>
        additions.IsEmpty && removals.IsEmpty ? original
            : [.. original.Where(s => !removals.Contains(s)).Union(additions, StringComparer.Ordinal)];
}
