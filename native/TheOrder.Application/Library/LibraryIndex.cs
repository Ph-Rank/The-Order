using System.Runtime.InteropServices;

namespace TheOrder.Application;

// A search index belongs to one immutable snapshot. Only the same entry
// instance may reuse a row. The UI consumes these same view and sort choices.
public sealed class LibraryIndex
{
    // Declaration order is the menu order and the per-snapshot cache slot.
    // Only string keys cross the saved preferences boundary.
    private sealed record Item(GameSummary Summary, string SearchText, string[]? SeparateFields,
        ImmutableArray<string> Categories,
        ImmutableArray<string> Tags, bool Unmatched, bool Unconfigured, string Added, string Developer);

    private static readonly (LibraryChoice Choice, Func<Item, Item, IClientTextRules, int> Compare)[] Sorts =
    [
        (new("added", "最近添加"), (a, b, _) => string.CompareOrdinal(b.Added, a.Added)),
        (new("recent", "最近游玩"), (a, b, _) => string.CompareOrdinal(b.Summary.LastPlayedAt ?? "",
            a.Summary.LastPlayedAt ?? "")),
        (new("name", "名称"), (_, _, _) => 0), // Name and id break ties in every order.
        (new("rating", "我的评分"), (a, b, _) => (b.Summary.Rating ?? -1).CompareTo(a.Summary.Rating ?? -1)),
        (new("playtime", "游玩时长"), (a, b, _) => b.Summary.PlaySeconds.CompareTo(a.Summary.PlaySeconds)),
        (new("developer", "制作社团"), (a, b, rules) => a.Developer.Length == 0 || b.Developer.Length == 0
            ? (a.Developer.Length == 0).CompareTo(b.Developer.Length == 0)
            : rules.CompareNames(a.Developer, b.Developer))
    ];
    private static readonly (LibraryChoice Choice, Predicate<Item>? Include)[] Views =
    [
        (new("all", "全部作品"), null),
        (new("local", "本地游戏"), item => item.Summary.InstallationCount > 0),
        (new("wishlist", "愿望单"), item => item.Summary.InstallationCount == 0),
        (new("unmatched", "缺资料"), item => item.Unmatched),
        (new("unconfigured", "待设启动程序"), item => item.Unconfigured)
    ];

    public static IReadOnlyList<LibraryChoice> SortOptions { get; } = [.. Sorts.Select(x => x.Choice)];
    public static IReadOnlyList<LibraryChoice> ViewOptions { get; } = [.. Views.Select(x => x.Choice)];

    private readonly ImmutableArray<Item> items;
    private readonly Dictionary<string, Guid> folderById = new(StringComparer.Ordinal);
    private readonly ILookup<Guid, ShelfFolder> children;

    // Cache only full orders. Sparse first searches pay only for their matches.
    private sealed record Order(ImmutableArray<Item> Rows, LibraryQueryResult All);

    private readonly Order?[] orders = new Order?[Sorts.Length];
    private readonly ImmutableArray<string> categories, tags;
    private readonly IClientTextRules text;

    internal LibrarySnapshot Source { get; }

    internal LibraryIndex(LibrarySnapshot source, LibraryIndex? previous, IClientTextRules text,
        CancellationToken cancellation)
    {
        Source = source;
        var entries = source.Entries;
        children = source.Folders.ToLookup(f => f.ParentId);
        foreach (var folder in source.Folders)
            foreach (var id in folder.GameIds) folderById.Add(id, folder.Id);
        this.text = text;
        var built = ImmutableArray.CreateBuilder<Item>(entries.Length);
        var allCategories = new HashSet<string>(StringComparer.Ordinal);
        var allTags = new HashSet<string>(StringComparer.Ordinal);
        // Reuse common categories, tags and developer names during construction only.
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        var fields = new List<string>();
        void AddLabels(ImmutableArray<string> values)
        {
            foreach (var value in values)
            {
                if (!labels.TryGetValue(value, out var key))
                    labels[value] = key = text.NormalizeSearch(value);
                fields.Add(key);
            }
        }
        for (int i = 0; i < entries.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            // IDs locate moved rows, but only the same immutable entry can be reused.
            var entry = entries[i];
            var item = previous?.Reusable(entry, i) ?? Build(entry);
            built.Add(item);
            foreach (var category in item.Categories) allCategories.Add(category);
            foreach (var tag in item.Tags) allTags.Add(tag);
        }
        items = built.MoveToImmutable();
        var comparer = Comparer<string>.Create(text.CompareNames);
        categories = [.. allCategories.Order(comparer)];
        tags = [.. allTags.Order(comparer)];

        Item Build(LibraryEntry e)
        {
            var combinedTags = e.CustomTags.AddRange(e.Metadata?.Tags ?? []);
            fields.Clear();
            fields.Add(text.NormalizeSearch(e.Name));
            if (e.Metadata is { } work)
            {
                if (work.Title != e.Name) fields.Add(text.NormalizeSearch(work.Title));
                fields.Add(text.NormalizeSearch(work.OriginalTitle));
                foreach (var alias in work.Aliases) fields.Add(text.NormalizeSearch(alias));
                AddLabels(work.Developers);
            }
            AddLabels(e.Categories);
            AddLabels(combinedTags);
            foreach (var install in e.Installations) fields.Add(text.NormalizeSearch(install.Folder));
            // Keep boundaries explicit when custom rules preserve the separator.
            bool separate = fields.Exists(static value => value.Contains('\0'));
            var preferred = LaunchSelection.Preferred(e.Installations, e.PreferredInstallationId);
            var seconds = e.EffectivePlaySeconds;
            var badges = e.Categories.Length >= 4 ? e.Categories : e.Categories.AddRange(e.CustomTags);
            var summary = new GameSummary(e.Id, e.Name, e.Status, e.PersonalRating, e.Favorite,
                string.Join(" · ", badges.AsSpan(0, Math.Min(badges.Length, 4))), e.Installations.Length, seconds)
            {
                CoverKey = ImageAddress.For(e),
                HasLocalCover = e.LocalCover is not null,
                CatalogWorkId = CatalogPresentationEntry.WorkIdFor(e),
                AutomaticCover = e.LocalCover is null
                    && (e.CoverChoice is null || e.CoverChoice.WorkId != e.Metadata?.Id),
                LastPlayedAt = e.LastPlayedAt,
                HasPlayHistory = seconds > 0 || e.PlayCount > 0 || e.HasRecordedSessions()
            };
            return new(summary, separate ? "" : string.Join('\0', fields), separate ? fields.ToArray() : null,
                e.Categories, combinedTags,
                e.Installations.Length > 0 && string.IsNullOrEmpty(e.Metadata?.CoverUrl),
                e.Installations.Length > 0 && (preferred?.Executable is null ||
                    !LaunchFileRules.IsLaunchFile(preferred.Executable)), e.AddedAt,
                e.Metadata?.Developers.FirstOrDefault(static s => !string.IsNullOrWhiteSpace(s))?.Trim() ?? "");
        }
    }

    private Item? Reusable(LibraryEntry entry, int hint)
    {
        int old = Source.IndexOf(entry.Id, hint);
        return old >= 0 && ReferenceEquals(Source.Entries[old], entry) ? items[old] : null;
    }

    internal LibraryQueryResult Query(LibraryQuery query, CancellationToken cancellation)
    {
        var terms = text.QueryTerms(query.Text);
        bool containsSeparator = terms.Any(static term => term.Contains('\0'));
        double? minimum = query.MinimumRating();
        int slot = Math.Max(0, LibraryChoice.IndexOf(SortOptions, query.Sort));
        var compare = Sorts[slot].Compare;
        int view = Math.Max(0, LibraryChoice.IndexOf(ViewOptions, query.View));
        var include = Views[view].Include;
        var cached = Volatile.Read(ref orders[slot]);
        var noFilters = terms.IsEmpty && include is null && query.Status == "all"
            && !query.Favorites && query.Category.Length == 0 && query.Tag.Length == 0 && minimum is null;
        var browsing = noFilters && !query.IncludeSubfolders;
        // Expanding or searching the root is a whole-library query and can reuse the full sort order.
        var path = Source.Folders.IsEmpty || (query.ShelfPath == Guid.Empty && !browsing) ? null : query.ShelfPath;
        var folder = path.HasValue && path != Guid.Empty ? Source.Folders.FirstOrDefault(f => f.Id == path) : null;
        var directory = folder?.Id ?? Guid.Empty;
        var unfiltered = path == null && noFilters;
        var subtree = folder != null && children.Contains(directory) ? ShelfFolder.Subtree(children, directory) : null;
        var total = path == null ? items.Length : folder?.GameIds.Length ?? items.Length - folderById.Count;
        if (!browsing && folder != null && subtree != null)
            total = Source.Folders.Where(f => subtree.Contains(f.Id)).Sum(f => f.GameIds.Length);
        if (cached is not null && unfiltered)
        {
            cancellation.ThrowIfCancellationRequested();
            return cached.All;
        }
        bool tiedRows = false;
        var result = unfiltered
            ? ImmutableArray.CreateBuilder<Item>(items.Length)
            : ImmutableArray.CreateBuilder<Item>();
        var statusCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in (cached?.Rows ?? items).AsSpan())
        {
            cancellation.ThrowIfCancellationRequested();
            var s = item.Summary;
            var location = path.HasValue ? folderById.GetValueOrDefault(s.Id) : Guid.Empty;
            if (folder != null && location != directory && subtree?.Contains(location) != true) continue;
            if (include is not null && !include(item)) continue;
            if (query.Favorites && !s.Favorite || query.Category.Length > 0 && !item.Categories.Contains(query.Category)
                || query.Tag.Length > 0 && !item.Tags.Contains(query.Tag) ||
                minimum.HasValue && (!s.Rating.HasValue || s.Rating.Value < minimum.Value))
                continue;
            if (!terms.IsEmpty && !Matches(item, terms, containsSeparator)) continue;
            // Facets reflect every filter except the active status itself.
            CollectionsMarshal.GetValueRefOrAddDefault(statusCounts, s.Status, out _)++;
            // Browsing shows direct children. Facets and explicit searches include the entire subtree.
            if (browsing && location != directory) continue;
            if (query.Status == "all" || query.Status == s.Status) result.Add(item);
        }
        if (cached is null) result.Sort(Compare);
        cancellation.ThrowIfCancellationRequested();
        if (path == null && cached is not null && result.Count == items.Length) return cached.All;
        var answer = new LibraryQueryResult([.. result.Select(i => i.Summary)], total, categories, tags)
        {
            StatusCounts = statusCounts.ToImmutableDictionary(StringComparer.Ordinal),
            CurrentFolder = folder,
            HasSubfolders = children.Contains(directory),
            VisibleFolders = path.HasValue && browsing ? [.. children[directory]] : []
        };
        if (path == null && result.Count == items.Length && !tiedRows)
            Volatile.Write(ref orders[slot], new Order(result.DrainToImmutable(), answer));
        return answer;

        int Compare(Item a, Item b)
        {
            int order = compare(a, b, text);
            if (order == 0) order = text.CompareNames(a.Summary.Name, b.Summary.Name);
            if (order != 0) return order;
            int ids = text.CompareIds(a.Summary.Id, b.Summary.Id);
            // Distinct rows comparing equal make a filtered full order unsafe: Array.Sort
            // is unstable. Comparisons of the pivot with itself do not indicate a tie.
            if (ids == 0 && !ReferenceEquals(a, b)) tiedRows = true;
            return ids;
        }
    }

    private static bool Matches(Item item, ImmutableArray<string> terms, bool containsSeparator)
    {
        if (item.SeparateFields is { } fields)
        {
            foreach (var term in terms)
                if (!Array.Exists(fields, field => field.Contains(term, StringComparison.Ordinal)))
                    return false;
            return true;
        }
        if (containsSeparator) return false;
        foreach (var term in terms)
            if (!item.SearchText.Contains(term, StringComparison.Ordinal)) return false;
        return true;
    }
}
