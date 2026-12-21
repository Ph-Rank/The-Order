using TheOrder.Domain;

namespace TheOrder.Platform.Windows;

public sealed partial class WindowsWalkthroughSessions
{
    private async Task<(WalkthroughPage Page, string? Warning)> FirstPageAsync(
        string work, CancellationToken cancellation)
    {
        var empty = WalkthroughPage.Empty;
        if (!CatalogIds.IsNextMoe(work)) return (empty, "尚未关联网络资料，也没有找到本地攻略或说明文件。");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        budget.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            // Known works are opened directly independently of discovery filtering.
            return (await reader.ListAsync(work, null, true, budget.Token)
                .WaitAsync(budget.Token).ConfigureAwait(false), null);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return (empty, "攻略服务暂未响应。");
        }
        catch (OnlineException error)
        {
            return (empty, Failure(error.Failure));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or ArgumentException)
        {
            return (empty, "网络攻略暂不可用。");
        }
    }

    private async Task LoadAsync(GuideSession session, (WalkthroughPage Page, string? Warning)? prepared)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        try
        {
            lock (gate)
                if (!Current(session)) return;
            var (first, warning) = prepared ?? await FirstPageAsync(session.WorkId, session.Token).ConfigureAwait(false);
            var listing = WalkthroughPage.Empty.Append(first, session.WorkId, GuideOverlayWire.MaximumSources);
            if (listing.NextCursor is not null)
            {
                lock (gate)
                {
                    if (!Current(session)) return;
                    session.PublishGuides(listing.Items);
                    if (session.NetworkDocument is { } loading) session.Write(loading);
                }
            }
            budget.CancelAfter(PreparationTimeout);
            while (listing.NextCursor is { } cursor)
            {
                budget.Token.ThrowIfCancellationRequested();
                var page = await reader.ListAsync(session.WorkId, cursor, true, budget.Token)
                    .WaitAsync(budget.Token).ConfigureAwait(false);
                listing = listing.Append(page, session.WorkId, GuideOverlayWire.MaximumSources);
            }
            Task open;
            lock (gate)
            {
                if (!Current(session)) return;
                session.PublishGuides(listing.Items);
                // Pagination may finish after the reader has already chosen a guide or another tab.
                if (session.Revision != 0)
                {
                    if (session.NetworkDocument is { } selected) session.Write(selected);
                    return;
                }
                int page = session.ReaderRevision == 0 ? InitialOverlayPage(session) : OverlayChannel.Network;
                open = page == OverlayChannel.Network ? Task.CompletedTask : ChangeChannelAsync(session, page);
            }
            await open.ConfigureAwait(false);
            if (!session.Guides.IsEmpty)
                await SelectAsync(session, 0, budget.Token).ConfigureAwait(false);
            else SelectionFailed(session, 0, warning ?? "此作品暂无网络攻略。可切换本地攻略或说明文件。");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ReadFailed(session, 0, error, budget);
        }
    }

    private async Task SelectAsync(GuideSession session, int index, CancellationToken preparation = default)
    {
        long revision = -1;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(session.Token, preparation);
        budget.CancelAfter(PreparationTimeout);
        try
        {
            WalkthroughSummary guide;
            lock (gate)
            {
                if (!Current(session) || index < 0 || index >= session.Guides.Length ||
                    preparation.CanBeCanceled && session.Revision != 0)
                    return;
                guide = session.Guides[index];
                session.Selected = index;
                revision = ++session.Revision;
                session.ReadFailure = null;
                session.Write(new(session.Title, "正在读取攻略…"));
            }
            var document = await reader.ReadAsync(guide.Id, session.WorkId, true, budget.Token)
                .WaitAsync(budget.Token).ConfigureAwait(false);
            GuideFlowLayout? flow = null;
            if (flowLayout is not null)
                try
                {
                    flow = await flowLayout.CreateAsync(document, budget.Token)
                        .WaitAsync(budget.Token).ConfigureAwait(false);
                }
                catch (Exception error) when (error is not OutOfMemoryException &&
                    !session.Token.IsCancellationRequested)
                { /* Body remains usable if optional layout fails. */ }
            lock (gate)
            {
                if (!Current(session) || revision != session.Revision) return;
                session.Write(new(session.Title, Guide: document, Flow: flow));
                ReportReady(session);
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            ReadFailed(session, revision, error, budget);
        }
    }

    private void ReadFailed(GuideSession session, long revision, Exception error, CancellationTokenSource budget)
    {
        if (session.Token.IsCancellationRequested) return;
        // Version zero is the list request. Positive versions identify an explicit source.
        bool listing = revision == 0;
        string step = listing ? "攻略准备" : "攻略读取";
        var message = error switch
        {
            OperationCanceledException when budget.IsCancellationRequested =>
                step + "超时，本次快捷键不可用；可先在网络攻略中阅读，下次启动时重试。",
            OperationCanceledException => step + "已中断，本次快捷键不可用；可先在网络攻略中阅读。",
            OnlineException online => Failure(online.Failure),
            IOException or InvalidDataException or ArgumentException => listing
                ? "攻略数据暂不可用，游戏启动和计时不受影响。"
                : "攻略过大或结构不受支持，已保留游戏运行。",
            _ => "攻略准备未能完成，本次快捷键不可用；可先在网络攻略中阅读。"
        };
        SelectionFailed(session, revision, message);
    }

    private void SelectionFailed(GuideSession session, long revision, string message)
    {
        lock (gate)
        {
            if (!Current(session) || session.Revision != revision) return;
            if (session.Chat is not null)
                message = message.Replace("本次快捷键不可用", "可切换对话继续使用阅读窗口", StringComparison.Ordinal);
            session.Write(new(session.Title, message));
            if (session.Channel != OverlayChannel.Network) return;
            session.ReadFailure = message;
            ReportReady(session);
            if (!session.Local.Guides.IsEmpty && session.ReaderRevision == 0)
                Track(ChangeChannelAsync(session, OverlayChannel.Local));
        }
    }

    private static string Failure(OnlineFailure failure) => failure switch
    {
        OnlineFailure.NotFound => "攻略当前不可见或已移除，请核对作品关联与资料源访问状态。",
        OnlineFailure.RateLimited or OnlineFailure.QuotaExceeded => "攻略服务暂时限流，请稍后重新启动攻略会话。",
        OnlineFailure.Offline or OnlineFailure.Timeout => "攻略读取失败，请检查网络后重试。",
        _ => "攻略暂未能读取，游戏启动和计时不受影响。"
    };
}
