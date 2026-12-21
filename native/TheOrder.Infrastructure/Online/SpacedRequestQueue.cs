namespace TheOrder.Infrastructure.Online;

// Each service owns its own queue. The lease spans the response so observations from
// that response affect the next request, even when several pages share the service.
public sealed class SpacedRequestQueue(TimeSpan initialSpacing, TimeProvider? clock = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private readonly SemaphoreSlim serial = new(1);
    private long? lastStart;
    private DateTimeOffset blockedUntil;

    internal TimeProvider Clock { get; } = clock ?? TimeProvider.System;
    internal TimeSpan Spacing { get; set; } = initialSpacing;

    internal void Backoff(TimeSpan wait)
    {
        var now = Clock.GetUtcNow();
        if (wait > TimeSpan.Zero)
            PostponeUntil(wait < DateTimeOffset.MaxValue - now ? now + wait : DateTimeOffset.MaxValue);
    }

    internal void PostponeUntil(DateTimeOffset until)
    {
        if (until > blockedUntil) blockedUntil = until;
    }

    internal async Task<IDisposable> EnterAsync(CancellationToken cancellation)
    {
        await serial.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            while (true)
            {
                var spacing = lastStart is { } last ? Spacing - Clock.GetElapsedTime(last) : TimeSpan.Zero;
                var cooldown = blockedUntil - Clock.GetUtcNow();
                var wait = spacing > cooldown ? spacing : cooldown;
                if (wait <= TimeSpan.Zero) break;
                // A valid HTTP date can be farther away than Task.Delay accepts.
                await (delay ?? Task.Delay)(wait > TimeSpan.FromDays(1)
                    ? TimeSpan.FromDays(1)
                    : wait, cancellation).ConfigureAwait(false);
            }
            cancellation.ThrowIfCancellationRequested();
            lastStart = Clock.GetTimestamp();
            return new Lease(serial);
        }
        catch
        {
            serial.Release();
            throw;
        }
    }

    private sealed class Lease(SemaphoreSlim serial) : IDisposable
    {
        private int disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0) serial.Release();
        }
    }
}
