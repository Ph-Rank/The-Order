using TheOrder.Domain;

namespace TheOrder.Presentation;

public enum MusicAlbumState
{
    Idle,
    LoadingSource,
    Matching,
    LoadingAlbum,
    Choosing,
    Preview,
    Ready,
    Cancelled,
    Failed
}

public sealed partial class MusicAlbumViewModel(IBangumiSubjectDetailsReader subjects, IMusicBrainzReader music)
    : ObservableState, IDisposable
{
    private readonly PageRequest pendingPage = new();
    private bool active;

    public BangumiRelationItem? Item { get; private set; }
    public BangumiSubjectDetailsResult? SourceDetails { get; private set; }
    public MusicBrainzMatching? Matching { get; private set; }
    public MusicAlbumSource? Source => Matching?.Source;
    private (MusicBrainzMatching? Basis, MusicBrainzCandidateAssessment? Value) review;

    public MusicBrainzCandidateAssessment? Assessment
    {
        get
        {
            var release = Displayed?.Album.Release;
            if (review.Basis != Matching || !ReferenceEquals(review.Value?.Candidate, release))
                review = (Matching, release is null ? null : Matching?.Assess(release));
            return review.Value;
        }
    }

    public MusicBrainzMatchResult? Match { get; private set; }
    // A manual search or edition list is disposable; the last saved user target
    // must remain available even if the next preview fails or is removed.
    public string? SavedUserTargetId => Match?.ConfirmedReleaseId;
    private long Revision => Match?.Decisions?.Revision ?? 0;

    // The selection survives transient searches. Its origin must follow the release,
    // including when a link is removed underneath a different preview.
    private enum Origin { Automatic, Saved, Confirmed, Related }

    private (MusicBrainzAlbumResult Result, Origin Origin)? selection;

    public MusicBrainzAlbumResult? Album => selection?.Result;
    public bool RelatedSelection => Preview is null && selection?.Origin == Origin.Related;
    public MusicBrainzAlbumResult? Preview { get; private set; }
    public MusicAlbumState State { get; private set; }
    public string Message { get; private set; } = "";

    public string SelectionReason => Preview is not null ? "发行版预览 · 尚未确认" : selection?.Origin switch
    {
        Origin.Related => "相关发行版 · 独立资料",
        Origin.Confirmed => "你确认的发行版",
        Origin.Saved => "使用已确认的发行版",
        Origin.Automatic => "目录编号与发行信息匹配",
        _ => ""
    };

    public bool IsBusy => pendingPage.Pending;
    public bool CanLoad => pendingPage.Idle && active && Item is not null;

    public bool CanConfirm => CanLoad && State == MusicAlbumState.Preview && Source is not null && Preview is not null
        && Match?.Search.Candidates.Any(x => x.Id == Preview.Album.Release.Id) == true
        && Assessment is { HasIdentityConflict: false };

    public bool CanUnlink => CanRemoveDisplayed || CanRevoke;
    private bool CanRemoveDisplayed => CanLoad && Source is not null && Displayed is not null &&
        State is MusicAlbumState.Ready or MusicAlbumState.Preview;
    public bool CanRevoke => CanLoad && Source is not null && SavedUserTargetId is not null;
    public bool CanCancel => active && IsBusy;
    public MusicBrainzAlbumResult? Displayed => Preview ?? Album;

    public Task OpenAsync(BangumiRelationItem item, CancellationToken cancellation = default)
    {
        if (!pendingPage.Cancel()) return Task.CompletedTask;
        active = true;
        Item = item;
        SourceDetails = null;
        Matching = null;
        Match = null;
        ClearSelection();
        UserLinks = null;
        PendingReference = null;
        State = MusicAlbumState.Idle;
        if (item.Kind != BangumiRelationKind.Music || !CatalogIds.IsNumber(item.Id))
        {
            State = MusicAlbumState.Failed;
            Message = "音乐条目身份无效，请返回重试。";
            NotifyAll();
            return Task.CompletedTask;
        }
        return ReadAsync(false, false, cancellation);
    }

    public Task RefreshAsync(CancellationToken cancellation = default) => ReadAsync(true, false, cancellation);

    public Task SearchAsync(string query, CancellationToken cancellation = default)
    {
        if (!CanLoad || Source is not { } bridge || string.IsNullOrWhiteSpace(query))
            return Task.CompletedTask;
        query = query.Trim();
        if (!MediaFields.Line(query, 2000, false)) return Task.CompletedTask;
        MusicAlbumSource search;
        PendingReference = null;
        if (MusicBrainzReference.TryParse(query, out var reference))
        {
            if (reference!.Kind is not (MusicBrainzEntityKind.Release or MusicBrainzEntityKind.ReleaseGroup))
            {
                Message = "这里请选择 MusicBrainz 发行版或专辑组链接；录音、作品与音乐人是独立资料。";
                NotifyAll();
                return Task.CompletedTask;
            }
            PendingReference = reference;
            search = bridge with { Facts = BangumiMusicFacts.Empty with { ExternalIds = [reference] } };
        }
        else
        {
            if (Uri.TryCreate(query, UriKind.Absolute, out _))
            {
                Message = "请填写专辑名，或 MusicBrainz 发行版／专辑组的链接。";
                NotifyAll();
                return Task.CompletedTask;
            }
            search = bridge with { Title = query, Facts = BangumiMusicFacts.Empty };
        }
        return Request(async token =>
        {
            State = MusicAlbumState.Matching;
            Message = "正在查找音乐发行版…";
            Preview = null;
            NotifyAll();
            var found = await music.SearchAsync(search, true, token);
            if (token.IsCancellationRequested) return;
            if (!MusicBrainzValidation.Search(found.Search)) throw new InvalidDataException();
            // Manual retrieval never changes the original Bangumi facts or bypasses confirmation.
            Match = found.WithDecisions(Match?.Decisions);
            State = MusicAlbumState.Choosing;
            Message = found.Search.Candidates.Length == 0 ? "未找到发行版，可以调整名称或粘贴 MusicBrainz 条目链接。"
                : "请选择发行版，核对曲目后确认。";
        }, cancellation);
    }

    public Task ChooseEditionAsync(CancellationToken cancellation = default)
    {
        if (!CanLoad) return Task.CompletedTask;
        var group = Displayed?.Album.Release.ReleaseGroupId;
        return group is null ? ReadAsync(true, true, cancellation) : EditionsAsync(group, false, cancellation);
    }

    private Task EditionsAsync(string group, bool fromLink, CancellationToken cancellation) =>
        Request(async token =>
        {
            PendingReference = null;
            State = MusicAlbumState.Matching;
            Message = "正在读取此专辑的其他发行版…";
            NotifyAll();
            var result = await music.EditionsAsync(group, token);
            if (token.IsCancellationRequested) return;
            if (!MusicBrainzValidation.Search(result) || result.Candidates.Any(x => x.ReleaseGroupId != group))
                throw new InvalidDataException();
            Match = new(result, null, Match?.Decisions, false, false, null);
            Preview = null;
            State = MusicAlbumState.Choosing;
            Message = fromLink ? "请选择具体发行版；专辑组不作为具体发行物确认。" : "不同发行版可能有不同曲目或译名。请先预览，再确认。";
            if (result.Truncated) Message += " 当前显示前 25 项。";
            if (result.Notice is not null) Message += " " + result.Notice;
        }, cancellation);

    private Task ReadAsync(bool refresh, bool choose, CancellationToken cancellation)
    {
        if (!CanLoad || Item is not { } item) return Task.CompletedTask;
        return Request(async token =>
        {
            PendingReference = null;
            State = MusicAlbumState.LoadingSource;
            Message = "正在读取音乐条目的发行信息…";
            NotifyAll();
            var details = await subjects.LoadAsync(item.Id, item.Kind, refresh, token);
            if (token.IsCancellationRequested) return;
            if (!BangumiSubjectDetailsService.Valid(item.Id, item.Kind, details.Details))
                throw new InvalidDataException();
            SourceDetails = details;
            Matching = new(MusicAlbumSource.From(details.Details));
            if (choices is not null)
            {
                var savedLinks = await choices.ReadUserLinksAsync(MediaIdentityContext.From(Matching.Source), token);
                if (token.IsCancellationRequested) return;
                UserLinks = savedLinks;
            }
            State = MusicAlbumState.Matching;
            Message = "正在查找 MusicBrainz 发行版…";
            NotifyAll();
            var match = await music.MatchAsync(Matching.Source, refresh, token);
            if (token.IsCancellationRequested) return;
            if (!MusicBrainzValidation.Search(match.Search)) throw new InvalidDataException();
            Match = match;
            Preview = null;
            var id = match.ConfirmedReleaseId ?? match.AutomaticReleaseId;
            if (!choose && id is not null)
            {
                State = MusicAlbumState.LoadingAlbum;
                Message = "正在读取专辑与曲目…";
                NotifyAll();
                var album = await ReadReleaseAsync(id, refresh, token);
                token.ThrowIfCancellationRequested();
                // Search documents are not a substitute for the final release identity and facts.
                var assessment = Matching.Assess(album.Album.Release);
                if (match.NeedsReview || match.ConfirmedReleaseGroupId is { } originalGroup &&
                    album.Album.Release.ReleaseGroupId != originalGroup)
                {
                    selection = null;
                    Preview = album;
                    State = MusicAlbumState.Preview;
                    Match = match with { Search = new([album.Album.Release], 1, false, null, null) };
                    Message = "已保存的发行版仍保留，但条目层级或所属专辑组已变化，请重新核对。";
                    return;
                }
                if (!assessment.HasIdentityConflict && (match.ConfirmedReleaseId is not null || assessment.Strong))
                {
                    Select(album, match.ConfirmedReleaseId is not null ? Origin.Saved : Origin.Automatic);
                    Message = Warnings(assessment.HasConflict ? "所选发行版的日期、目录编号或其他发行信息与来源不同，请核对版本。" : null,
                        details.Warning, match.Warning, album.Warning, album.Album.CoverWarning);
                    return;
                }
                if (assessment.HasIdentityConflict)
                {
                    selection = null;
                    State = MusicAlbumState.Choosing;
                    Message = "发行版与当前来源的明确证据存在冲突，请重新查找并核对；原有关联记录已保留。";
                    return;
                }
            }
            State = MusicAlbumState.Choosing;
            Message = match.Search.Candidates.Length == 0 ? "MusicBrainz 暂未找到对应发行版，仍可查看 Bangumi 资料。"
                : "请选择具体发行版。可以先查看曲目，再确认使用。";
            if (match.Search.Notice is { } notice) Message += " " + notice;
            if (match.Search.Truncated) Message += " 当前仅列出前 25 项，请在原站进一步核对。";
        }, cancellation);
    }

    public Task PreviewAsync(string id, CancellationToken cancellation = default)
    {
        if (!CanLoad || Match?.Search.Candidates.Any(x => x.Id == id) != true)
            return Task.CompletedTask;
        return Request(async token =>
        {
            PendingReference = new(MusicBrainzEntityKind.Release, id);
            Preview = null;
            State = MusicAlbumState.LoadingAlbum;
            Message = "正在读取所选发行版的曲目…";
            NotifyAll();
            var value = await ReadReleaseAsync(id, false, token);
            token.ThrowIfCancellationRequested();
            Preview = value;
            State = MusicAlbumState.Preview;
            Message = "这是发行版预览。确认后将记住此选择。";
            if (Assessment is { } assessment)
            {
                if (assessment.HasIdentityConflict)
                    Message = "此版本与来源编号不同，不能确认为同一发行版；可以添加相关发行版，资料分别保留。";
                else if (assessment.HasConflict)
                    Message = "此发行版的日期、目录编号或其他发行信息与来源不同。请核对版本和曲目后确认。";
            }
            Message = Warnings(Message, value.Warning, value.Album.CoverWarning);
        }, cancellation);
    }

    public Task ConfirmAsync(CancellationToken cancellation = default)
    {
        if (!CanConfirm || Source is not { } source || Preview is not { } preview)
            return Task.CompletedTask;
        return Request(async token =>
        {
            State = MusicAlbumState.LoadingAlbum;
            Message = "正在保存发行版选择…";
            NotifyAll();
            var saved = await music.ConfirmAsync(source, preview.Album, Revision, token);
            if (token.IsCancellationRequested) return;
            ApplyDecisions(saved);
            Select(preview, Origin.Confirmed);
            Message = Warnings(Assessment!.HasConflict
                ? "所选发行版的日期、目录编号或其他发行信息与来源不同，请核对版本。" : null, preview.Warning, preview.Album.CoverWarning);
        }, cancellation);
    }

    public void BackToEditions()
    {
        if (!CanLoad || Match is null) return;
        Preview = null;
        State = MusicAlbumState.Choosing;
        Message = "请选择具体发行版。";
        NotifyAll();
    }

    public Task RejectAsync(CancellationToken cancellation = default)
    {
        if (!CanRemoveDisplayed || RelatedSelection || Source is not { } source ||
            Displayed?.Album.Release is not { } release)
            return Task.CompletedTask;
        return Request(async token =>
        {
            State = MusicAlbumState.LoadingAlbum;
            Message = "正在取消关联并排除此发行版…";
            NotifyAll();
            var saved = await music.RejectAsync(source, release, Revision, token);
            if (token.IsCancellationRequested) return;
            ApplyDecisions(saved);
            ClearSelection();
            var match = await music.MatchAsync(source, true, token);
            if (token.IsCancellationRequested) return;
            if (!MusicBrainzValidation.Search(match.Search)) throw new InvalidDataException();
            Match = match;
            State = MusicAlbumState.Choosing;
            Message = "已取消此发行版关联并排除自动匹配。仍可手动核对后重新确认。";
        }, cancellation);
    }

    public Task RevokeAsync(CancellationToken cancellation = default)
    {
        if (!CanRevoke || Source is not { } source || SavedUserTargetId is not { } id)
            return Task.CompletedTask;
        return Request(async token =>
        {
            State = MusicAlbumState.LoadingAlbum;
            Message = "正在解除已保存的发行版关联…";
            NotifyAll();
            var saved = await music.RevokeAsync(source, id, Revision, token);
            if (token.IsCancellationRequested) return;
            ClearSelection();
            ApplyDecisions(saved);
            State = MusicAlbumState.Choosing;
            Message = "已解除保存的发行版并排除自动匹配。可按需查找其他发行版。";
        }, cancellation);
    }

    private Task Request(Func<CancellationToken, Task> action, CancellationToken cancellation = default)
        => pendingPage.RunAsync(action, Finish, cancellation);

    private void Finish(Exception? e)
    {
        if (e is OperationCanceledException)
            Cancelled();
        else if (e is not null)
        {
            if (e is MediaDecisionConflict)
            {
                Match = null;
                ClearSelection();
            }
            if (e is BangumiRelationsException { Failure: MetadataFailure.InvalidResponse or MetadataFailure.Unavailable })
            {
                Matching = null;
                SourceDetails = null;
                Match = null;
                ClearSelection();
            }
            if (e is MusicBrainzException { InvalidatesContent: true })
                ClearSelection();
            State = MusicAlbumState.Failed;
            Message = e is MusicBrainzException or BangumiRelationsException or MediaDecisionConflict ? e.Message
                : e is IOException ? "发行版选择未能保存，可以重试。" : "音乐资料暂时不可用，已保留 Bangumi 资料。";
        }
        NotifyAll();
    }

    private async Task<MusicBrainzAlbumResult> ReadReleaseAsync(string id, bool refresh, CancellationToken token)
    {
        var result = await music.LoadAlbumAsync(id, refresh, token);
        if (!MusicBrainzValidation.Album(result.Album) || result.Album.Release.Id != id)
            throw new MusicBrainzException(MetadataFailure.InvalidResponse, "专辑身份不一致，未显示资料。");
        return result;
    }

    // A related release can be opened and unlinked even if the initial search failed.
    // An exclusion then has a durable revision but no candidate list yet.
    private void ApplyDecisions(MediaIdentityDecisionDocument saved) => Match = Match?.WithDecisions(saved)
        ?? new(new([], 0, false, null, null), null, saved, false, false, null);

    private void Select(MusicBrainzAlbumResult album, Origin origin)
    {
        selection = (album, origin);
        PendingReference = null;
        Preview = null;
        State = MusicAlbumState.Ready;
    }

    private void ClearSelection()
    {
        selection = null;
        Preview = null;
    }

    private static string Warnings(params string?[] values) =>
        string.Join(" ", values.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct());

    private void Cancelled()
    {
        State = MusicAlbumState.Cancelled;
        Message = "已取消读取，可重试或返回关联列表。";
    }

    public void Cancel()
    {
        if (CanCancel && pendingPage.Cancel())
        {
            Cancelled();
            NotifyAll();
        }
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
