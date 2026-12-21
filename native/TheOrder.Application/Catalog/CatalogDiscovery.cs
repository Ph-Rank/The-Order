namespace TheOrder.Application;

public enum ReleaseCalendarWindow { Month, Year, Undated }

// Closed set in display order. API keys and scale are invariant, labels are localized on use.
public sealed class DiscoveryRankingSource
{
    public string Key { get; }
    public int? Maximum { get; }
    public string Label { get; }
    private string Badge { get; }

    private DiscoveryRankingSource(string key, int? maximum, string label, string? badge = null)
        => (Key, Maximum, Label, Badge) = (key, maximum, label, badge ?? label);

    public static DiscoveryRankingSource Consensus { get; } = new("consensus", null, "综合榜", "consensus");

    public static ImmutableArray<DiscoveryRankingSource> All { get; } =
    [
        Consensus,
        new("vndb", 10, "VNDB"),
        new("bangumi", 10, "Bangumi"),
        new("erogamescape", 100, "批评空间"),
        new("dlsite", 5, "DLsite"),
        new("howlongtobeat", 100, "HowLongToBeat", "HLTB"),
        new("nextmoe", 10, "NextMoe 评分", "NextMoe")
    ];

    public static string SiteLabel(string key)
    {
        foreach (var source in All)
            if (source.Key == key) return UiText.Get(source.Badge);
        return key;
    }
}

public enum RankingPlatform { Any, Windows, Mac, Switch, PlayStation, Mobile, Linux }

public enum RankingCirculation { Any, Commercial, Doujin }

public enum RankingDuration { Any, Short, Medium, Long }

public enum RankingLanguage { Any, Japanese, Chinese, English }

public sealed record DiscoveryRankingFilters
{
    public int? MinVotes { get; init; }
    public int? MaxVotes { get; init; }
    public int? FromYear { get; init; }
    public int? ThroughYear { get; init; }
    public RankingPlatform Platform { get; init; }
    public RankingCirculation Circulation { get; init; }
    public RankingDuration Duration { get; init; }
    public RankingLanguage Language { get; init; }
    public int? MinSources { get; init; }
    public bool IncludeOtherGames { get; init; }

    public static readonly (int Minimum, int Maximum) Votes = (1, 1_000_000);
    public static readonly (int Minimum, int Maximum) Years = (1900, 2100);
    public static readonly (int Minimum, int Maximum) Sources = (2, 6);

    public bool IsValid =>
        Within(Votes, MinVotes) && Within(Votes, MaxVotes) && !(MinVotes > MaxVotes) &&
        Within(Years, FromYear) && Within(Years, ThroughYear) && !(FromYear > ThroughYear) &&
        Within(Sources, MinSources) &&
        Enum.IsDefined(Platform) && Enum.IsDefined(Circulation) &&
        Enum.IsDefined(Duration) && Enum.IsDefined(Language);

    private static bool Within((int Minimum, int Maximum) limits, int? value) =>
        value is null || value >= limits.Minimum && value <= limits.Maximum;

    public int ActiveCount(bool consensus) => (MinVotes.HasValue || MaxVotes.HasValue ? 1 : 0)
        + (FromYear.HasValue || ThroughYear.HasValue ? 1 : 0)
        + (Platform == RankingPlatform.Any ? 0 : 1) + (Circulation == RankingCirculation.Any ? 0 : 1)
        + (Duration == RankingDuration.Any ? 0 : 1) + (Language == RankingLanguage.Any ? 0 : 1)
        + (consensus && MinSources.HasValue ? 1 : 0) + (IncludeOtherGames ? 1 : 0);
}

public enum DiscoveryNewsLane { All, News, Column }

public enum DiscoveryNewsSource { All, Community, GalgameHihyou, Ymgal }

public sealed record DiscoveryPage<T>(ImmutableArray<T> Items, string? NextCursor);

public sealed record ReleaseCalendarPage(DiscoveryPage<WorkMetadata> Works, DateOnly Today,
    bool? HasPreviousMonth, bool? HasNextMonth);

public sealed record RankedWork(int Rank, WorkMetadata Work, decimal Score, long? Votes)
{
    public ImmutableArray<RankingSiteScore> SiteScores { get; init; } = [];
}

public sealed record RankingSiteScore(string Source, decimal Score);

public sealed record DiscoveryNewsItem(string Id, string Title, string Summary, string Source, string Attribution,
    DateTimeOffset PublishedAt, bool IsColumn, string? BannerUrl, Uri? ArticleUri);

public interface ICatalogDiscovery
{
    Task<ReleaseCalendarPage> CalendarAsync(DateOnly month, ReleaseCalendarWindow window, string? cursor,
        bool showNsfw, CancellationToken cancellation);

    Task<DiscoveryPage<RankedWork>> RankingsAsync(DiscoveryRankingSource source, string? cursor,
        bool showNsfw, CancellationToken cancellation,
        DiscoveryRankingFilters? filters = null);

    Task<DiscoveryPage<DiscoveryNewsItem>> NewsAsync(DiscoveryNewsLane lane, string? cursor,
        bool showNsfw, CancellationToken cancellation,
        DiscoveryNewsSource source = DiscoveryNewsSource.All);
}
