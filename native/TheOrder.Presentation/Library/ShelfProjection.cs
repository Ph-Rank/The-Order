using System.Collections.Immutable;

namespace TheOrder.Presentation;

public sealed class ShelfItem(GameSummary game) : ObservableState
{
    public GameSummary Game { get; private set; } = game;
    public string Id => Game.Id;
    public ImageAddress? CoverKey => Game.CoverKey;

    internal void UpdateCover(ImageAddress? key)
    {
        Game = Game with { CoverKey = key };
        Changed(nameof(CoverKey));
    }

    public override string ToString() => Game.Name;
}

// One query, two consumers. WinUI keeps stable rows while a cover changes.
// Readers of Items get a point-in-time snapshot, including any cover overrides.
internal sealed class ShelfProjection(ICachedCoverRecommendationSource? cachedCovers)
{
    private const int PreparedLimit = 128;
    private readonly RecentCache<string, ImageAddress?> prepared = new(PreparedLimit);
    private Dictionary<string, ImageAddress?>? updatesDuringRead;
    private ShelfItem[] rows = [];
    private IReadOnlyList<GameSummary>? snapshot;

    public LibraryQueryResult Result { get; private set; } = new([], 0, [], []);
    public IReadOnlyList<ShelfItem> Rows => rows;
    public IReadOnlyList<GameSummary> Items => snapshot ??= Capture();
    public GameSummary? ContinuePlaying => Result.ContinueIndex < 0 ? null : rows[Result.ContinueIndex].Game;

    private IReadOnlyList<GameSummary> Capture()
    {
        // The query already is our snapshot until a row was retained or its cover changed.
        var source = Result.Items;
        for (int i = 0; i < rows.Length; i++)
            if (!ReferenceEquals(rows[i].Game, source[i]))
                return rows.Select(row => row.Game).ToImmutableArray();
        return source;
    }

    public void UpdateCover(string workId, ImageAddress? key)
    {
        if (prepared.TryPeek(workId, out var previous) && key == previous) return;
        prepared.Put(workId, key);
        if (updatesDuringRead is { } latest) latest[workId] = key;

        foreach (var row in rows)
        {
            var game = row.Game;
            if (!game.AutomaticCover || game.CatalogWorkId != workId || game.CoverKey == key) continue;
            snapshot = null;
            row.UpdateCover(key);
        }
    }

    public void Publish(LibraryQueryResult result, Dictionary<string, ImageAddress?>? saved)
    {
        // Only replace changed positions. Replacing a stable list resets scroll and selection.
        var source = result.Items;
        ShelfItem[]? next = rows.Length == source.Length ? null : new ShelfItem[source.Length];
        for (int i = 0; i < source.Length; i++)
        {
            var game = ResolveCover(source[i], saved);
            if (i < rows.Length && rows[i].Game == game)
            {
                if (next is not null) next[i] = rows[i];
            }
            else
            {
                next ??= (ShelfItem[])rows.Clone();
                next[i] = new(game);
            }
        }

        Result = result;
        if (next is null) return;
        rows = next;
        snapshot = null;
    }

    private GameSummary ResolveCover(GameSummary game, Dictionary<string, ImageAddress?>? saved)
    {
        if (!game.AutomaticCover || game.CatalogWorkId is not { } id) return game;
        // A stored null deliberately clears an obsolete cover. A miss keeps it.
        if (!prepared.TryPeek(id, out var key) && (saved is null || !saved.TryGetValue(id, out key))) return game;
        return key == game.CoverKey ? game : game with { CoverKey = key };
    }

    public async Task<Dictionary<string, ImageAddress?>?> ReadSavedCoversAsync(
        ImmutableArray<GameSummary> source, CancellationToken cancellation)
    {
        if (cachedCovers is null) return null;
        var missing = new HashSet<string>(StringComparer.Ordinal);
        var latest = new Dictionary<string, ImageAddress?>(StringComparer.Ordinal);
        foreach (var game in source)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!game.AutomaticCover || game.CatalogWorkId is not { } id) continue;
            if (prepared.TryPeek(id, out var address))
            {
                latest[id] = address;
                continue;
            }
            // Don't reserve a shelf-sized set for just a few distinct misses.
            if (missing.Add(id) && missing.Count == PreparedLimit)
                missing.EnsureCapacity(source.Length);
        }
        if (missing.Count == 0) return null;

        // Keep decisions for this read even if a burst of events evicts them from the bounded cache.
        updatesDuringRead = latest;
        try
        {
            var saved = await cachedCovers.ReadCoversAsync(missing, cancellation);
            foreach (var (id, address) in latest) saved[id] = address;
            return saved;
        }
        finally
        {
            if (updatesDuringRead == latest) updatesDuringRead = null;
        }
    }
}
