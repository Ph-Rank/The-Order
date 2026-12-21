using System.Collections.ObjectModel;

namespace TheOrder.Presentation;

// A refresh replaces rows only when content changed. Appends keep the collection
// bound to WinUI and advance the cursor only after the last notification.
internal sealed class CatalogRows<T>(int limit, Func<T, string> id, IEqualityComparer<T>? comparer = null)
{
    private readonly HashSet<string> cursors = new(StringComparer.Ordinal);
    private readonly HashSet<string> published = new(StringComparer.Ordinal);

    public ObservableCollection<T> Items { get; private set; } = [];
    public bool Full => Items.Count >= limit;
    public string? Next { get; private set; }

    // ObservableCollection cannot be cleared from its own Add handler when
    // another listener (e.g. a bound list) is present. Drain it on unwind.
    private bool notifying, retired;

    public void Retire()
    {
        retired = true;
        if (!notifying) Items.Clear();
    }

    public void Publish(IEnumerable<T> rows, bool append, string? next, CancellationToken token)
    {
        // Finish projection before touching accepted data. A cancelled append may
        // retry the same page, skipping precisely the rows already on screen.
        var batch = rows.Where(row => !append || !published.Contains(id(row)))
            .DistinctBy(id).Take(append ? limit - Items.Count : limit).ToArray();
        token.ThrowIfCancellationRequested();
        if (append)
        {
            notifying = true;
            try
            {
                foreach (var row in batch)
                {
                    published.Add(id(row));
                    Items.Add(row);
                    token.ThrowIfCancellationRequested();
                }
            }
            finally
            {
                notifying = false;
                if (retired) Items.Clear();
            }
        }
        else
        {
            cursors.Clear();
            if (!Items.SequenceEqual(batch, comparer))
            {
                Items = new(batch);
                published.Clear();
                foreach (var row in batch) published.Add(id(row));
            }
        }
        Next = next is not null && cursors.Add(next) ? next : null;
    }
}
