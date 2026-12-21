namespace TheOrder.Presentation;

public enum AniListDetailState { Idle, Loading, Choosing, Preview, Ready, Cancelled, Failed }

public sealed partial class AniListDetailsViewModel(IBangumiSubjectDetailsReader subjects, AniListService reader)
    : ObservableState, IDisposable
{
    private enum Selection { None, Preview, Matched, Related }

    private sealed record Entry(AniListResult[] Pages, Selection Selection, string Reason, string? Origin,
        string? Relation, double Offset);

    private readonly Stack<Entry> history = new();
    private readonly PageRequest pendingPage = new();
    private bool active;
    private Selection selection;

    public BangumiRelationItem? Item { get; private set; }
    public BangumiSubjectDetailsResult? Bridge { get; private set; }
    public AniListSource? Source { get; private set; }
    public AniListMatch Match { get; private set; } = new([], null);

    public int? SavedUserTargetId => Match.Decisions?.Confirmed is { } saved
        ? int.Parse(saved.Target.Id, System.Globalization.CultureInfo.InvariantCulture) : null;

    private long Revision => Match.Decisions?.Revision ?? 0;
    private AniListMedia? pendingMedia;

    public AniListMedia? Media => Displayed?.Details.Media ?? pendingMedia;
    public AniListResult? Displayed => PeoplePages.Length == 0 ? null : PeoplePages[0];
    public AniListResult[] PeoplePages { get; private set; } = [];
    public AniListDetailState State
    {
        get => IsBusy ? AniListDetailState.Loading : field;
        private set;
    }

    public string Message { get; private set; } = "";
    public string SelectionReason { get; private set; } = "";
    public string? IncomingOrigin { get; private set; }
    public string? IncomingRelation { get; private set; }
    public bool IsBridge => history.Count == 0;
    public int HistoryDepth => history.Count;
    public bool IsBusy => pendingPage.Pending;
    public bool HasUnconfirmedPreview => selection == Selection.Preview;
    public bool HasTrustedBridge => active && IsBridge && selection == Selection.Matched;
    public bool RelatedSelection => selection == Selection.Related;

    // The original subject can still be shown for comparison. Use its identity for
    // episodes, publications, covers or links only on its own page or a verified match.
    public BangumiSubjectDetails? OriginalSubject => IsBridge ? Bridge?.Details : null;
    public bool CanUseBangumi => active && IsBridge && !HasUnconfirmedPreview && (Media is null || HasTrustedBridge);
    public string? EpisodeSubjectId =>
        CanUseBangumi && OriginalSubject is { Kind: BangumiRelationKind.Anime } subject ? subject.Id : null;

    public bool IsAnime => Media is { } media
        ? media.Kind == AniListMediaKind.Anime
        : Item?.Kind == BangumiRelationKind.Anime;

    public WatchDataQuery? WatchQuery => IsAnime
        ? new(new(Media?.Id, CanUseBangumi ? Item?.Id : null), Media?.Format ?? OriginalSubject?.Platform,
            Media?.StartDate ?? OriginalSubject?.ReleaseDate)
        : null;

    public bool CanLoad => pendingPage.Idle && active;
    public AniListAssessment? Assessment { get; private set; }
    private string PreviewGuidance => Assessment?.ManualCompatible == true
        ? "请核对下方差异；确认后保存为你的明确选择。"
        : "媒体、形式或层级不同，可添加为相关作品；两者资料分别保留。";
    public bool CanConfirm => CanLoad && State == AniListDetailState.Preview && Assessment?.ManualCompatible == true;
    public bool CanUnlink => CanRemoveDisplayed || CanRevoke;
    private bool CanEditBridge => CanLoad && IsBridge && Source is not null;
    private bool CanRemoveDisplayed => CanEditBridge && Displayed is not null &&
        State is AniListDetailState.Ready or AniListDetailState.Preview;
    public bool CanRevoke => CanEditBridge && SavedUserTargetId is not null;

    // Keep the footer key stable while a request is pending. Busy changes whether
    // the user can request another page, not which page was last displayed.
    public (int MediaId, int Page)? PeopleCursor =>
        PeoplePages.LastOrDefault()?.Details is { PeoplePage: < AniListValidation.MaximumPeoplePage } page &&
        (page.MoreCharacters || page.MoreStaff)
            ? (page.Media.Id, page.PeoplePage)
            : null;

    public bool CanMore => CanLoad && State is AniListDetailState.Ready or AniListDetailState.Preview &&
        PeopleCursor is not null;

    public IEnumerable<AniListStaff> Staff =>
        PeoplePages.SelectMany(page => page.Details.Staff).DistinctBy(person => (person.Person.Id, person.Role));

    public double RestoreOffset { get; private set; }
    public long RestoreVersion { get; private set; }

    public Task OpenAsync(BangumiRelationItem item, CancellationToken cancellation = default)
    {
        if (!pendingPage.Cancel()) return Task.CompletedTask;
        active = true;
        history.Clear();
        Item = item;
        Bridge = null;
        Source = null;
        Match = new([], null);
        ClearDisplay();
        UserLinks = null;
        PendingReference = null;
        IncomingOrigin = IncomingRelation = null;
        State = AniListDetailState.Idle;
        RestoreOffset = 0;
        RestoreVersion++;
        return RunAsync(async token =>
        {
            if (item.Kind is not (BangumiRelationKind.Anime or BangumiRelationKind.Book))
                throw new InvalidDataException("作品媒体类型不适用。");
            var bridge = await subjects.LoadAsync(item.Id, item.Kind, false, token);
            token.ThrowIfCancellationRequested();
            Bridge = bridge;
            Source = AniListSource.From(bridge.Details);
            var savedLinks = await reader.ReadUserLinksAsync(MediaIdentityContext.From(Source), token);
            token.ThrowIfCancellationRequested();
            UserLinks = savedLinks;
            NotifyAll();
            if (item.Kind == BangumiRelationKind.Book && bridge.Details.BookFacts is
                {
                    IsSeries: false,
                    Isbns.Length: > 0
                }
                && bridge.Details.ExternalLinks.Length == 0)
            {
                State = AniListDetailState.Ready;
                Message = "当前为单本出版资料，可查看出版信息与关联系列。";
                return;
            }
            await MatchCoreAsync(null, false, token);
        }, cancellation);
    }

    public Task SearchAsync(string? query = null)
    {
        if (!CanEditBridge) return Task.CompletedTask;
        return RunAsync(async token =>
        {
            PendingReference = null;
            if (query is not null && (query.Contains("://", StringComparison.Ordinal) ||
                query.StartsWith("www.", StringComparison.OrdinalIgnoreCase)))
            {
                if (!AniListReference.TryParse(query.Trim(), out var reference))
                    throw new InvalidDataException(
                        "请粘贴完整的 https://anilist.co/anime/编号 或 /manga/编号 链接；也支持 MyAnimeList 作品链接。");
                query = query.Trim();
                PendingReference = reference;
            }
            ClearDisplay();
            await MatchCoreAsync(query, true, token);
        });
    }

    private async Task MatchCoreAsync(string? query, bool refresh, CancellationToken token)
    {
        var match = await reader.MatchAsync(Source!, query, refresh, token);
        token.ThrowIfCancellationRequested();
        Match = match;
        if (match.Binding is { } binding)
        {
            var details = await reader.LoadAsync(binding.MediaId, binding.Kind, false, 1, token);
            token.ThrowIfCancellationRequested();
            Display(details, Selection.Matched);
            if (binding.NeedsReview || binding.ConfirmedFormat is { Length: > 0 } format &&
                details.Details.Media.Format != format
                || Assessment?.AcceptsBinding(binding.IsUserDecision) != true)
            {
                Select(Selection.Preview);
                SelectionReason = "条目预览 · 已保存关联需要复核";
                Message = "已保留原关联；作品类型、粒度或明确编号发生变化，请核对后重新确认。";
                return;
            }
            SelectionReason = binding.Evidence;
            Message = details.Warning ?? "";
        }
        else
        {
            State = AniListDetailState.Choosing;
            Message = match.Notice ?? (Match.Candidates.Length == 0
                ? "暂未找到对应条目，可用原文标题或 AniList 链接重试；Bangumi 资料仍可浏览。"
                : "请核对发行形式与年份，选择对应的 AniList 条目。");
        }
    }

    public Task PreviewAsync(int id)
    {
        if (!CanLoad || !IsBridge) return Task.CompletedTask;
        var candidate = Match.Candidates.SingleOrDefault(x => x.Id == id);
        if (candidate is null) return Task.CompletedTask;
        return RunAsync(async token =>
        {
            PendingReference = new(candidate.Id, candidate.Kind);
            var result = await reader.LoadAsync(candidate.Id, candidate.Kind, false, 1, token);
            token.ThrowIfCancellationRequested();
            Display(result, Selection.Preview);
            SelectionReason = "条目预览 · 尚未确认";
            Message = PreviewGuidance;
        });
    }

    public Task ConfirmAsync()
    {
        if (!CanConfirm) return Task.CompletedTask;
        return RunAsync(async token =>
        {
            var saved = await reader.ConfirmAsync(Source!, Displayed!.Details, Revision, token);
            token.ThrowIfCancellationRequested();
            Select(Selection.Matched);
            ApplyDecisions(saved);
            SelectionReason = "用户核对确认 · Bangumi → AniList";
            Message = Displayed.Warning ?? "";
        });
    }

    public Task RejectAsync()
    {
        if (!CanRemoveDisplayed || RelatedSelection) return Task.CompletedTask;
        return RunAsync(async token =>
        {
            var media = Displayed!.Details.Media;
            var saved = await reader.RejectAsync(Source!, media, Revision, token);
            token.ThrowIfCancellationRequested();
            ApplyDecisions(saved);
            ClearDisplay();
            var match = await reader.FindCandidatesAsync(Source!, false, token);
            token.ThrowIfCancellationRequested();
            Match = match;
            State = AniListDetailState.Choosing;
            Message = "已取消此关联并排除自动匹配。仍可手动预览、核对后重新确认。";
        });
    }

    public Task RevokeAsync()
    {
        if (!CanRevoke) return Task.CompletedTask;
        return RunAsync(async token =>
        {
            var saved = await reader.RevokeAsync(Source!, SavedUserTargetId!.Value, Revision, token);
            token.ThrowIfCancellationRequested();
            ApplyDecisions(saved);
            ClearDisplay();
            State = AniListDetailState.Choosing;
            Message = "已解除保存的关联并排除自动匹配。可按需查找其他条目。";
        });
    }

    public Task ChooseAgainAsync()
    {
        if (!CanEditBridge) return Task.CompletedTask;
        return RunAsync(async token =>
        {
            ClearDisplay();
            Match = Match with { Candidates = [] };
            NotifyAll();
            // Bypass the saved binding, while retaining native-title fallback.
            // Keep that binding until a different preview is actually confirmed.
            var match = await reader.FindCandidatesAsync(Source!, false, token);
            token.ThrowIfCancellationRequested();
            Match = match;
            State = AniListDetailState.Choosing;
            Message = match.Notice ?? (Match.Candidates.Length > 0
                ? "请选择其他条目，确认之前保留原关联。"
                : "暂未找到其他候选，可输入原文标题或 AniList 链接查找。");
        });
    }

    public Task ExploreAsync(AniListRelation relation, double scrollOffset = 0)
    {
        if (!CanLoad || State != AniListDetailState.Ready || Displayed is null || history.Count >= 20
            || !Displayed.Details.Relations.Contains(relation))
            return Task.CompletedTask;
        history.Push(new(PeoplePages, selection, SelectionReason, IncomingOrigin, IncomingRelation, scrollOffset));
        IncomingOrigin = Displayed.Details.Media.Title;
        IncomingRelation = relation.Relation;
        ClearDisplay(relation.Media);
        SelectionReason = "AniList 原站作品关系";
        RestoreOffset = 0;
        RestoreVersion++;
        return RunAsync(async token =>
        {
            var result = await reader.LoadAsync(relation.Media.Id, relation.Media.Kind, false, 1, token);
            token.ThrowIfCancellationRequested();
            Display(result, Selection.None);
            Message = result.Warning ?? "";
        });
    }

    public bool GoBack()
    {
        if (!active || !history.TryPop(out var entry)) return false;
        if (!pendingPage.Cancel()) return true;
        ReplacePages(entry.Pages);
        Select(entry.Selection);
        SelectionReason = entry.Reason;
        IncomingOrigin = entry.Origin;
        IncomingRelation = entry.Relation;
        Message = Displayed?.Warning ?? "";
        RestoreOffset = entry.Offset;
        RestoreVersion++;
        NotifyAll();
        return true;
    }

    public Task MoreAsync()
    {
        if (!CanMore || Media is not { } media) return Task.CompletedTask;

        int nextPage = PeoplePages[^1].Details.PeoplePage + 1;
        return RunAsync(async token =>
        {
            var result = await reader.LoadAsync(media.Id, media.Kind, false, nextPage, token);
            token.ThrowIfCancellationRequested();
            PeoplePages = [.. PeoplePages, result];
            Message = result.Warning ?? "";
        }, preserveDisplayedOnFailure: true);
    }

    public Task RefreshAsync()
    {
        if (!CanLoad) return Task.CompletedTask;
        if (Media is not { } media)
            return Item is { } item ? OpenAsync(item) : Task.CompletedTask;
        return RunAsync(async token =>
        {
            var result = await reader.LoadAsync(media.Id, media.Kind, true, 1, token);
            token.ThrowIfCancellationRequested();
            Display(result, selection);
            if (IsBridge && !RelatedSelection && (Assessment?.AcceptsBinding(SavedUserTargetId == media.Id) != true
                || HasTrustedBridge && result.Details.Media.Format != media.Format))
            {
                Select(Selection.Preview);
                SelectionReason = "条目预览 · 更新后来源证据不一致";
                Message = "更新后的作品类型、发行信息或编号与原关联不一致，请重新选择并核对。";
                return;
            }
            Message = result.Warning ?? "";
        });
    }

    private void ApplyDecisions(MediaIdentityDecisionDocument saved) =>
        Match = Match with { Decisions = saved, Binding = null };

    private void Select(Selection value)
    {
        selection = value;
        State = HasUnconfirmedPreview ? AniListDetailState.Preview : AniListDetailState.Ready;
    }

    private void Display(AniListResult result, Selection value)
    {
        ReplacePages([result]);
        Select(value);
    }

    // Only replacing the first page changes the work being assessed. People
    // pagination appends rows without invalidating the current identification.
    private void ReplacePages(AniListResult[] pages, AniListMedia? target = null)
    {
        pendingMedia = target;
        PeoplePages = pages;
        Assessment = IsBridge && Source is not null && Displayed is not null
            ? AniListMatching.Assess(Source, Displayed.Details.Media) : null;
    }

    private void ClearDisplay(AniListMedia? target = null)
    {
        ReplacePages([], target);
        selection = Selection.None;
        SelectionReason = "";
    }

    private Task RunAsync(Func<CancellationToken, Task> action, CancellationToken cancellation = default,
        bool preserveDisplayedOnFailure = false)
    {
        if (!CanLoad) return Task.CompletedTask;
        return pendingPage.RunAsync(token =>
        {
            Message = Bridge is null ? "正在读取作品基础资料…" : "正在读取 AniList 资料…";
            NotifyAll();
            token.ThrowIfCancellationRequested();
            return action(token);
        }, e =>
        {
            if (e is OperationCanceledException)
            {
                if (!preserveDisplayedOnFailure) State = AniListDetailState.Cancelled;
                Message = "已取消读取，已有资料保留。";
            }
            else if (e is not null)
            {
                if (e is MediaDecisionConflict)
                {
                    Match = new([], null);
                    ClearDisplay();
                }
                if (!preserveDisplayedOnFailure && e is AniListException { InvalidatesContent: true })
                {
                    var preview = HasUnconfirmedPreview;
                    ClearDisplay();
                    if (preview)
                    {
                        selection = Selection.Preview;
                        SelectionReason = "条目预览 · 资料暂不可用";
                    }
                }
                if (Displayed is null) State = AniListDetailState.Failed;
                Message = e is AniListException or BangumiRelationsException or InvalidDataException or
                    IOException ? e.Message
                    : Bridge is not null ? "AniList 资料暂时无法读取，Bangumi 资料仍可浏览。"
                    : "作品基础资料暂时无法读取，请重试或返回选择其他条目。";
            }
            NotifyAll();
        }, cancellation);
    }

    public void Cancel()
    {
        if (!IsBusy || !pendingPage.Cancel()) return;
        if (Displayed is null) State = AniListDetailState.Cancelled;
        Message = "已取消读取，已有资料保留。";
        NotifyAll();
    }

    public void Deactivate()
    {
        active = false;
        if (pendingPage.Cancel()) NotifyAll();
    }

    public void Dispose()
    {
        active = false;
        if (pendingPage.Cancel(close: true)) NotifyAll();
    }
}
