using TheOrder.Domain;

namespace TheOrder.Infrastructure.Online;

public sealed partial class NextMoeCatalog
{
    // A work and its release pages have independent 32-entry / 8 MiB limits.
    // Only an explicit refresh of the first release page invalidates siblings.
    private readonly PageCache<WorkMetadata> details = new(transport, clock);
    private readonly PageCache<CatalogReleasesPage> editions = new(transport, clock);

    public void ClearCache()
    {
        details.Clear();
        editions.Clear();
    }

    // null is a work detail, "" starts a release listing, subsequent cursors are nonempty.
    private readonly record struct PageKey(string Work, string? Cursor = null);

    private sealed class PageCache<T>(CatalogTransport transport, Func<DateTimeOffset>? clock) where T : class
    {
        private sealed record Entry(PageKey Key, T Value, DateTimeOffset Until, int Bytes, long Auth);

        // Ordered, so entries with the same expiry evict oldest first. At most 32.
        private ImmutableArray<Entry> pages = [];
        private readonly Dictionary<PageKey, RequestBudget> pending = [];

        public void Clear()
        {
            lock (pending)
            {
                pages = [];
                pending.Clear();
            }
        }

        private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;

        public Task<T> LoadAsync(PageKey key, bool refresh, Func<RequestBudget, Task<(T Value, int Bytes)>> load,
            CancellationToken cancellation) => transport.Operation(async request =>
        {
            var hit = transport.ReadCurrent(request, () => Reserve(key, refresh, request));
            if (hit is not null) return hit;
            var (value, bytes) = await load(request).ConfigureAwait(false);
            request.Checkpoint(OnlineAcceptanceStage.Mapped);
            request.DeferCache(() =>
                Admit(request, new(key, value, Now.AddMinutes(5), bytes, request.Auth.Generation)));
            return value;
        }, cancellation);

        private T? Reserve(PageKey key, bool refresh, RequestBudget request)
        {
            lock (pending)
            {
                if (!refresh)
                {
                    foreach (var entry in pages)
                        if (entry.Key == key && entry.Auth == request.Auth.Generation && entry.Until > Now)
                            return entry.Value;
                }
                if (refresh && key.Cursor == "")
                {
                    pages = pages.RemoveAll(page => page.Key.Work == key.Work);
                    foreach (var prior in pending.Keys.Where(k => k.Work == key.Work).ToArray())
                        pending.Remove(prior);
                }
                pending[key] = request;
                request.ReleaseReservation = () =>
                {
                    lock (pending)
                        if (pending.GetValueOrDefault(key) == request) pending.Remove(key);
                };
                return null;
            }
        }

        private Action? Admit(RequestBudget request, Entry entry)
        {
            lock (pending)
            {
                request.Check();
                if (pending.GetValueOrDefault(entry.Key) != request) return null;
                var before = pages;
                var next = pages.RemoveAll(page => page.Key == entry.Key);
                int bytes = next.Sum(p => p.Bytes) + entry.Bytes;
                while (next.Length >= 32 || bytes > CatalogTransport.MaximumBytes)
                {
                    var oldest = next.MinBy(page => page.Until)!;
                    bytes -= oldest.Bytes;
                    next = next.Remove(oldest);
                }
                var accepted = next.Add(entry);
                pages = accepted;
                // Roll back evictions as well as the new entry, unless ClearCache intervened.
                return () =>
                {
                    lock (pending)
                        if (pages == accepted) pages = before;
                };
            }
        }
    }
}
