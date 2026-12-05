namespace TheOrder.Presentation;

// UI-thread owner. Invalidation advances even on A -> B -> A. The async caller owns
// disposal of its source, so cancellation never disposes a token still in use.
internal sealed class PageRequest
{
    private CancellationTokenSource? current;
    public long Version { get; private set; }
    public bool Pending => current is not null;

    public CancellationTokenSource Begin(out long version, CancellationToken cancellation = default)
    {
        Cancel();
        version = Version;
        return current = cancellation.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(cancellation) : new();
    }

    public void Cancel()
    {
        Version++;
        var previous = current;
        current = null;
        previous?.Cancel();
    }

    public void Complete(CancellationTokenSource source)
    {
        if (ReferenceEquals(current, source)) current = null;
    }
}
