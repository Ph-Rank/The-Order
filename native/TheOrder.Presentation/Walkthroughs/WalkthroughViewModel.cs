using System.Collections.Immutable;
using TheOrder.Domain;

namespace TheOrder.Presentation;

public sealed class WalkthroughViewModel(IWalkthroughReader reader,
    Func<long>? authGeneration = null, Func<bool>? sourceCurrent = null) : ObservableState, IDisposable
{
    private readonly PageRequest request = new();

    private long Auth => authGeneration?.Invoke() ?? 0;
    private WalkthroughPage listing = WalkthroughPage.Empty;

    public string? WorkId { get; private set; }
    public ImmutableArray<WalkthroughSummary> Items => listing.Items;
    public WalkthroughDocument? Document { get; private set; }
    public string? SelectedId { get; private set; }
    public string? NextCursor => listing.NextCursor;
    public bool Busy => request.Pending;
    public bool IsSourceCurrent => sourceCurrent?.Invoke() != false;
    public string Message { get; private set; } = "读取当前作品的网络攻略，可按路线阅读或查看概览。";
    public long Version => request.Version;

    public void SetSource(string? workId)
    {
        if (!request.Cancel()) return;
        WorkId = CatalogIds.IsNextMoe(workId) ? workId : null;
        Clear();
        Message = WorkId is null ? "先为此作品关联 NextMoe 资料，再读取网络攻略。" : "读取当前作品的网络攻略，可按路线阅读或查看概览。";
        Notify();
    }

    public Task RefreshAsync() => LoadAsync(null);
    public Task NextAsync() => NextCursor is null ? Task.CompletedTask : LoadAsync(NextCursor);

    private void Clear()
    {
        listing = WalkthroughPage.Empty;
        Document = null;
        SelectedId = null;
    }

    private Task LoadAsync(string? cursor)
    {
        if (!request.Idle || WorkId is not { } workId) return Task.CompletedTask;
        bool append = cursor is not null;
        if (!append) Clear();
        Message = append ? "正在读取下一页攻略…" : "正在读取对应作品的攻略…";
        // A known local work follows the direct-details contract. Discovery filtering is separate.
        return ReadAsync(token => reader.ListAsync(workId, cursor, true, token), page =>
        {
            listing = listing.Append(page, workId, 500);
            Message = Items.IsEmpty ? "此作品暂无可读取的网络攻略；这不代表其他版本或来源没有攻略。"
                : $"找到 {Items.Length} 份攻略，选择一份阅读。";
        }, "攻略列表结构不受支持，已有资料保持不变。");
    }

    public Task SelectAsync(string id)
    {
        if (request.Closed || WorkId is not { } workId || !Items.Any(g => g.Id == id))
            return Task.CompletedTask;
        SelectedId = id;
        Document = null;
        Message = "正在读取攻略步骤与路线图…";
        return ReadAsync(token => reader.ReadAsync(id, workId, true, token), document =>
        {
            if (document.Summary.Id != id || document.Summary.WorkId != workId)
                throw new InvalidDataException();
            Document = document;
            Message = $"已载入 {document.Segments.Length} 条路线段、{document.Segments.Sum(s => s.Steps.Length)} 个步骤。";
        }, "攻略结构不受支持，未显示不完整路线。");
    }

    private Task ReadAsync<T>(Func<CancellationToken, Task<T>> read, Action<T> apply, string malformed)
    {
        long auth = Auth;
        bool Current() => auth == Auth && IsSourceCurrent;
        return request.RunAsync(async token =>
        {
            Notify();
            if (token.IsCancellationRequested || !Current()) return;
            var result = await read(token);
            if (!token.IsCancellationRequested && Current()) apply(result);
        }, error =>
        {
            if (!Current())
            {
                Invalidate();
                return;
            }
            Message = error switch
            {
                OperationCanceledException => "读取已取消，可以重试。",
                OnlineException online => Failure(online.Failure),
                InvalidDataException => malformed,
                null => Message,
                _ => "攻略读取未完成，请重试。"
            };
            Notify();
        }, handles: error => error is OnlineException or InvalidDataException);
    }

    public void Invalidate()
    {
        if (request.Closed) return;
        Clear();
        Message = "作品或账号已变化，请重新读取攻略。";
        request.Cancel();
        Notify();
    }

    public void Cancel()
    {
        if (!request.Cancel()) return;
        Message = "读取已取消，可以重试。";
        Notify();
    }

    private static string Failure(OnlineFailure failure) => failure switch
    {
        OnlineFailure.NotFound => "攻略当前不可见或已移除，请核对作品关联与资料源访问状态。",
        OnlineFailure.Offline or OnlineFailure.Timeout => "网络攻略读取失败，请检查网络后重试。",
        OnlineFailure.RateLimited or OnlineFailure.QuotaExceeded => "攻略服务暂时限流，请稍后重试。",
        OnlineFailure.InvalidResponse or OnlineFailure.ResponseTooLarge => "攻略数据过大或结构不受支持，未显示不完整路线。",
        _ => "攻略暂未能读取，请检查资料源访问状态后重试。"
    };

    private void Notify() => Changed("");
    public void Dispose() => request.Cancel(close: true);
}
