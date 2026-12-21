namespace TheOrder.Presentation;

// A page owns both its facts and its exploration results. Returning to a parent
// restores that page directly, including any provider refresh received while away.
public sealed record BookPage(BookSource? Source, BangumiSubjectDetails? Bangumi = null, AniListDetails? AniList = null)
{
    public BangumiRelationsLoadResult? Relations { get; internal init; }
    public BookSearchResult? Search { get; internal init; }
    public BookSearchQuery? Query { get; internal init; }
    public BookPublicationResult[] Candidates { get; internal init; } = [];
    public BookPublicationResult? Preview { get; internal init; }
    public BookPublicationBinding[] Bindings { get; internal init; } = [];
    public bool BindingsLoaded { get; internal init; }
    public string Incoming { get; internal init; } = "";
    internal string Message { get; init; } = "";
    public AniListDetails? ReadingAniList => Source?.Identity.Level is BookEntityLevel.Unknown or BookEntityLevel.Series
        ? AniList
        : null;
    public string RelationsNotice
    {
        get
        {
            if (Relations is null) return "";
            int count = Relations.Snapshot.Items.Count(item => item.Kind == BangumiRelationKind.Book);
            return BookDetailsViewModel.Notice($"{count} 项关联 · Bangumi", Relations.IsStale, Relations.Warning);
        }
    }

    public string SearchNotice => Search is null ? "" : BookDetailsViewModel.Notice(
        $"显示 {Candidates.Length} / {Search.Page.Total} 条出版记录", Search.IsStale, Search.Warning);

    public string DefaultTitle => Source?.OriginalTitle is { Length: > 0 } original ? original : Source?.Title ?? "";
    public string DefaultIsbn => Source?.Isbns.FirstOrDefault() ?? "";

    // An aggregate count is not a navigable chapter directory. Use only the
    // current, trusted book source; never borrow a count from a rejected preview.
    public string ChapterDirectoryNotice => (Bangumi is null
        ? AniList?.Media.Chapters
        : Bangumi.BookFacts?.Chapters) is > 0 and var count
        ? $"当前仅收录 {count} 章的总数，逐章目录暂不可用。"
        : Source?.Format is "MANGA" or "ONE_SHOT" or "漫画" ? "逐章目录暂不可用，可继续浏览系列与单行本。" : "";

    public bool PreviewIsBound => Preview is { } p &&
        Bindings.Any(x => x.PublicationId == p.Publication.Id && !x.NeedsReview);

    public string ConfirmationBlock => Preview is not { } p ? "请先预览一条出版记录。"
        : p.IsStale ? "当前显示旧资料，请刷新出版记录后再确认。"
        : Source?.ConfirmationBlock(p.Publication) ?? "";
}

// This exploration state never mutates a library entry. Its source is the current
// media identity, not the title of the media that originally opened the host.
public sealed class BookDetailsViewModel(IBangumiSubjectDetailsReader subjects,
    IBookBibliographyReader books, IBangumiBookRelationsReader relations) : ObservableState, IDisposable
{
    private readonly List<BookPage> pages = [new(null)];
    private readonly PageRequest pendingPage = new();
    private bool navigating;
    private string loading = "";

    public BookPage Page { get => pages[^1]; private set => pages[^1] = value; }
    public bool Expanded { get; private set; }
    public string Message => IsBusy ? loading : Page.Message;
    public MetadataState State { get; private set; }
    public bool IsBusy => pendingPage.Pending;
    public bool CanLoad => pendingPage.Idle && Page.Source is not null && Expanded;
    public int HistoryDepth => pages.Count - 1;
    public bool CanBack => HistoryDepth > 0 || navigating;
    public long Version => pendingPage.Version;
    public bool CanConfirm => CanLoad && !Page.PreviewIsBound && Page.ConfirmationBlock.Length == 0;

    public void SetSource(BangumiSubjectDetails? bangumi, AniListDetails? aniList, bool bridgeTrusted)
    {
        if (pendingPage.Closed) return;
        var bg = bridgeTrusted && bangumi?.Kind == BangumiRelationKind.Book ? bangumi : null;
        var manga = aniList?.Media.Kind == AniListMediaKind.Manga ? aniList : null;
        var source = bg is not null ? BookSource.From(bg) : manga is null ? null : BookSource.From(manga);
        if (source is not null && source.Fingerprint == pages[0].Source?.Fingerprint)
            pages[0] = pages[0] with { Bangumi = bg, AniList = manga };
        else if (Stop()) Reset(source, bg, manga);
        NotifyAll();
    }

    private void Reset(BookSource? source, BangumiSubjectDetails? subject, AniListDetails? manga)
    {
        pages.Clear();
        pages.Add(new(source, subject, manga));
        Expanded = false;
        State = source is null ? MetadataState.Idle : MetadataState.Ready;
    }

    public Task ExpandAsync()
    {
        if (pendingPage.Closed || Page.Source is null) return Task.CompletedTask;
        Expanded = true;
        NotifyAll();
        return Page.BindingsLoaded || IsBusy ? Task.CompletedTask : ReloadBindingsAsync();
    }

    public void Collapse()
    {
        if (!Expanded) return;
        Expanded = false;
        Cancel();
    }

    public Task ReloadBindingsAsync() => RunAsync("读取已确认的出版记录…", async token =>
    {
        await ReadBindingsAsync(token);
        Page = Page with { Message = Page.Bindings.Any(x => x.NeedsReview) ? "部分已关联版本需要重新核对。" : "" };
    });

    public Task LoadRelationsAsync(bool refresh = false)
    {
        if (Page.Source?.Identity.Provider != "Bangumi" || Page.Relations is not null && !refresh)
            return Task.CompletedTask;
        var id = Page.Source.Identity.Id;
        return RunAsync("读取 Bangumi 书籍关系…", async token =>
        {
            var value = await relations.LoadAsync(id, refresh, token);
            token.ThrowIfCancellationRequested();
            if (value.Snapshot.SubjectId != id) throw new InvalidDataException();
            var empty = value.Snapshot.Items.All(x => x.Kind != BangumiRelationKind.Book);
            Page = Page with
            {
                Relations = value,
                Message = Notice(empty ? "未找到书籍关联。" : "", value.IsStale, value.Warning)
            };
        });
    }

    public Task OpenRelatedAsync(string id)
    {
        var item = Page.Relations?.Snapshot.Items.FirstOrDefault(x => x.Id == id && x.Kind == BangumiRelationKind.Book);
        if (!CanLoad || item is null) return Task.CompletedTask;
        if (HistoryDepth >= 20)
        {
            Page = Page with { Message = "已达到 20 层浏览记录，请先返回。" };
            NotifyAll();
            return Task.CompletedTask;
        }
        navigating = true;
        return RunAsync("读取所选书籍…", async token =>
        {
            var result = await subjects.LoadAsync(item.Id, BangumiRelationKind.Book, false, token);
            token.ThrowIfCancellationRequested();
            var source = BookSource.From(result.Details);
            if (result.Details.Id != item.Id) throw new InvalidDataException();
            // Only the explicit outgoing tankobon relation establishes a volume.
            if (item.Relation == "单行本")
                source = source with { Identity = source.Identity with { Level = BookEntityLevel.Volume } };
            pages.Add(new(source, result.Details)
            {
                Incoming = $"《{Page.Source!.Title}》 → 《{source.Title}》 · Bangumi 原标签：{item.Relation}",
                Message = Notice("", result.IsStale, result.Warning)
            });
            navigating = false;
            await ReadBindingsAsync(token); // Never recursively fetch relations.
        });
    }

    public bool GoBack()
    {
        if (navigating)
        {
            Cancel();
            return true;
        }
        if (HistoryDepth == 0) return false;
        if (!Stop()) return true;
        pages.RemoveAt(HistoryDepth);
        Expanded = true;
        State = MetadataState.Ready;
        NotifyAll();
        return true;
    }

    public Task SearchAsync(string? title = null, string? isbn = null, bool refresh = false)
    {
        if (!CanLoad) return Task.CompletedTask;
        var text = (title ?? Page.DefaultTitle).Trim();
        var rawIsbn = (isbn ?? Page.DefaultIsbn).Trim();
        var normalized = rawIsbn.Length == 0 ? null : BookIsbn.Normalize(rawIsbn);
        var query = new BookSearchQuery(text, normalized);
        if (rawIsbn.Length > 0 && normalized is null || !query.IsValid)
        {
            Page = Page with { Message = "请输入不超过 200 字的原标题，或有效的 ISBN。" };
            State = MetadataState.Failed;
            NotifyAll();
            return Task.CompletedTask;
        }
        return SearchPageAsync(query, false, refresh);
    }

    public Task NextAsync()
    {
        if (Page.Query is not { } query || Page.Search?.Page.NextStart is not { } next ||
            next <= query.Start || !(query with { Start = next }).IsValid)
            return Task.CompletedTask;
        return SearchPageAsync(query with { Start = next }, true, false);
    }

    private Task SearchPageAsync(BookSearchQuery query, bool append, bool refresh) =>
        RunAsync("检索 NDL 出版候选…", async token =>
        {
            var value = await books.SearchAsync(query, refresh, token);
            token.ThrowIfCancellationRequested();
            if (!BookValidation.Page(value.Page)) throw new InvalidDataException();
            // Publication IDs remain independent even when their titles or ISBNs match.
            var page = value.Page.Publications.Select(p =>
                new BookPublicationResult(p, value.FromCache, value.IsStale, value.Warning) { FromSearch = true });
            Page = Page with
            {
                Query = query,
                Search = value,
                Preview = null,
                Candidates = (append
                    ? Page.Candidates.Concat(page)
                    : page).DistinctBy(x => x.Publication.Id).Take(100).ToArray(),
                Message = Notice(value.Page.Publications.Length == 0
                    ? "NDL 本次检索没有返回候选。可清空 ISBN，改用原标题检索。"
                    : "", value.IsStale, value.Warning)
            };
        });

    public Task PreviewAsync(string id, bool refresh = false)
    {
        if (!CanLoad) return Task.CompletedTask;
        var candidate = Page.Candidates.FirstOrDefault(x => x.Publication.Id == id);
        if (candidate is null && !Page.Bindings.Any(x => x.PublicationId == id))
            return Task.CompletedTask;
        // Browsing a candidate does not need a second network round trip. The
        // service still independently loads and verifies its ID/ISBN on Confirm.
        if (!refresh && candidate is not null)
        {
            var message = candidate.Publication.IsAggregate ? "这是集合记录，仅供参考，不能确认绑定。" : "确认时独立核验版本和 ISBN。";
            Page = Page with { Preview = candidate, Message = Notice(message, candidate.IsStale, candidate.Warning) };
            State = MetadataState.Ready;
            NotifyAll();
            return Task.CompletedTask;
        }
        return RunAsync("读取独立出版记录…", async token =>
        {
            var result = await books.LoadAsync(id, refresh, token);
            token.ThrowIfCancellationRequested();
            if (!BookValidation.Publication(result.Publication) || result.Publication.Id != id)
                throw new InvalidDataException();
            Page = Page with
            {
                Preview = result,
                Message = Notice(result.Publication.IsAggregate ? "集合记录不可关联。" : "", result.IsStale, result.Warning)
            };
        });
    }

    public Task ConfirmAsync()
    {
        if (!CanConfirm || Page.Preview is not { } preview) return Task.CompletedTask;
        var publication = preview.Publication;
        return ChangeBindingAsync("核验并保存出版关联…", publication.Id,
            token => books.ConfirmAsync(Page.Source!, publication, token),
            "已保存这条独立出版记录的关联。", "尚未读取到确认记录，请重新读取已保存记录。");
    }

    public Task ForgetAsync(string id) => !Page.Bindings.Any(x => x.PublicationId == id) ? Task.CompletedTask
        : ChangeBindingAsync("解除出版记录关联…", id, token => books.RemoveAsync(Page.Source!, id, token),
            "仍读取到原关联，请重新读取已保存记录。", "已解除这条出版记录的关联。");

    private Task ChangeBindingAsync(string progress, string id, Func<CancellationToken, Task> write,
        string present, string missing)
        => RunAsync(progress, async token =>
        {
            await write(token);
            token.ThrowIfCancellationRequested();
            // Only persisted read-back can create the UI's confirmed state.
            Page = Page with { BindingsLoaded = false };
            await ReadBindingsAsync(token);
            Page = Page with { Message = Page.Bindings.Any(x => x.PublicationId == id) ? present : missing };
        });

    private async Task ReadBindingsAsync(CancellationToken token)
    {
        var source = Page.Source!;
        var saved = await books.BindingsAsync(source, token);
        token.ThrowIfCancellationRequested();
        if (saved.Any(x => !BookValidation.Binding(x) || x.SourceIdentity.Provider != source.Identity.Provider ||
            x.SourceIdentity.Id != source.Identity.Id
            || !x.NeedsReview && !source.Matches(x)))
            throw new InvalidDataException();
        Page = Page with { Bindings = saved, BindingsLoaded = true };
    }

    public void Cancel()
    {
        var wasBusy = IsBusy;
        if (!Stop()) return;
        if (wasBusy)
        {
            State = MetadataState.Cancelled;
            Page = Page with { Message = "已取消当前操作；已显示的资料仍保留。保存操作如已完成，可重新读取确认记录。" };
        }
        NotifyAll();
    }

    public void Deactivate() => SetSource(null, null, false);

    public void Dispose()
    {
        navigating = false;
        if (pendingPage.Cancel(close: true)) Reset(null, null, null);
    }

    private Task RunAsync(string message, Func<CancellationToken, Task> action)
    {
        if (!CanLoad) return Task.CompletedTask;
        return pendingPage.RunAsync(token =>
        {
            State = MetadataState.Loading;
            loading = message;
            NotifyAll();
            token.ThrowIfCancellationRequested();
            return action(token);
        }, error =>
        {
            navigating = false;
            if (error is null)
                State = MetadataState.Ready;
            else if (error is OperationCanceledException)
            {
                State = MetadataState.Cancelled;
                Page = Page with { Message = "读取已取消。" };
            }
            else
            {
                if (error is BookProviderException { InvalidatesContent: true })
                    Page = Page with { Preview = null, Search = null, Query = null, Candidates = [] };
                if (error is BangumiRelationsException relations && relations.Failure is
                    MetadataFailure.Unavailable or MetadataFailure.InvalidResponse or MetadataFailure.Unauthorized)
                    Page = Page with { Relations = null };
                State = MetadataState.Failed;
                Page = Page with
                {
                    Message = error is BookProviderException or BangumiRelationsException
                        ? error.Message
                        : "本次操作未完成，已保留现有资料。请重试或重新读取已保存记录。"
                };
            }
            NotifyAll();
        });
    }

    private bool Stop()
    {
        navigating = false;
        return pendingPage.Cancel();
    }

    public static string Notice(string message, bool stale, string? warning) => (message +
        (stale ? " · 暂时显示上次资料" : "") + (string.IsNullOrWhiteSpace(warning) ? "" : " · " + warning)).Trim(' ', '·');
}
