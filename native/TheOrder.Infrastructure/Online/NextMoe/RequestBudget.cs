using System.Diagnostics;

namespace TheOrder.Infrastructure.Online;

// One catalog operation may contact multiple endpoints. Every step consumes
// the same time and retry budget, bound to the account captured on admission.
internal enum OnlineAcceptanceStage { BodyComplete, Parsed, Mapped, BeforeCache, AfterCache, BeforeReturn }

public sealed class RequestBudget : IDisposable
{
    private readonly CancellationTokenSource linked;
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private readonly TimeSpan duration;
    private CancellationTokenRegistration authCancellation;

    internal OnlineAuthSnapshot Auth { get; private set; }
    internal bool HasAuth { get; private set; }
    internal Action<OnlineAcceptanceStage>? Probe { get; set; }
    internal Func<TimeSpan>? Elapsed { get; set; }
    private Func<Action?>? admission;

    internal Action? ReleaseReservation { private get; set; }
    public CancellationToken Token => linked.Token;
    public TimeSpan Remaining => duration - (Elapsed?.Invoke() ?? elapsed.Elapsed);
    public int Retries { get; set; }

    public RequestBudget(TimeSpan duration, CancellationToken cancellation)
    {
        this.duration = duration;
        linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        linked.CancelAfter(duration);
    }

    internal void Attach(OnlineAuthSnapshot auth)
    {
        Auth = auth;
        HasAuth = true;
        authCancellation = auth.Changed.Register(() => linked.Cancel());
    }

    public void Check()
    {
        Token.ThrowIfCancellationRequested();
        if (Remaining <= TimeSpan.Zero) throw new OnlineException(OnlineFailure.Timeout);
    }

    internal void Checkpoint(OnlineAcceptanceStage stage)
    {
        Probe?.Invoke(stage);
        Check();
    }

    internal void DeferCache(Func<Action?> commit) => admission = commit;

    internal T Complete<T>(T value)
    {
        Action? rollback = null;
        try
        {
            Checkpoint(OnlineAcceptanceStage.BeforeCache);
            rollback = admission?.Invoke();
            Checkpoint(OnlineAcceptanceStage.AfterCache);
            Checkpoint(OnlineAcceptanceStage.BeforeReturn);
            return value;
        }
        catch
        {
            rollback?.Invoke();
            throw;
        }
    }

    public void Dispose()
    {
        ReleaseReservation?.Invoke();
        authCancellation.Dispose();
        linked.Dispose();
    }
}
