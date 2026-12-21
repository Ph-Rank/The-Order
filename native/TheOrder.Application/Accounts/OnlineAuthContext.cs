namespace TheOrder.Application;

public readonly record struct OnlineAuthSnapshot(long Generation, CancellationToken Changed);

// Process-local identity only: never a secret, credential hash, or persistent user identifier.
public sealed class OnlineAuthContext
{
    private readonly object gate = new();
    private long generation;
    private int mutations;
    private CancellationTokenSource changed = new();
    private TaskCompletionSource? waiting;

    public long Generation { get { lock (gate) return generation; } }

    private readonly SemaphoreSlim serial = new(1, 1);

    internal ValueTask<SemaphoreLease> EnterAsync(CancellationToken cancellation) =>
        SemaphoreLease.EnterAsync(serial, cancellation);

    internal async Task ChangeAsync(Func<CancellationToken, Task> change, CancellationToken cancellation)
    {
        CancellationTokenSource old;
        ValueTask<SemaphoreLease> turn;
        lock (gate)
        {
            generation++;
            old = changed;
            changed = new();
            mutations++;
            // Reserve the write before notifying readers. Their cancellation
            // callbacks can synchronously request another account change.
            turn = EnterAsync(cancellation);
        }
        SemaphoreLease? lease = null;
        try
        {
            try
            {
                old.Cancel();
            }
            finally
            {
                lease = await turn.ConfigureAwait(false);
            }
            await change(cancellation).ConfigureAwait(false);
        }
        finally
        {
            old.Dispose();
            lease?.Dispose();
            lock (gate)
            {
                if (--mutations == 0)
                {
                    waiting?.TrySetResult();
                    waiting = null;
                }
            }
        }
    }

    public async Task<OnlineAuthSnapshot> CaptureAsync(CancellationToken cancellation)
    {
        while (true)
        {
            Task wait;
            lock (gate)
            {
                cancellation.ThrowIfCancellationRequested();
                if (mutations == 0) return new(generation, changed.Token);
                waiting ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = waiting.Task;
            }
            await wait.WaitAsync(cancellation).ConfigureAwait(false);
        }
    }

    public T Accept<T>(OnlineAuthSnapshot snapshot, Func<T> action)
    {
        lock (gate)
        {
            if (mutations != 0 || snapshot.Generation != generation)
                throw new OperationCanceledException(snapshot.Changed);
            snapshot.Changed.ThrowIfCancellationRequested();
            return action();
        }
    }
}
