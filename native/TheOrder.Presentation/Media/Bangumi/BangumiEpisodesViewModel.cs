using TheOrder.Domain;

namespace TheOrder.Presentation;

public enum BangumiEpisodesState { Idle, Loading, Ready, Empty, Cancelled, Failed }

public sealed class BangumiEpisodesViewModel(IBangumiEpisodesReader reader) : ObservableState, IDisposable
{
    public const int MaximumDisplayedRows = 500;
    private readonly PageRequest pendingPage = new();

    public string? SubjectId { get; private set; }
    public long Version => pendingPage.Version;
    public BangumiEpisode[] Episodes { get; private set; } = [];
    public int? SelectedType { get; private set; }
    public BangumiEpisode[] VisibleEpisodes => BangumiEpisodeDisplay.Project(Episodes, SelectedType);
    public BangumiEpisodeTypeFilter[] TypeFilters => BangumiEpisodeDisplay.Filters(Episodes);
    public bool HasUnloadedEpisodes => Result is not null && NextOffset < Total;
    public BangumiEpisodesResult? Result { get; private set; }
    public BangumiEpisodesState State { get; private set; }
    public string Message { get; private set; } = "";
    public int NextOffset { get; private set; }
    public int Total => Result?.Page.Total ?? 0;
    public bool IsBusy => pendingPage.Pending;
    public bool CanLoad => pendingPage.Idle && SubjectId is not null;

    public bool CanMore => CanLoad && Result is not null && NextOffset < Total
        && NextOffset <= BangumiEpisodesService.MaximumOffset && Episodes.Length < MaximumDisplayedRows;

    public bool AtDisplayLimit => Result is not null && NextOffset < Total
        && (NextOffset > BangumiEpisodesService.MaximumOffset || Episodes.Length >= MaximumDisplayedRows);

    // Callers supply only the current, verified Bangumi animation identity. A
    // source switch always advances generation, including A -> B -> A.
    public void SetSource(string? verifiedBangumiId)
    {
        if (!pendingPage.Cancel()) return;
        SubjectId = CatalogIds.IsNumber(verifiedBangumiId) ? verifiedBangumiId : null;
        Episodes = [];
        Result = null;
        NextOffset = 0;
        SelectedType = null;
        State = BangumiEpisodesState.Idle;
        Message = "";
        NotifyAll();
    }

    public void SetType(int? type)
    {
        if (pendingPage.Closed || !BangumiEpisodeDisplay.ValidType(type) || SelectedType == type)
            return;
        SelectedType = type;
        NotifyAll();
    }

    public Task ExpandAsync() => Result is not null ? Task.CompletedTask : ReadAsync(false, false);

    public Task RefreshAsync() => ReadAsync(true, false);
    public Task MoreAsync() => CanMore ? ReadAsync(false, true) : Task.CompletedTask;

    private Task ReadAsync(bool refresh, bool append)
    {
        if (!CanLoad || SubjectId is not { } id) return Task.CompletedTask;
        var offset = append ? NextOffset : 0;
        return pendingPage.RunAsync(async token =>
        {
            State = BangumiEpisodesState.Loading;
            Message = "正在读取 Bangumi 章节目录…";
            NotifyAll();
            token.ThrowIfCancellationRequested();
            var result = await reader.LoadAsync(id, offset, refresh, token);
            token.ThrowIfCancellationRequested();
            if (!BangumiEpisodesService.Valid(id, offset, result.Page))
                throw new BangumiRelationsException(MetadataFailure.InvalidResponse, "章节资料与当前作品不一致。");
            Episodes = (append ? Episodes.Concat(result.Page.Episodes) : result.Page.Episodes)
                .DistinctBy(x => x.Id).Take(MaximumDisplayedRows).ToArray();
            var stale = result.IsStale || append && Result?.IsStale == true;
            Result = result with { IsStale = stale };
            NextOffset = offset + BangumiEpisodesService.PageSize;
            State = Episodes.Length == 0 ? BangumiEpisodesState.Empty : BangumiEpisodesState.Ready;
            Message = result.Warning ?? (stale
                ? "部分章节使用之前读取的资料；刷新目录可重新核对。"
                : State == BangumiEpisodesState.Empty ? "Bangumi 当前未收录章节目录。" : "");
            if (AtDisplayLimit)
                Message = (Message.Length > 0 ? Message + " " : "") + "本次已显示最多 500 项；完整章节目录可在 Bangumi 查看。";
        }, error =>
        {
            if (error is OperationCanceledException)
            {
                State = BangumiEpisodesState.Cancelled;
                Message = "已取消读取，可重试。";
            }
            else if (error is not null)
            {
                if (error is not BangumiRelationsException { Transient: true })
                {
                    Episodes = [];
                    Result = null;
                    NextOffset = 0;
                }
                State = BangumiEpisodesState.Failed;
                Message = error is BangumiRelationsException ? error.Message : "章节目录暂时无法读取，请重试。";
            }
            NotifyAll();
        });
    }

    public void Cancel()
    {
        if (!IsBusy || !pendingPage.Cancel()) return;
        State = BangumiEpisodesState.Cancelled;
        Message = "已取消读取，可重试。";
        NotifyAll();
    }

    public void Dispose()
    {
        pendingPage.Cancel(close: true);
        SubjectId = null;
        Episodes = [];
        Result = null;
    }
}
