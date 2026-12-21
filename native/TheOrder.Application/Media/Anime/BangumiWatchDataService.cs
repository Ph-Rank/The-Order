namespace TheOrder.Application;

// One bounded index and a weekly, on-demand update. No timer, recursive fetch,
// credentials, library writes, or unowned background task.
public sealed class BangumiWatchDataService(IBangumiWatchDataProvider provider, IBangumiWatchSnapshotStore store,
    Func<DateTimeOffset>? clock = null) : IAsyncDisposable
{
    public static readonly TimeSpan UpdateInterval = TimeSpan.FromDays(7);
    private readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly SemaphoreSlim gate = new(1);
    private BangumiWatchSnapshot? snapshot;
    private bool disposed;

    public async Task<WatchDataResult> ReadAsync(WatchDataQuery query, CancellationToken cancellation)
    {
        using var gateLease = await SemaphoreLease.EnterAsync(gate, cancellation).ConfigureAwait(false);
        var current = await CurrentAsync(cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        return current.Find(query);
    }

    public async Task<bool> UpdateIfDueAsync(CancellationToken cancellation)
    {
        using var gateLease = await SemaphoreLease.EnterAsync(gate, cancellation).ConfigureAwait(false);
        var previous = await CurrentAsync(cancellation).ConfigureAwait(false);
        var current = now();
        if (current - previous.CheckedAtUtc < UpdateInterval) return false;
        BangumiWatchSnapshot next;
        try
        {
            next = await provider.UpdateAsync(previous, cancellation).ConfigureAwait(false);
            await Task.Run(next.Verified, cancellation).ConfigureAwait(false);
            var before = previous.Primary.Statistics();
            var after = next.Primary.Statistics();
            if (after.InputItems < before.InputItems * .75 || after.IndexedItems < before.IndexedItems * .75)
                throw new InvalidDataException("放送目录不完整。");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException or
            HttpRequestException or OperationCanceledException or ArgumentException)
        {
            next = previous with { UpdateWarning = "放送站点数据暂未更新，继续使用已保存的数据。" };
        }
        next = next with { CheckedAtUtc = current };
        cancellation.ThrowIfCancellationRequested();
        // The old durable snapshot survives a failed replacement. Once an
        // atomic write begins the store completes it, preserving consistency.
        try
        {
            await store.WriteAsync(next, cancellation).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // Throttle a completed check in memory even if the store was unavailable.
            // Keep the last committed payload and never mark a cancelled check as done.
            cancellation.ThrowIfCancellationRequested();
            snapshot = previous with { CheckedAtUtc = current };
            return false;
        }
        snapshot = next;
        return true;
    }

    private async Task<BangumiWatchSnapshot> CurrentAsync(CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (snapshot is not null) return snapshot;
        var built = await provider.BuiltInAsync(cancellation).ConfigureAwait(false);
        try
        {
            var cached = await store.ReadAsync(cancellation).ConfigureAwait(false);
            if (cached is not null && cached.Primary.UpdatedAtUtc >= built.Primary.UpdatedAtUtc &&
                cached.CheckedAtUtc <= now().AddMinutes(5))
            {
                snapshot = await Task.Run(() =>
                {
                    var candidate = cached with
                    {
                        Primary = cached.Primary.WithBundledProvenance(built.Primary),
                        Supplement = cached.Supplement?.WithBundledProvenance(built.Supplement)
                    };
                    return candidate.Verified();
                }, cancellation).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException or
            UnauthorizedAccessException or ArgumentException)
        { }
        snapshot ??= await Task.Run(built.Verified, cancellation).ConfigureAwait(false);
        return snapshot;
    }

    public async ValueTask DisposeAsync()
    {
        using var gateLease = await SemaphoreLease.EnterAsync(gate).ConfigureAwait(false);
        disposed = true;
        snapshot = null;
    }
}
