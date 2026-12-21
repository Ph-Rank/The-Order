namespace TheOrder.Application;

// Caller owns synchronization. Peek keeps inspection separate from actual use.
// Both limits and recency change together, including on replacement and release.
public sealed class RecentCache<TKey, TValue>(int capacity, long byteLimit = long.MaxValue)
    where TKey : notnull where TValue : class?
{
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Item, long Size)>> index = [];
    private readonly LinkedList<(TKey Key, TValue Item, long Size)> recency = [];

    public long Bytes { get; private set; }
    public int Count => index.Count;

    // A cached "no cover" is distinct from a miss.
    public bool TryPeek(TKey key, out TValue? item)
    {
        var node = index.GetValueOrDefault(key);
        item = node?.Value.Item;
        return node is not null;
    }

    public TValue? Peek(TKey key) => index.GetValueOrDefault(key)?.Value.Item;

    public TValue? Get(TKey key)
    {
        if (!index.TryGetValue(key, out var node)) return null;
        if (node.Next is not null)
        {
            recency.Remove(node);
            recency.AddLast(node);
        }
        return node.Value.Item;
    }

    public void Put(TKey key, TValue value, long size = 0)
    {
        if (capacity <= 0 || size > byteLimit) return;
        Remove(key);
        while (Count >= capacity || Bytes > byteLimit - size) Remove(recency.First!.Value.Key);
        index.Add(key, recency.AddLast((key, value, size)));
        Bytes += size;
    }

    public void Remove(TKey key)
    {
        if (!index.Remove(key, out var node)) return;
        Bytes -= node.Value.Size;
        recency.Remove(node);
    }

    public void Clear()
    {
        index.Clear();
        recency.Clear();
        Bytes = 0;
    }
}
