namespace TheOrder.Presentation;

// UI-thread, at most one request per surface. Changing the source retires the request
// even for A -> B -> A. Readers check the token before publishing intermediate data.
// Only the owner can publish completion, after Pending has been cleared for re-entry.
public sealed class PageRequest
{
    private CancellationTokenSource? current;

    public long Version { get; private set; }
    public bool Pending => current is not null;
    public bool Closed { get; private set; }
    public bool Idle => !Closed && !Pending;

    // Close admission before callbacks can reopen a disposed page. False if
    // already closed or cancellation synchronously started a different request.
    public bool Cancel(bool close = false)
    {
        if (Closed) return false;
        Closed = close;
        var retired = ++Version;
        var previous = current;
        current = null;
        previous?.Cancel(); // A reader may still need its token until it unwinds.
        return retired == Version;
    }

    public async Task RunAsync(Func<CancellationToken, Task> action, Action<Exception?> completed,
        CancellationToken cancellation = default, Func<Exception, bool>? handles = null)
    {
        if (Closed) return;
        using var owner = cancellation.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellation)
            : new();
        Version++;
        var previous = current;
        current = owner;
        Exception? failure = null;
        try
        {
            previous?.Cancel();
            if (current == owner) await action(owner.Token);
        }
        catch (Exception e)
        {
            failure = e;
            if (e is not OperationCanceledException && handles?.Invoke(e) == false) throw;
        }
        finally
        {
            if (current == owner)
            {
                current = null;
                completed(owner.IsCancellationRequested && failure is not OperationCanceledException
                    ? new OperationCanceledException(owner.Token) : failure);
            }
        }
    }
}
