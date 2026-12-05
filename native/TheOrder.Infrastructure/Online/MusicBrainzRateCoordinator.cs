namespace TheOrder.Infrastructure.Online;

public sealed class MusicBrainzRateCoordinator(TimeProvider? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    public static MusicBrainzRateCoordinator Shared { get; } = new();
    private readonly SpacedRequestQueue queue = new(TimeSpan.FromSeconds(1.1), clock, delay);
    public Task<IDisposable> EnterAsync(CancellationToken cancellation) => queue.EnterAsync(cancellation);
    public void Backoff(TimeSpan value) => queue.PostponeUntil(queue.Clock.GetUtcNow() + value);
}
