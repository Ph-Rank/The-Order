namespace TheOrder.Application;

public sealed record CatalogBrowsePreference(bool ShowNsfw = false);

// Runtime browsing intent is separate from library data, recognition and image selection.
public sealed class CatalogBrowsePolicy
{
    private readonly object gate = new();
    private CatalogBrowseScope value = new(0, false);
    public event Action? Changed;

    public CatalogBrowseScope Capture() { lock (gate) return value; }

    public void Set(bool showNsfw)
    {
        lock (gate)
        {
            if (value.ShowNsfw == showNsfw) return;
            value = new(value.Generation + 1, showNsfw);
        }
        Changed?.Invoke();
    }

    public void Check(CatalogBrowseScope scope, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (scope != Capture())
            throw new OperationCanceledException("Catalog browsing preference changed", cancellation);
    }
}

public readonly record struct CatalogBrowseScope(long Generation, bool ShowNsfw);
