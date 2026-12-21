using System.Collections.ObjectModel;
using System.Globalization;
using TheOrder.Domain;

namespace TheOrder.Presentation;

public enum DiscoverySection { Search, Calendar, Rankings, News }

public sealed record DiscoveryRow(string Id, string Title, ImageAddress? ImageKey, string Leading, string Metadata,
    string Summary = "", string Attribution = "", Uri? ArticleUri = null, string Score = "", string ScoreLabel = "")
{
    public DateOnly? ReleaseDay { get; init; }
    public string[] SiteRatings { get; init; } = [];
    // Array equality in record equality is referential. Retain the original
    // row on a refresh if only the array instance changed.
    internal static readonly IEqualityComparer<DiscoveryRow> ByContent = EqualityComparer<DiscoveryRow>.Create(
        (a, b) => ReferenceEquals(a, b) || a is not null && b is not null && (a with
        {
            SiteRatings = b.SiteRatings
        }) == b
            && a.SiteRatings.SequenceEqual(b.SiteRatings), row => StringComparer.Ordinal.GetHashCode(row.Id));

    public bool HasImage => ImageKey is not null;
    public bool HasMetadata => Metadata.Length != 0;
    public bool HasSummary => Summary.Length != 0;
    public bool HasScoreLabel => ScoreLabel.Length != 0;
    public bool IsArticle => Attribution.Length != 0;
    public bool HasArticleLink => ArticleUri is not null;
    public bool HasSiteRatings => SiteRatings.Length != 0;
    public string AccessibleName => string.Join("，", new[]
    {
        Leading,
        Title,
        Metadata,
        (ScoreLabel + " " + Score).Trim()
    }.Where(value => value.Length != 0));
}

public sealed class DiscoveryFeedViewModel(ICatalogDiscovery catalog, CatalogBrowsePolicy policy,
    OnlineAuthContext auth) : ObservableState
{
    private static Dictionary<DiscoverySection, FeedState> EmptyFeeds() =>
        Enum.GetValues<DiscoverySection>().ToDictionary(section => section, _ => new FeedState());

    private Dictionary<DiscoverySection, FeedState> feeds = EmptyFeeds();
    private (CatalogBrowseScope Policy, long Auth) scope = (policy.Capture(), auth.Generation);

    private FeedState ActiveFeed => feeds[Section];
    private FeedState CalendarFeed => feeds[DiscoverySection.Calendar];
    public ObservableCollection<DiscoveryRow> Items => ActiveFeed.Results.Items;
    public DiscoverySection Section { get; private set; }
    public ReleaseCalendarWindow CalendarWindow { get; private set; }
    public DiscoveryRankingSource RankingSource { get; private set; } = DiscoveryRankingSource.Consensus;
    public DiscoveryRankingFilters RankingFilters { get; private set; } = new();
    public DiscoveryNewsLane NewsLane { get; private set; }
    public DiscoveryNewsSource NewsSource { get; private set; }
    public DateOnly Today { get; private set; } = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(9));
    public DateOnly Month { get; private set; } = MonthStart(DateOnly.FromDateTime(DateTime.UtcNow.AddHours(9)));
    public string Message => ActiveFeed.Message;
    public bool Failed => ActiveFeed.Failed;
    public bool Busy => ActiveFeed.Request.Pending;
    public string? PaginationCursor => ActiveFeed.Cursor;
    public bool CanLoadMore => !Busy && PaginationCursor is not null;
    public bool LoadingMore => Busy && ActiveFeed.LoadingMore;

    public Task SelectAsync(DiscoverySection section)
    {
        InvalidateIfStale();
        if (Section != section)
        {
            Section = section;
            NotifyAll();
        }
        return EnsureLoadedAsync();
    }

    public Task SelectCalendarWindowAsync(ReleaseCalendarWindow window)
    {
        if (CalendarWindow == window) return Task.CompletedTask;
        CalendarWindow = window;
        return ChangeFilterAsync(DiscoverySection.Calendar);
    }

    public Task SelectRankingSourceAsync(DiscoveryRankingSource source)
    {
        if (RankingSource == source) return Task.CompletedTask;
        RankingSource = source;
        return ChangeFilterAsync(DiscoverySection.Rankings);
    }

    public Task SelectRankingFiltersAsync(DiscoveryRankingFilters filters)
    {
        if (RankingFilters == filters || !filters.IsValid) return Task.CompletedTask;
        RankingFilters = filters;
        return ChangeFilterAsync(DiscoverySection.Rankings);
    }

    public Task SelectNewsLaneAsync(DiscoveryNewsLane lane)
    {
        if (NewsLane == lane) return Task.CompletedTask;
        NewsLane = lane;
        return ChangeFilterAsync(DiscoverySection.News);
    }

    public Task SelectNewsSourceAsync(DiscoveryNewsSource source)
    {
        if (NewsSource == source) return Task.CompletedTask;
        NewsSource = source;
        return ChangeFilterAsync(DiscoverySection.News);
    }

    public bool CanStep(int direction) => direction is -1 or 1 && (CalendarWindow switch
    {
        ReleaseCalendarWindow.Month => direction < 0
            ? CalendarFeed.HasPreviousMonth != false && Month > DateOnly.MinValue
            : CalendarFeed.HasNextMonth != false && Month < new DateOnly(9999, 12, 1),
        ReleaseCalendarWindow.Year => direction < 0 ? Month.Year > 1 : Month.Year < 9999,
        _ => false
    });

    public Task StepAsync(int direction)
    {
        if (!CanStep(direction)) return Task.CompletedTask;
        Month = Month.AddMonths(CalendarWindow == ReleaseCalendarWindow.Year ? direction * 12 : direction);
        return ChangeFilterAsync(DiscoverySection.Calendar);
    }

    public Task ReturnToCurrentMonthAsync()
    {
        var currentMonth = MonthStart(Today);
        if (Month == currentMonth) return Task.CompletedTask;
        Month = currentMonth;
        return ChangeFilterAsync(DiscoverySection.Calendar);
    }

    private Task ChangeFilterAsync(DiscoverySection section)
    {
        var previous = feeds[section];
        feeds[section] = new();
        previous.Retire();
        if (Section != section) return Task.CompletedTask;
        NotifyAll();
        return EnsureLoadedAsync();
    }

    public void Cancel()
    {
        var wasBusy = Busy;
        foreach (var feed in feeds.Values) feed.Request.Cancel();
        if (wasBusy) NotifyAll();
    }

    public void InvalidateIfStale()
    {
        var current = (policy.Capture(), auth.Generation);
        if (scope == current) return;
        // Publish the whole new scope first. Clearing even one bound collection
        // can synchronously ask a different feed to load its next page.
        var previous = feeds;
        feeds = EmptyFeeds();
        scope = current;
        foreach (var feed in previous.Values) feed.Retire();
        NotifyAll();
    }

    public void ReportLinkFailure()
    {
        feeds[DiscoverySection.News].Message = UiText.Get("链接未能打开。");
        if (Section == DiscoverySection.News) NotifyAll();
    }

    private enum Load { First, Refresh, Next }

    public Task EnsureLoadedAsync() => LoadAsync(Load.First);
    public Task ReloadAsync() => LoadAsync(Load.Refresh);
    public Task LoadMoreAsync() => LoadAsync(Load.Next);

    private Task LoadAsync(Load intent)
    {
        InvalidateIfStale();
        var section = Section;
        var feed = ActiveFeed;
        if (section == DiscoverySection.Search || Busy
            || intent == Load.First && (feed.Loaded || feed.Failed)
            || intent == Load.Next && feed.Cursor is null)
            return Task.CompletedTask;
        var next = intent == Load.Next ? feed.Cursor : null;
        return feed.Request.RunAsync(async token =>
        {
            feed.LoadingMore = next is not null;
            feed.Failed = false;
            feed.Message = "";
            NotifyAll();
            if (token.IsCancellationRequested || !Current()) return;
            var page = await FetchAsync(section, next, token);
            if (token.IsCancellationRequested || !Current()) return;

            var results = feed.Results;
            results.Publish(page.Rows, next is not null, page.Next, token);
            if (!Current()) return;
            if (page.Calendar is { } calendar)
            {
                Today = calendar.Today;
                feed.HasPreviousMonth = calendar.HasPreviousMonth;
                feed.HasNextMonth = calendar.HasNextMonth;
            }
            feed.Loaded = true;
            if (page.Next is not null && feed.Cursor is null)
                feed.Message = UiText.Get(results.Full ? "已达到浏览上限。" : "分页标记重复，已停止加载。");
            else if (results.Items.Count == 0)
                feed.Message = UiText.Get(feed.Cursor is null ? "这个分类暂无内容。" : "本页没有符合当前条件的条目。");
        }, error =>
        {
            if (!Current())
            {
                InvalidateIfStale();
                return;
            }
            if (error is not null and not OperationCanceledException)
            {
                feed.Failed = true;
                feed.Message = error is OnlineException online ? online.Message : UiText.Get("读取未完成，请重试。");
            }
            if (Section == section) NotifyAll();
        });
    }

    private sealed class FeedState
    {
        public CatalogRows<DiscoveryRow> Results { get; } = new(500, row => row.Id, DiscoveryRow.ByContent);
        public PageRequest Request { get; } = new();
        public string? Cursor => Results.Full ? null : Results.Next;
        public string Message = "";
        public bool Loaded, LoadingMore, Failed;
        public bool? HasPreviousMonth, HasNextMonth;

        public void Retire()
        {
            Request.Cancel();
            Results.Retire();
        }
    }

    private bool Current() => scope == (policy.Capture(), auth.Generation);
    private static DateOnly MonthStart(DateOnly date) => new(date.Year, date.Month, 1);

    // Defer projection until the response is still valid for its own feed.
    private async Task<(IEnumerable<DiscoveryRow> Rows, string? Next, ReleaseCalendarPage? Calendar)> FetchAsync(
        DiscoverySection section, string? next, CancellationToken cancellation)
    {
        var showNsfw = scope.Policy.ShowNsfw;
        switch (section)
        {
            case DiscoverySection.Calendar:
                var calendar = await catalog.CalendarAsync(Month, CalendarWindow, next, showNsfw, cancellation);
                return (calendar.Works.Items.Select(CalendarRow),
                    calendar.Works.NextCursor, calendar);
            case DiscoverySection.Rankings:
                var source = RankingSource;
                var ranking = await catalog.RankingsAsync(source, next, showNsfw, cancellation, RankingFilters);
                return (ranking.Items.Select(work => RankRow(work, source)), ranking.NextCursor, null);
            case DiscoverySection.News:
                var news = await catalog.NewsAsync(NewsLane, next, showNsfw, cancellation, NewsSource);
                return (news.Items.Select(NewsRow), news.NextCursor, null);
            default: throw new InvalidOperationException();
        }
    }

    private DiscoveryRow WorkRow(WorkMetadata work, string leading, string metadata) =>
        // The response time changes on every refresh. Covers in these feeds
        // use the URL-addressed artwork cache and only change with that URL.
        new(work.Id, CatalogLanguage.Title(work), ImageAddress.Remote(work.CoverUrl, "discovery"), leading, metadata);

    private DiscoveryRow CalendarRow(WorkMetadata work)
    {
        var validDate = TryReleaseDate(work, out var date);
        var label = (validDate ? work.ReleaseDatePrecision : null) switch
        {
            "day" => UiText.Format($"{date.Month}月{date.Day}日"),
            "month" => UiText.Format($"{date.Month}月 · 待定"),
            "year" => UiText.Format($"{date.Year}年 · 待定"),
            _ => UiText.Get("日期未定")
        };
        return WorkRow(work, label, string.Join(" · ", work.Developers)) with
        {
            ReleaseDay = validDate && work.ReleaseDatePrecision == "day" ? date : null
        };
    }

    private static bool TryReleaseDate(WorkMetadata work, out DateOnly date) =>
        DateOnly.TryParseExact(work.ReleaseDate, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out date);

    private DiscoveryRow RankRow(RankedWork work, DiscoveryRankingSource source)
    {
        var score = work.Score.ToString("0.00", CultureInfo.CurrentCulture);
        var votes = work.Votes is { } count ? UiText.Format($"{count:N0} 条评分") : "";
        var year = TryReleaseDate(work.Work, out var date) ? date.Year.ToString(CultureInfo.CurrentCulture) : "";
        var metadata = string.Join(" · ", work.Work.Developers.Append(year).Append(votes)
            .Where(text => text.Length > 0));
        return WorkRow(work.Work, $"{work.Rank}", metadata) with
        {
            Score = score,
            ScoreLabel = source.Maximum is { } limit ? $"/ {limit}" : UiText.Get("综合分"),
            SiteRatings = work.SiteScores
                .Select(site => $"{DiscoveryRankingSource.SiteLabel(site.Source)} {site.Score:0.##}").ToArray()
        };
    }

    private DiscoveryRow NewsRow(DiscoveryNewsItem item)
    {
        var lane = UiText.Get(item.IsColumn ? "专栏" : "资讯");
        return new(item.Id, item.Title, ImageAddress.Remote(item.BannerUrl, item.PublishedAt.ToString("O")), lane,
            $"{item.Source} · {item.PublishedAt.ToLocalTime():yyyy-MM-dd}", item.Summary,
            item.Attribution, item.ArticleUri);
    }
}
