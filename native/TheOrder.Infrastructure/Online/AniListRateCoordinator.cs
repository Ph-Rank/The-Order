namespace TheOrder.Infrastructure.Online;

// The service's degraded 30/minute limit applies even before it returns rate headers.
public sealed class AniListRateCoordinator(TimeProvider? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    public static AniListRateCoordinator Shared { get; } = new();
    private readonly SpacedRequestQueue queue = new(TimeSpan.FromSeconds(2.1), clock, delay);
    public Task<IDisposable> EnterAsync(CancellationToken cancellation) => queue.EnterAsync(cancellation);

    public void Observe(int? limit, int? remaining, DateTimeOffset? reset, TimeSpan? retry)
    {
        if (limit is > 0) queue.Spacing = TimeSpan.FromSeconds(Math.Max(2.1, 60.0 / limit.Value + .1));
        var until = retry is { } wait ? queue.Clock.GetUtcNow() + wait
            : remaining == 0 ? reset ?? queue.Clock.GetUtcNow().AddMinutes(1) : default;
        if (remaining == 0 && reset > until) until = reset.Value;
        queue.PostponeUntil(until);
    }
}
