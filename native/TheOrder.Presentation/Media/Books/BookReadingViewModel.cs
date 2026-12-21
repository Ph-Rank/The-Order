namespace TheOrder.Presentation;

// Owns only a view of provider links. User confirmations continue to belong to
// the existing identity store; no external address is requested or persisted here.
public sealed class BookReadingViewModel(IAniListDetailsReader aniListReader,
    IBangumiSubjectDetailsReader bangumiReader,
    IBookOutletSupplementReader? supplements = null)
    : ObservableState, IDisposable
{
    private readonly PageRequest pendingPage = new();
    private bool complete;
    private string? key;
    private AniListDetails? aniList;
    private BangumiSubjectDetails? bangumi;
    private BookLinkSupplement? supplement;

    public BookSource? Source { get; private set; }
    public BookOutletSet Outlets { get; private set; } = new([], []);
    public bool Expanded { get; private set; }
    public bool Busy => pendingPage.Pending;
    public bool CanLoad => pendingPage.Idle && Source is not null;
    public string Message { get; private set; } = "";
    public long Version => pendingPage.Version;

    // The host supplies AniList only for this exact ID or an established root
    // bridge. A related volume never inherits the root's AniList identity.
    public void SetSource(BookSource? source, AniListDetails? details, BangumiSubjectDetails? subject)
    {
        if (pendingPage.Closed) return;
        if (source is not { IsValid: true })
        {
            Deactivate();
            return;
        }
        if (details is not null && (details.Media.Kind != AniListMediaKind.Manga || !AniListValidation.Details(details)
            || source.Identity.Provider == "AniList" && source.Identity.Id != details.Media.Id
                .ToString(System.Globalization.CultureInfo.InvariantCulture)
            || source.Identity.Provider == "Bangumi" &&
                source.Identity.Level is BookEntityLevel.Volume or BookEntityLevel.Publication
            || BookOutlets.Medium(source.Format) is { Length: > 0 } medium &&
                medium != BookOutlets.Medium(details.Media.Format)))
            throw new InvalidDataException("阅读入口的作品类型或层级不一致。");
        if (subject is not null && (subject.Kind != BangumiRelationKind.Book || source.Identity.Provider != "Bangumi"
            || source.Identity.Id != subject.Id ||
            !BangumiSubjectDetailsService.Valid(subject.Id, subject.Kind, subject)))
            throw new InvalidDataException("阅读入口的书籍编号不一致。");
        var next = source.Fingerprint + ":" + details?.Media.Id + ":" + subject?.Id;
        if (key == next)
        {
            bool changed = false;
            if (details is { HasBookLinkMetadata: true } && !ReferenceEquals(details, aniList)
                && (aniList is null || details.FetchedAtUtc >= aniList.FetchedAtUtc))
            {
                aniList = details;
                changed = true;
            }
            if (subject?.BookFacts is { HasExternalLinkMetadata: true } && !ReferenceEquals(subject, bangumi)
                && (bangumi is null || subject.FetchedAtUtc >= bangumi.FetchedAtUtc))
            {
                bangumi = subject;
                changed = true;
            }
            if (changed)
            {
                Rebuild();
                Changed(null);
            }
            return;
        }
        if (!pendingPage.Cancel()) return;
        key = next;
        Source = source;
        aniList = details;
        bangumi = subject;
        supplement = null;
        Expanded = complete = false;
        Message = "";
        Rebuild();
        Changed(null);
    }

    public Task ExpandAsync(bool refresh = false)
    {
        if (pendingPage.Closed || Source is null) return Task.CompletedTask;
        Expanded = true;
        Changed(null);
        return !Expanded || !pendingPage.Idle || Source is null || complete && !refresh
            ? Task.CompletedTask
            : LoadAsync(refresh);
    }

    private Task LoadAsync(bool refresh)
        => pendingPage.RunAsync(async token =>
        {
            Message = "读取阅读与购买入口…";
            NotifyReading(token);
            var warnings = new List<string>();
            bool failed = false;
            if (aniList is { } original && (refresh || !original.HasBookLinkMetadata))
            {
                try
                {
                    var result = await aniListReader.LoadAsync(original.Media.Id, AniListMediaKind.Manga,
                        true, 1, token);
                    token.ThrowIfCancellationRequested();
                    if (result.Details.Media.Id != original.Media.Id ||
                        result.Details.Media.Kind != AniListMediaKind.Manga
                        || result.Details.Media.Format != original.Media.Format ||
                        !AniListValidation.Details(result.Details))
                        throw new InvalidDataException("作品类型发生变化，未使用新入口。");
                    aniList = result.Details;
                    Rebuild();
                    if (result.Warning is { Length: > 0 } warning) warnings.Add(warning);
                    if (!aniList.HasBookLinkMetadata)
                    {
                        warnings.Add("尚未取得新的入口字段，可稍后刷新。");
                        failed = true;
                    }
                    Changed(null);
                }
                catch (Exception error) when (error is AniListException or IOException or
                    UnauthorizedAccessException or InvalidDataException)
                {
                    token.ThrowIfCancellationRequested();
                    failed = true;
                    warnings.Add(error is InvalidDataException ? "作品类型或编号发生变化，保留原入口。" : "AniList 暂时无法更新，保留已有资料。");
                }
            }
            token.ThrowIfCancellationRequested();
            if (bangumi is { } originalBg && (refresh || originalBg.BookFacts?.HasExternalLinkMetadata != true))
            {
                try
                {
                    var result = await bangumiReader.LoadAsync(originalBg.Id, BangumiRelationKind.Book, true, token);
                    token.ThrowIfCancellationRequested();
                    var updated = result.Details;
                    var before = BookSource.From(originalBg);
                    var after = BookSource.From(updated);
                    if (after.Identity != before.Identity ||
                        BookOutlets.Medium(after.Format) != BookOutlets.Medium(before.Format)
                        || !after.Isbns.SequenceEqual(before.Isbns))
                        throw new InvalidDataException("书籍身份发生变化，未使用新入口。");
                    bangumi = updated;
                    Rebuild();
                    if (result.Warning is { Length: > 0 } warning) warnings.Add(warning);
                    Changed(null);
                }
                catch (Exception error) when (error is BangumiRelationsException or IOException or
                    UnauthorizedAccessException or InvalidDataException)
                {
                    token.ThrowIfCancellationRequested();
                    failed = true;
                    warnings.Add(error is InvalidDataException ? "卷册或出版身份发生变化，保留原入口。" : "Bangumi 暂时无法更新，保留已有资料。");
                }
            }
            token.ThrowIfCancellationRequested();
            if (aniList?.Media is { Format: "MANGA" or "ONE_SHOT" } manga && supplements is not null)
            {
                try
                {
                    var result = await supplements.LoadBookLinksAsync(manga, refresh, token);
                    token.ThrowIfCancellationRequested();
                    if (!result.Value.Matches(manga)) throw new InvalidDataException();
                    supplement = result.Value;
                    Rebuild();
                    if (result.Warning is { Length: > 0 } warning)
                    {
                        warnings.Add(warning);
                        failed = true;
                    }
                    Changed(null);
                }
                catch (Exception error) when (error is AniListException or IOException or
                    UnauthorizedAccessException or InvalidDataException)
                {
                    token.ThrowIfCancellationRequested();
                    failed = true;
                    warnings.Add("补充来源暂时无法更新，已有入口仍可使用。");
                }
            }
            token.ThrowIfCancellationRequested();
            complete = !failed;
            Message = string.Join(" ", warnings.Distinct());
        }, error =>
        {
            if (error is not null)
                Message = error is OperationCanceledException ? "已取消读取，已有入口仍保留。" : "阅读入口暂时无法更新，已有入口仍保留。";
            Changed(null);
        }, handles: static _ => false);

    private void Rebuild()
    {
        var values = new List<BookOutletSet>();
        if (aniList is not null) values.Add(BookOutlets.FromAniList(aniList));
        if (bangumi is not null) values.Add(BookOutlets.FromBangumi(bangumi));
        // A same-ID metadata refresh can still change a corroborating external
        // identifier. Recheck the assertion on every rebuild, not just arrival.
        if (supplement is not null && aniList is not null && supplement.Matches(aniList.Media))
            values.Add(supplement.Outlets());
        Outlets = values.Count == 1 ? values[0]
            : new(BookOutlets.Merge(values.SelectMany(x => x.Links)), values.SelectMany(x => x.Excluded).ToArray());
    }

    public void Collapse()
    {
        Expanded = false;
        if (Busy) Cancel();
        else Changed(null);
    }

    public void Cancel()
    {
        var busy = Busy;
        if (!pendingPage.Cancel()) return;
        if (busy)
        {
            complete = false;
            Message = "已取消读取，已有入口仍保留。";
        }
        Changed(null);
    }

    public void Deactivate()
    {
        if (pendingPage.Cancel()) Clear();
    }

    private void Clear()
    {
        key = null;
        Source = null;
        aniList = null;
        bangumi = null;
        supplement = null;
        Outlets = new([], []);
        Expanded = complete = false;
        Message = "";
        Changed(null);
    }

    public void Dispose()
    {
        if (pendingPage.Cancel(close: true)) Clear();
    }
}
