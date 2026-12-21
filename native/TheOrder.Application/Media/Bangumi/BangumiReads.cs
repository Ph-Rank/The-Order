namespace TheOrder.Application;

// A service owns one set of pending refreshes. Memory hits never displace a refresh.
// Capture the access generation before I/O, not when the remote call finally starts.
internal sealed class BangumiReads(BangumiAccessContext? access, Func<DateTimeOffset>? clock)
{
    private readonly BangumiAccessContext authorization = access ?? new();

    public MetadataRequests Requests { get; } = new();
    private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;

    public bool Future(DateTimeOffset stamp) => stamp > Now.AddMinutes(5);

    public bool Usable(DateTimeOffset stamp) => !Future(stamp) && Now - stamp <= TimeSpan.FromDays(7);

    public bool Fresh(DateTimeOffset stamp) => Now - stamp < TimeSpan.FromHours(1);

    public Read Begin(CancellationToken cancellation) => new(this, authorization.Capture(), cancellation);

    public sealed class Read(BangumiReads owner, BangumiAccessSnapshot lease, CancellationToken cancellation)
        : IDisposable
    {
        private readonly CancellationTokenSource linked = CancellationTokenSource
            .CreateLinkedTokenSource(cancellation, lease.Changed);
        private MetadataRequests.Request? claim;

        public CancellationToken Token => linked.Token;
        public string Scope => lease.Scope;

        public void Check()
        {
            Token.ThrowIfCancellationRequested();
            owner.authorization.RequireCurrent(lease);
        }

        public void Claim(string target, bool refresh = true) => claim = owner.Requests.Claim(target, refresh);

        public bool OwnsKey => claim is { Current: true };

        // A refresh can span the age limit or be superseded by an explicit denial.
        public bool CanFallback(DateTimeOffset fetched)
        {
            Check();
            return (claim is null || claim.Current) && owner.Usable(fetched);
        }

        public async Task<string?> PersistAsync(Func<Task> save, string? warning = null)
        {
            if (!CanCommit()) return null;
            try
            {
                await save().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!Token.IsCancellationRequested && !CanCommit()) { }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or
                InvalidDataException or System.Text.Json.JsonException)
            {
                return warning;
            }
            return null;
        }

        public bool CanCommit()
        {
            return !Token.IsCancellationRequested && !lease.Expired && owner.authorization.IsCurrent(lease) && OwnsKey;
        }

        public void Dispose()
        {
            claim?.Dispose();
            linked.Dispose();
        }
    }
}
