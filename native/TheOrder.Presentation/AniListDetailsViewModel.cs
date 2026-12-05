using TheOrder.Application;

namespace TheOrder.Presentation;

public enum AniListDetailState { Idle, Loading, Choosing, Preview, Ready, Cancelled, Failed }
public sealed partial class AniListDetailsViewModel(IBangumiSubjectDetailsReader subjects, IAniListReader reader) : ObservableState, IDisposable
{
    private sealed record Entry(AniListResult Result, AniListResult[] Pages,
        AniListDetailState State, string Reason, string? Origin, string? Relation, double Offset, bool TrustedBridge, bool UnconfirmedPreview, string? BridgeFormat);
    private readonly Stack<Entry> history = new();
    private readonly PageRequest pendingPage = new();
    private bool active, disposed;
    private AniListDetailState resumeState;
    private bool trustedBridge, unconfirmedPreview;
    private string? bridgeFormat;
    public BangumiRelationItem? Item { get; private set; }
    public BangumiSubjectDetailsResult? Bridge { get; private set; }
    public AniListSource? Source { get; private set; }
    public AniListMedia[] Candidates { get; private set; } = [];
    public int[] RejectedIds { get; private set; } = [];
    public int? SavedUserTargetId { get; private set; }
    private AniListMedia? pendingMedia;
    public AniListMedia? Media => Displayed?.Details.Media ?? pendingMedia;
    public AniListResult? Displayed { get; private set; }
    public AniListResult[] PeoplePages { get; private set; } = [];
    public AniListDetailState State { get; private set; }
    public string Message { get; private set; } = "";
    public string SelectionReason { get; private set; } = "";
    public string? IncomingOrigin { get; private set; }
    public string? IncomingRelation { get; private set; }
    public bool IsBridge => history.Count == 0;
    public int HistoryDepth => history.Count;
    public bool IsBusy => pendingPage.Pending;
    public bool HasUnconfirmedPreview => unconfirmedPreview;
    public bool HasTrustedBridge => active && !disposed && IsBridge && trustedBridge && !unconfirmedPreview;
    public bool CanLoad => active && !disposed && !IsBusy;
    public bool CanConfirm => CanLoad && IsBridge && State == AniListDetailState.Preview && Source is not null && Displayed is not null && AniListMatching.ManualCompatible(Source, Displayed.Details.Media);
    public bool CanReject => CanLoad && IsBridge && Source is not null && Displayed is not null && State is AniListDetailState.Ready or AniListDetailState.Preview;
    public bool CanRevoke => CanLoad && IsBridge && Source is not null && SavedUserTargetId is not null;
    public bool CanMore => CanLoad && State is AniListDetailState.Ready or AniListDetailState.Preview && Displayed is not null && PeoplePages.LastOrDefault()?.Details is { PeoplePage: < 10 } d && (d.MoreCharacters || d.MoreStaff);
    public double RestoreOffset { get; private set; }
    public long RestoreVersion { get; private set; }
    public Task OpenAsync(BangumiRelationItem item, CancellationToken cancellation = default)
    {
        pendingPage.Cancel(); active = true; history.Clear(); Item = item; Bridge = null; Source = null; Candidates = []; ClearDisplay();
        trustedBridge = unconfirmedPreview = false;
        bridgeFormat = null;
        RejectedIds = [];
        SavedUserTargetId = null;
        UserLinks = null; PendingReference = null; RelatedSelection = false;
        IncomingOrigin = IncomingRelation = null; SelectionReason = ""; State = AniListDetailState.Idle;
        RestoreOffset = 0; RestoreVersion++;
        return RunAsync(async token =>
        {
            if (item.Kind is not (BangumiRelationKind.Anime or BangumiRelationKind.Book)) throw new InvalidDataException("作品媒体类型不适用。");
            var bridge = await subjects.LoadAsync(item.Id, item.Kind, false, token); Require(token);
            Bridge = bridge; Source = AniListSource.From(bridge.Details);
            var savedLinks = reader is IMediaUserLinkReader links
                ? await links.ReadUserLinksAsync(MediaIdentityContext.From(Source), token) : null;
            Require(token);
            UserLinks = savedLinks;
            NotifyAll();
            if (item.Kind == BangumiRelationKind.Book && bridge.Details.BookFacts is { IsSeries: false, Isbns.Length: > 0 }
                && bridge.Details.ExternalLinks.Length == 0)
            { State = AniListDetailState.Ready; Message = "当前为单本出版资料，可查看出版信息与关联系列。"; return; }
            await MatchCoreAsync(null, false, token);
        }, cancellation);
    }
    public Task SearchAsync(string? query = null) => !CanLoad || Source is null || !IsBridge ? Task.CompletedTask
        : RunAsync(async token =>
        {
            PendingReference = null; RelatedSelection = false;
            if (query is not null && (query.Contains("://", StringComparison.Ordinal) || query.StartsWith("www.", StringComparison.OrdinalIgnoreCase)))
            {
                if (!AniListReference.TryParse(query.Trim(), out var reference)) throw new InvalidDataException("请粘贴完整的 https://anilist.co/anime/编号 或 /manga/编号 链接；也支持 MyAnimeList 作品链接。");
                query = query.Trim(); PendingReference = reference;
            }
            ClearDisplay(); trustedBridge = unconfirmedPreview = false; SelectionReason = "";
            await MatchCoreAsync(query, true, token);
        });
    private async Task MatchCoreAsync(string? query, bool refresh, CancellationToken token)
    {
        var match = await reader.MatchAsync(Source!, query, refresh, token); Require(token); Candidates = match.Candidates; RejectedIds = match.RejectedIds;
        if (match.Binding is { } binding)
        {
            if (binding.IsUserDecision) SavedUserTargetId = binding.MediaId;
            var details = await reader.LoadAsync(binding.MediaId, binding.Kind, false, 1, token); Require(token);
            if (binding.NeedsReview || binding.ConfirmedFormat is { Length: > 0 } format && details.Details.Media.Format != format
                || (binding.IsUserDecision ? !AniListMatching.ManualCompatible(Source!, details.Details.Media) : AniListMatching.Assess(Source!, details.Details.Media).Conflict))
            {
                Display(details); trustedBridge = false; unconfirmedPreview = true; State = AniListDetailState.Preview;
                SelectionReason = "条目预览 · 已保存关联需要复核";
                Message = "已保留原关联；作品类型、粒度或明确编号发生变化，请核对后重新确认。"; return;
            }
            Display(details); trustedBridge = true; unconfirmedPreview = false;
            bridgeFormat = binding.ConfirmedFormat is { Length: > 0 } savedFormat ? savedFormat : details.Details.Media.Format;
            State = AniListDetailState.Ready; SelectionReason = binding.Evidence; Message = details.Warning ?? "";
        }
        else
        {
            State = AniListDetailState.Choosing; Message = match.Notice ?? (Candidates.Length == 0
                ? "暂未找到对应条目，可用原文标题或 AniList 链接重试；Bangumi 资料仍可浏览。"
                : "请核对发行形式与年份，选择对应的 AniList 条目。");
        }
    }
    public Task PreviewAsync(int id) => !CanLoad || !IsBridge || Candidates.SingleOrDefault(x => x.Id == id) is not { } candidate ? Task.CompletedTask
        : RunAsync(async token =>
        {
            PendingReference = new(candidate.Id, candidate.Kind); RelatedSelection = false;
            var result = await reader.LoadAsync(candidate.Id, candidate.Kind, false, 1, token); Require(token);
            Display(result); trustedBridge = false; unconfirmedPreview = true;
            State = AniListDetailState.Preview; SelectionReason = "条目预览 · 尚未确认";
            Message = string.Join(" · ", AniListMatching.Assess(Source!, result.Details.Media).Evidence);
        });
    public Task ConfirmAsync() => !CanConfirm ? Task.CompletedTask : RunAsync(async token =>
    {
        await reader.ConfirmAsync(Source!, Displayed!.Details, token); Require(token);
        trustedBridge = true; unconfirmedPreview = false;
        bridgeFormat = Displayed!.Details.Media.Format;
        SavedUserTargetId = Displayed.Details.Media.Id;
        RejectedIds = RejectedIds.Where(id => id != Displayed.Details.Media.Id).ToArray();
        State = AniListDetailState.Ready; SelectionReason = "用户核对确认 · Bangumi → AniList"; Message = Displayed.Warning ?? "";
    });
    public Task RejectAsync() => !CanReject ? Task.CompletedTask : RunAsync(async token =>
    {
        var media = Displayed!.Details.Media;
        await reader.RejectAsync(Source!, media, token); Require(token);
        if (SavedUserTargetId == media.Id) SavedUserTargetId = null;
        trustedBridge = unconfirmedPreview = false; ClearDisplay(); SelectionReason = "";
        var match = await reader.FindCandidatesAsync(Source!, false, token); Require(token);
        Candidates = match.Candidates; RejectedIds = match.RejectedIds; State = AniListDetailState.Choosing;
        Message = "已取消此关联并排除自动匹配。仍可手动预览、核对后重新确认。";
    });
    public Task RevokeAsync() => !CanRevoke ? Task.CompletedTask : RunAsync(async token =>
    {
        await reader.RevokeAsync(Source!, SavedUserTargetId!.Value, token); Require(token);
        SavedUserTargetId = null; trustedBridge = unconfirmedPreview = false;
        ClearDisplay(); SelectionReason = ""; State = AniListDetailState.Choosing;
        Message = "已解除保存的关联并排除自动匹配。可按需查找其他条目。";
    });
    public Task ChooseAgainAsync()
    {
        if (!CanLoad || !IsBridge || Source is null) return Task.CompletedTask;
        return RunAsync(async token =>
        {
            ClearDisplay(); Candidates = []; SelectionReason = "";
            trustedBridge = unconfirmedPreview = false; NotifyAll();
            // Bypass the saved binding, while retaining native-title fallback.
            // Keep that binding until a different preview is actually confirmed.
            var match = await reader.FindCandidatesAsync(Source, false, token); Require(token);
            Candidates = match.Candidates; RejectedIds = match.RejectedIds; State = AniListDetailState.Choosing;
            Message = match.Notice ?? (Candidates.Length > 0 ? "请选择其他条目，确认之前保留原关联。" : "暂未找到其他候选，可输入原文标题或 AniList 链接查找。");
        });
    }
    public Task ExploreAsync(AniListRelation relation, double scrollOffset = 0)
    {
        if (!CanLoad || State != AniListDetailState.Ready || Displayed is null || history.Count >= 20
            || !Displayed.Details.Relations.Contains(relation)) return Task.CompletedTask;
        history.Push(new(Displayed, PeoplePages, State, SelectionReason, IncomingOrigin, IncomingRelation, scrollOffset, trustedBridge, unconfirmedPreview, bridgeFormat));
        IncomingOrigin = Displayed.Details.Media.Title; IncomingRelation = relation.Relation;
        ClearDisplay(relation.Media); SelectionReason = "AniList 原站作品关系";
        trustedBridge = unconfirmedPreview = false;
        RestoreOffset = 0; RestoreVersion++;
        return RunAsync(async token =>
        {
            var result = await reader.LoadAsync(relation.Media.Id, relation.Media.Kind, false, 1, token); Require(token);
            Display(result); State = AniListDetailState.Ready; Message = result.Warning ?? "";
        });
    }
    public bool GoBack()
    {
        if (!active || disposed || !history.TryPop(out var entry)) return false;
        pendingPage.Cancel(); pendingMedia = null; Displayed = entry.Result; PeoplePages = entry.Pages; State = entry.State; SelectionReason = entry.Reason;
        trustedBridge = entry.TrustedBridge; unconfirmedPreview = entry.UnconfirmedPreview;
        bridgeFormat = entry.BridgeFormat;
        IncomingOrigin = entry.Origin; IncomingRelation = entry.Relation; Message = Displayed?.Warning ?? "";
        RestoreOffset = entry.Offset; RestoreVersion++; NotifyAll(); return true;
    }
    public Task MoreAsync() => !CanMore || Media is null ? Task.CompletedTask : RunAsync(async token =>
    {
        var result = await reader.LoadAsync(Media.Id, Media.Kind, false, PeoplePages.Last().Details.PeoplePage + 1, token); Require(token);
        PeoplePages = PeoplePages.Append(result).ToArray(); State = resumeState; Message = result.Warning ?? "";
    }, preserveDisplayedOnFailure: true);
    public Task RefreshAsync() => !CanLoad ? Task.CompletedTask : Media is not { } media
        ? Item is { } item ? OpenAsync(item) : Task.CompletedTask : RunAsync(async token =>
        {
            var result = await reader.LoadAsync(media.Id, media.Kind, true, 1, token); Require(token); Display(result);
            if (IsBridge && !RelatedSelection && Source is { } source && ((SavedUserTargetId == media.Id
                ? !AniListMatching.ManualCompatible(source, result.Details.Media) : AniListMatching.Assess(source, result.Details.Media).Conflict)
                || trustedBridge && bridgeFormat is { } savedFormat && result.Details.Media.Format != savedFormat))
            {
                trustedBridge = false; unconfirmedPreview = true;
                State = AniListDetailState.Preview; SelectionReason = "条目预览 · 更新后来源证据不一致";
                Message = "更新后的作品类型、发行信息或编号与原关联不一致，请重新选择并核对。";
                return;
            }
            State = unconfirmedPreview ? AniListDetailState.Preview : AniListDetailState.Ready; Message = result.Warning ?? "";
        });
    private void Display(AniListResult result) { pendingMedia = null; Displayed = result; PeoplePages = [result]; }
    private void ClearDisplay(AniListMedia? target = null) { pendingMedia = target; Displayed = null; PeoplePages = []; }
    private async Task RunAsync(Func<CancellationToken, Task> action, CancellationToken cancellation = default, bool preserveDisplayedOnFailure = false)
    {
        if (disposed || !active || IsBusy) return;
        using var pending = pendingPage.Begin(out var version, cancellation);
        var oldState = State; resumeState = oldState; State = AniListDetailState.Loading;
        Message = Bridge is null ? "正在读取作品基础资料…" : "正在读取 AniList 资料…"; NotifyAll();
        bool Owns() => active && !disposed && pendingPage.Version == version;
        try { await action(pending.Token); if (!Owns() || pending.IsCancellationRequested) return; }
        catch (Exception e) when (e is OperationCanceledException || pending.IsCancellationRequested) { if (Owns()) { State = preserveDisplayedOnFailure ? oldState : AniListDetailState.Cancelled; Message = "已取消读取，已有资料保留。"; } }
        catch (Exception e)
        {
            if (!Owns() || pending.IsCancellationRequested) return;
            if (!preserveDisplayedOnFailure && e is AniListException { Failure: AniListFailure.Unavailable or AniListFailure.InvalidResponse or AniListFailure.ResponseTooLarge })
            {
                ClearDisplay(); trustedBridge = false;
                SelectionReason = unconfirmedPreview ? "条目预览 · 资料暂不可用" : "";
            }
            State = Displayed is not null ? oldState : AniListDetailState.Failed;
            Message = e is AniListException or BangumiRelationsException or InvalidDataException or IOException ? e.Message
                : Bridge is not null ? "AniList 资料暂时无法读取，Bangumi 资料仍可浏览。"
                : "作品基础资料暂时无法读取，请重试或返回选择其他条目。";
        }
        finally { pendingPage.Complete(pending); if (Owns()) NotifyAll(); }
    }
    private void Require(CancellationToken token) { token.ThrowIfCancellationRequested(); if (!active || disposed) throw new OperationCanceledException(token); }
    public void Cancel() { if (!IsBusy) return; pendingPage.Cancel(); State = Displayed is not null ? resumeState : AniListDetailState.Cancelled; Message = "已取消读取，已有资料保留。"; NotifyAll(); }
    public void Deactivate() { pendingPage.Cancel(); active = false; NotifyAll(); }
    public void Dispose() { if (disposed) return; Deactivate(); disposed = true; }
}
