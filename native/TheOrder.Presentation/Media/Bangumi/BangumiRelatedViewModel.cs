using System.Collections.Immutable;
using TheOrder.Domain;

namespace TheOrder.Presentation;

public enum BangumiRelatedState { Idle, NoIdentity, Loading, Ready, Empty, Cancelled, Failed }

// A read-only page session. Its identity includes the local entry incarnation as well as
// the exact upstream anchor, so even an A -> B -> A navigation rejects A's first request.
public sealed class BangumiRelatedViewModel(IBangumiRelationsReader reader,
    IRelatedSemanticReader semantics, IRelatedGameIdentityReader identities,
    Func<BangumiRelationIdentity, bool>? isCurrent = null) : ObservableState, IDisposable
{
    private readonly PageRequest pendingPage = new();
    private bool active, expanded;
    private string missingReason = "尚无可靠的 Bangumi 作品编号。";

    public BangumiRelationIdentity? Identity { get; private set; }
    public BangumiRelationsLoadResult? Result { get; private set; }
    public BangumiRelatedState State { get; private set; } = BangumiRelatedState.Idle;
    public string Message { get; private set; } = "展开后读取 Bangumi 公开关联。";
    public bool IsExpanded => expanded;
    public bool IsBusy => State == BangumiRelatedState.Loading;
    public bool CanLoad => pendingPage.Idle && active && expanded && Identity is not null;
    public bool CanCancel => active && IsBusy;
    public bool HasResult => Result is not null;
    public ImmutableArray<BangumiRelationItem> Items => Result?.Snapshot.Items ?? [];

    // Each proof depends on one source. A catalog revision retires ID lookups;
    // a new relation snapshot retires reverse-edge evidence. Only these events
    // and navigation can start reads, never a view redraw.
    private readonly PageRequest edges = new(), games = new();
    private ImmutableArray<RelatedSemanticEvidence>? evidence;
    private ImmutableArray<RelatedGameIdentity>? matches;

    public ImmutableArray<RelatedSemanticEvidence> SemanticEvidence => evidence ?? [];
    public ImmutableArray<RelatedGameIdentity> GameIdentities => matches ?? [];
    public string? SemanticWarning { get; private set; }
    public string? GameIdentityWarning { get; private set; }
    public bool SemanticBusy => edges.Pending;
    public bool GameIdentityBusy => games.Pending;
    public WorkMetadata? Catalog { get; private set; }
    public ImmutableArray<CatalogEntityRef> CatalogRows => Catalog?.Presentation?.RelatedWorks ?? [];
    public ImmutableArray<RelatedWorkCard> Rows { get; private set; } = [];

    private void Reproject()
    {
        var next = RelatedWorksProjection.Build(CatalogRows, Items, SemanticEvidence, GameIdentities);
        if (!Rows.SequenceEqual(next)) Rows = next;
    }

    public void SetCatalog(WorkMetadata? work)
    {
        if (pendingPage.Closed || ReferenceEquals(Catalog, work)) return;
        games.Cancel();
        matches = null;
        GameIdentityWarning = null;
        Catalog = work;
        Reproject();
        ResumeEvidence();
        NotifyAll();
    }

    private void ReplaceResult(BangumiRelationsLoadResult? next)
    {
        if (ReferenceEquals(Result?.Snapshot, next?.Snapshot))
        {
            Result = next;
            return;
        }
        edges.Cancel();
        evidence = null;
        SemanticWarning = null;
        Result = next;
        Reproject();
    }

    public void ResumeEvidence(bool refreshGames = false)
    {
        if (!active || !expanded || Identity is not { } identity || !(isCurrent?.Invoke(identity) ?? true))
            return;
        if (refreshGames)
        {
            games.Cancel();
            GameIdentityWarning = null;
        }
        if (!games.Pending && (refreshGames || matches is null && GameIdentityWarning is null) && Catalog is not null)
        {
            var candidates = CatalogRows.Where(CatalogRelatedWorks.Eligible).DistinctBy(row => row.Id)
                .Take(64).ToImmutableArray();
            if (candidates.IsEmpty)
                matches = [];
            else
                Read(games, token => identities.LoadRelatedIdentitiesAsync(candidates, token),
                               value => matches = value, () => GameIdentityWarning = "部分作品尚未核验跨来源编号，暂时保留各来源条目。");
        }
        if (!edges.Pending && evidence is null && SemanticWarning is null && Result is { } source)
            Read(edges, token => semantics.LoadAsync(identity.SubjectId, source.Snapshot.Items, token),
                value => evidence = value, () => SemanticWarning = "部分关系尚未取得补充证据，按原站关系保守展示。");

        void Read<T>(PageRequest request, Func<CancellationToken, Task<ImmutableArray<T>>> load,
            Action<ImmutableArray<T>> accept, Action unavailable)
        {
            ImmutableArray<T> result = [];
            _ = request.RunAsync(async token => result = await load(token), error =>
            {
                if (active && Identity == identity && (isCurrent?.Invoke(identity) ?? true))
                {
                    if (error is null)
                    {
                        accept(result);
                        Reproject();
                    }
                    else if (error is not OperationCanceledException) unavailable();
                }
                NotifyAll();
            });
        }
    }

    public void SetContext(BangumiRelationIdentity? identity, string? reason = null)
    {
        if (pendingPage.Closed) return;
        var explanation = string.IsNullOrWhiteSpace(reason) ? "尚无可靠的 Bangumi 作品编号。" : reason;
        if (identity == Identity && (identity is not null || explanation == missingReason))
        {
            if (!active)
            {
                active = true;
                if (identity is null)
                {
                    State = BangumiRelatedState.NoIdentity;
                    Message = explanation;
                }
                NotifyAll();
            }
            return;
        }
        if (!pendingPage.Cancel()) return;
        active = true;
        expanded = false;
        Identity = identity;
        missingReason = explanation;
        games.Cancel();
        ReplaceResult(null);
        State = identity is null ? BangumiRelatedState.NoIdentity : BangumiRelatedState.Idle;
        Message = identity is null ? explanation : "展开后读取 Bangumi 公开关联。";
        NotifyAll();
    }

    public Task ExpandAsync()
    {
        if (pendingPage.Closed || !active) return Task.CompletedTask;
        expanded = true;
        if (Identity is null)
        {
            State = BangumiRelatedState.NoIdentity;
            Message = missingReason;
            NotifyAll();
            return Task.CompletedTask;
        }
        ResumeEvidence();
        NotifyAll();
        return Result is not null && State is BangumiRelatedState.Ready or BangumiRelatedState.Empty
            ? Task.CompletedTask : LoadAsync(false);
    }

    public void Collapse()
    {
        if (pendingPage.Closed) return;
        expanded = false;
        Cancel();
        NotifyAll();
    }

    public Task RefreshAsync() => LoadAsync(true);

    private async Task LoadAsync(bool forceRefresh)
    {
        if (!CanLoad || Identity is not { } identity) return;
        if (!(isCurrent?.Invoke(identity) ?? true))
        {
            InvalidateContext();
            NotifyAll();
            return;
        }
        await pendingPage.RunAsync(async token =>
        {
            State = BangumiRelatedState.Loading;
            Message = HasResult ? "正在刷新 Bangumi 公开关联，当前结果仍可查看…" : "正在读取 Bangumi 公开关联…";
            NotifyAll();
            var result = await reader.LoadAsync(identity, forceRefresh, token);
            token.ThrowIfCancellationRequested();
            if (!(isCurrent?.Invoke(identity) ?? true)) return;
            if (!BangumiRelationsService.Valid(identity, result.Snapshot))
                throw new InvalidDataException("Bangumi 返回的作品编号或关联列表无效。");
            ReplaceResult(result);
            State = result.Snapshot.Items.IsEmpty ? BangumiRelatedState.Empty : BangumiRelatedState.Ready;
            Message = ResultMessage(result);
        }, error =>
        {
            if (error is OperationCanceledException)
            {
                State = BangumiRelatedState.Cancelled;
                Message = CancelledMessage();
            }
            else if (error is not null && (isCurrent?.Invoke(identity) ?? true))
            {
                State = BangumiRelatedState.Failed;
                Message = (error is BangumiRelationsException ? error.Message : "Bangumi 关联读取未完成，请稍后重试。")
                    + (HasResult ? " 已保留上次结果。" : "");
            }
            // Library identity can change before its next visual notification.
            else if (State == BangumiRelatedState.Loading) InvalidateContext();
            ResumeEvidence();
            NotifyAll();
        });
    }

    private static string ResultMessage(BangumiRelationsLoadResult result)
    {
        var snapshot = result.Snapshot;
        var parts = new List<string>();
        if (snapshot.Items.IsEmpty)
            parts.Add(snapshot.UnsupportedCount > 0 ? "这四类中暂无可公开读取的关联作品。" : "Bangumi 暂无可公开读取的关联作品。");
        parts.Add((result.FromCache ? result.IsStale ? "较早缓存" : "缓存" : "已更新")
            + $" · {snapshot.FetchedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}");
        if (snapshot.Truncated) parts.Add("关联较多，当前展示部分结果。");
        if (snapshot.UnsupportedCount > 0) parts.Add($"另有 {snapshot.UnsupportedCount} 项其他类型。");
        if (!string.IsNullOrWhiteSpace(result.Warning)) parts.Add(result.Warning);
        return string.Join(" ", parts);
    }

    private string CancelledMessage() => HasResult ? "已取消刷新，保留上次结果。" : "已取消读取，可重新加载。";

    private void InvalidateContext()
    {
        pendingPage.Cancel();
        games.Cancel();
        Identity = null;
        ReplaceResult(null);
        expanded = false;
        State = BangumiRelatedState.Cancelled;
        missingReason = Message = "作品关联已变化，请重新展开后读取。";
    }

    public void Cancel()
    {
        if (!IsBusy || !pendingPage.Cancel()) return;
        State = BangumiRelatedState.Cancelled;
        Message = CancelledMessage();
        NotifyAll();
    }

    public void CancelPending()
    {
        games.Cancel();
        edges.Cancel();
        Cancel();
    }

    public void Deactivate()
    {
        if (pendingPage.Closed) return;
        active = expanded = false;
        CancelPending();
        NotifyAll();
    }

    public void Dispose()
    {
        if (!pendingPage.Cancel(close: true)) return;
        active = expanded = false;
        games.Cancel(close: true);
        edges.Cancel(close: true);
    }
}
