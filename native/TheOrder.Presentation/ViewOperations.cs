namespace TheOrder.Presentation;

// UI callbacks can start disposal synchronously, even before work reaches its first await.
// Stop admits no further work and joins the exact operations still active at that point.
internal sealed class ViewOperations : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private readonly HashSet<Task> pending = [];

    public CancellationToken Token => lifetime.Token;
    private Task? drain;

    public bool Stopped => drain is not null;

    // A request rejected during shutdown did not produce a result.
    public async Task<T?> Run<T>(Func<Task<T>> work)
    {
        T? result = default;
        await Run(async () => { result = await work(); });
        return result;
    }

    public async Task Run(Func<Task> work)
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (pending)
        {
            if (Stopped) return;
            pending.Add(finished.Task);
        }
        try
        {
            await work();
        }
        catch (Exception error)
        {
            lock (pending)
                if (Stopped) finished.SetException(error);
            throw;
        }
        finally
        {
            lock (pending) pending.Remove(finished.Task);
            finished.TrySetResult();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (pending)
        {
            if (drain is not null) return new(drain);
            drain = Task.WhenAll(pending);
        }
        return CancelAndDrainAsync();
    }

    private async ValueTask CancelAndDrainAsync()
    {
        using (lifetime)
        {
            try
            {
                lifetime.Cancel();
            }
            finally
            {
                await drain!;
            }
        }
    }
}

// Unlike a replaceable page read, a command owns its place until the write
// or cancellation has actually finished. Observers may drain from the very
// first Busy notification, or start another command from the idle notification.
public sealed class ViewCommand
{
    private Task pending = Task.CompletedTask;
    private CancellationTokenSource? current;

    public Task Pending => pending;
    public bool Busy => current is not null;

    public void Cancel() => current?.Cancel();

    public Task Run(Func<CancellationToken, Task> work, Action? completed = null,
        CancellationToken cancellation = default)
    {
        if (Busy) return pending;
        return Track(ref pending, ExecuteAsync);

        async Task ExecuteAsync()
        {
            using var request = current = cancellation.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellation)
                : new CancellationTokenSource();
            try
            {
                await work(request.Token);
            }
            finally
            {
                current = null;
                completed?.Invoke();
            }
        }
    }

    // Result-bearing commands must check admission before starting. An unrelated
    // command may join Pending, but must never receive this command's result.
    public async Task<T> SubmitAsync<T>(Func<CancellationToken, Task<T>> work, Action completed,
        CancellationToken cancellation = default)
    {
        if (Busy) throw new InvalidOperationException("Another command owns this slot.");
        T result = default!;
        await Run(async token => { result = await work(token); }, completed, cancellation);
        return result;
    }

    // Publish before calling either async body, never assign its result after re-entry.
    public static Task Track(ref Task slot, Func<Task> start)
    {
        var started = new TaskCompletionSource<Task>();
        var task = slot = started.Task.Unwrap();
        try
        {
            started.SetResult(start());
        }
        catch (Exception error)
        {
            started.SetException(error);
        }
        return task;
    }
}
