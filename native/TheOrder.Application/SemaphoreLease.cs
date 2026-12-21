namespace TheOrder.Application;

// Keep the release in the lexical scope that acquired the permit. A cancelled
// wait creates no lease. Use directly in a using declaration, never copy it.
public readonly struct SemaphoreLease : IDisposable
{
    private readonly SemaphoreSlim semaphore;

    private SemaphoreLease(SemaphoreSlim semaphore) => this.semaphore = semaphore;

    public static async ValueTask<SemaphoreLease> EnterAsync(SemaphoreSlim semaphore,
        CancellationToken cancellation = default)
    {
        await semaphore.WaitAsync(cancellation).ConfigureAwait(false);
        return new(semaphore);
    }

    // No waiting or queuing: a periodic scan may skip a turn, a plugin edit reports Busy.
    public static SemaphoreLease? TryEnter(SemaphoreSlim semaphore, CancellationToken cancellation = default) =>
        semaphore.Wait(0, cancellation) ? new(semaphore) : null;

    public void Dispose() => semaphore.Release();
}
