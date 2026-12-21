namespace TheOrder.Application;

public sealed class OnlineLibraryClient(OfflineLibraryClient offline, IOnlineCatalog catalog)
{
    public async Task<ClientResult> AddAsync(string workId, CancellationToken cancellation)
    {
        try
        {
            var work = await catalog.DetailsAsync(workId, false, cancellation).ConfigureAwait(false);
            return ClientResult.FromCommit(await offline.Required().AddAsync(work, cancellation).ConfigureAwait(false));
        }
        catch (Exception e) when (ClientResult.WriteFailure(e) is { } failure)
        {
            return failure;
        }
    }

    public async Task<ClientResult> RefreshAsync(string gameId, CancellationToken cancellation,
        Func<LibraryEntry, WorkMetadata, CancellationToken, Task<bool>>? confirmRedirect = null)
    {
        var library = offline.Required();
        var snapshot = library.Snapshot;
        var entry = snapshot.Find(gameId);
        if (entry?.Metadata is null)
            return new(ClientOutcome.ValidationFailure, UiText.Get("此条目尚未关联在线作品。"));
        if (MetadataMixing.NextMoeId(entry) is not { } originalId)
            return new(ClientOutcome.ValidationFailure, "请在「游玩记录、攻略与资料源」中重新获取直接资料，或先关联 NextMoe 目录作品。");
        // The UI supplies a confirmation callback for a verified catalog redirect.
        try
        {
            await using var token = await library.BeginRequestAsync(gameId, snapshot, cancellation);
            var work = await catalog.DetailsAsync(originalId, true, cancellation);
            if (work.Id != originalId)
            {
                if (!CatalogIds.IsNextMoe(work.Id))
                    return new(ClientOutcome.ValidationFailure, "NextMoe 返回的作品编号无效。");
                if (library.Snapshot.Entries.Any(other => other.Id != gameId && other.Metadata?.Id == work.Id))
                    return new(ClientOutcome.Conflict, $"书架上已有作品关联到 #{work.Id}。请在书架核对两部作品。");
                if (confirmRedirect is null)
                    return new(ClientOutcome.Conflict, $"请确认把 NextMoe 关联从 #{originalId} 更新至 #{work.Id}。");
                if (!await confirmRedirect(entry, work, cancellation))
                    return new(ClientOutcome.Cancelled, "已取消更新作品关联。");
                return ClientResult.FromCommit(await library.CommitCatalogRedirectAsync(
                    gameId, originalId, work, token, cancellation).ConfigureAwait(false));
            }
            return ClientResult.FromCommit(await library.CommitLinkAsync(gameId, work, token,
                preserveName: true, preserveMergedName: true, cancellation: cancellation).ConfigureAwait(false));
        }
        catch (Exception e) when (ClientResult.WriteFailure(e) is { } failure)
        {
            return failure;
        }
    }

    public Task<ClientResult> RemoveWishlistAsync(string gameId, CancellationToken cancellation)
        => offline.CommitAsync(store => store.DeleteWishlistAsync(gameId, cancellation));
}
