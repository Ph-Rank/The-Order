using System.Diagnostics;
using System.IO.Compression;

namespace TheOrder.Infrastructure.Recognition;

// Loaded on demand on a worker. A cancelled/invalid load never publishes a partial index.
public sealed partial class TitleIndex(Func<Stream> open) : ITitleIndex
{
    private readonly record struct ReadmeTitle(int Order, string Key, string Value);

    private sealed record Loaded(ImmutableArray<TitleIndexRecord> Rows, Dictionary<string, int[]> Names,
        ILookup<ulong, ReadmeTitle> Readme, HashSet<string> References, int TitleCount);

    private readonly SemaphoreSlim load = new(1, 1);
    private volatile Loaded? current;

    public int RecordCount => current?.Rows.Length ?? 0;
    public int TitleCount => current?.TitleCount ?? 0;
    public double LoadMilliseconds { get; private set; }

    public async Task<bool> ContainsReferenceAsync(string reference, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(reference) || reference.Length > 100)
            throw new InvalidDataException("索引编号查询无效。");
        var snapshot = await LoadAsync(cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        return snapshot.References.Contains(reference);
    }

    public async Task<ImmutableArray<string>> FindReadmeTitlesAsync(ImmutableArray<string> headings,
        CancellationToken cancellation)
    {
        if (headings.Length > 300 || headings.Any(h => h.Length > 3000))
            throw new InvalidDataException("说明标题查询超过上限。");
        if (headings.IsEmpty) return [];
        var snapshot = await LoadAsync(cancellation).ConfigureAwait(false);
        return await Task.Run(() =>
        {
            var result = new List<string>();
            var prefixes = new HashSet<ulong>();
            var matches = new List<ReadmeTitle>(3);
            foreach (var heading in headings)
            {
                cancellation.ThrowIfCancellationRequested();
                var key = TitleMatching.EvidenceKey(heading);
                prefixes.Clear();
                matches.Clear();
                // Every indexed title is at least seven UTF-16 code units. Only prefixes
                // occurring in the heading can contribute, regardless of script or encoding.
                for (var i = 0; i <= key.Length - 7; i++)
                {
                    var prefix = Prefix(key.AsSpan(i));
                    if (!prefixes.Add(prefix)) continue;
                    foreach (var title in snapshot.Readme[prefix])
                    {
                        cancellation.ThrowIfCancellationRequested();
                        // The bucket follows original priority. A later match cannot
                        // displace any of the three titles already ahead of it.
                        if (matches.Count == 3 && title.Order >= matches[2].Order) break;
                        if (!key.Contains(title.Key, StringComparison.Ordinal)) continue;
                        if (matches.Count == 3) matches.RemoveAt(2);
                        int position = matches.Count;
                        while (position > 0 && matches[position - 1].Order > title.Order) position--;
                        matches.Insert(position, title);
                    }
                }
                if (matches.Count > 0 && matches.All(m => matches[0].Key.Contains(m.Key, StringComparison.Ordinal)))
                    result.Add(matches[0].Value);
            }
            cancellation.ThrowIfCancellationRequested();
            return RecognitionIdentityBuilder.Names(result);
        }, cancellation).ConfigureAwait(false);
    }

    private static ulong Prefix(ReadOnlySpan<char> key)
        => ((ulong)key[0] << 48) | ((ulong)key[1] << 32) | ((ulong)key[2] << 16) | key[3];

    private async Task<Loaded> LoadAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (current is { } cached) return cached;
        using var loadLease = await SemaphoreLease.EnterAsync(load, cancellation).ConfigureAwait(false);
        return current ??= await Task.Run(() => Read(cancellation), cancellation).ConfigureAwait(false);
    }

    public async Task<ImmutableArray<IndexCandidate>> FindAsync(ImmutableArray<string> names,
        CancellationToken cancellation)
    {
        if (names.Length > 40 || names.Any(n => n.Length > 500)) throw new InvalidDataException("索引查询超过上限。");
        var snapshot = await LoadAsync(cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        if (names.IsEmpty) return [];
        return await Task.Run(() =>
        {
            var found = new SortedDictionary<int, string>();
            foreach (var name in names)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!snapshot.Names.TryGetValue(TitleMatching.IndexKey(name), out var rows)) continue;
                foreach (var row in rows)
                {
                    found.TryAdd(row, name);
                    if (found.Count >= RecognitionIdentity.MaxCandidates) break;
                }
                if (found.Count >= RecognitionIdentity.MaxCandidates) break;
            }
            return found.Select(pair => new IndexCandidate(pair.Key, snapshot.Rows[pair.Key], pair.Value, true))
                .ToImmutableArray();
        }, cancellation).ConfigureAwait(false);
    }

    private Loaded Read(CancellationToken cancellation)
    {
        var watch = Stopwatch.StartNew();
        using var source = open();
        using var compressed = Bounded(source, 8 * 1024 * 1024, cancellation);
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using var expanded = Bounded(gzip, 32 * 1024 * 1024, cancellation);
        using var document = JsonDocument.Parse(expanded.GetBuffer().AsMemory(0, (int)expanded.Length),
            new() { MaxDepth = 16 });
        cancellation.ThrowIfCancellationRequested();
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("version", out var version) ||
            version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out int v) || v != 1 ||
            !root.TryGetProperty("records", out var records) || records.ValueKind != JsonValueKind.Array ||
            records.GetArrayLength() > 150000)
            throw new InvalidDataException("本地标题索引格式不正确。");
        var result = ImmutableArray.CreateBuilder<TitleIndexRecord>(records.GetArrayLength());
        var lookup = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var readmeNames = new Dictionary<string, string>(StringComparer.Ordinal);
        var references = new HashSet<string>(StringComparer.Ordinal);
        int titleCount = 0;
        foreach (var row in records.EnumerateArray())
        {
            cancellation.ThrowIfCancellationRequested();
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("names", out var n) ||
                !row.TryGetProperty("references", out var r) || n.ValueKind != JsonValueKind.Array ||
                r.ValueKind != JsonValueKind.Array)
                continue;
            var item = new TitleIndexRecord(ReadStrings(n, 500), ReadStrings(r, 100));
            int index = result.Count;
            result.Add(item);
            titleCount += item.Names.Length;
            references.UnionWith(item.References);
            foreach (var name in item.Names)
            {
                var key = TitleMatching.IndexKey(name);
                if (key.Length == 0) continue;
                if (!lookup.TryGetValue(key, out var rows)) lookup.Add(key, rows = []);
                if (rows.Count == 0 || rows[^1] != index) rows.Add(index);
                if (key.Length is >= 7 and <= 160) readmeNames[key] = name;
            }
        }
        cancellation.ThrowIfCancellationRequested();
        var readme = readmeNames.OrderByDescending(p => p.Key.Length)
            .Select((p, order) => new ReadmeTitle(order, p.Key, p.Value)).ToLookup(p => Prefix(p.Key));
        var loaded = new Loaded(result.ToImmutable(),
            lookup.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.Ordinal),
            readme, references, titleCount);
        cancellation.ThrowIfCancellationRequested();
        LoadMilliseconds = watch.Elapsed.TotalMilliseconds;
        return loaded;
    }

    private static ImmutableArray<string> ReadStrings(JsonElement array, int maxLength)
    {
        if (array.GetArrayLength() > 100) throw new InvalidDataException("本地标题索引行超过上限。");
        var values = ImmutableArray.CreateBuilder<string>(array.GetArrayLength());
        foreach (var element in array.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String || element.GetString() is not { } value ||
                value.Length > maxLength)
                throw new InvalidDataException("本地标题索引行超过上限。");
            values.Add(value);
        }
        return values.MoveToImmutable();
    }

    private static MemoryStream Bounded(Stream stream, int maximum, CancellationToken cancellation)
    {
        var result = new MemoryStream();
        try
        {
            var buffer = new byte[16384];
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                int n = stream.Read(buffer, 0, Math.Min(buffer.Length, maximum + 1 - (int)result.Length));
                if (n == 0) break;
                if (result.Length + n > maximum) throw new InvalidDataException("本地标题索引过大。");
                result.Write(buffer, 0, n);
            }
            cancellation.ThrowIfCancellationRequested();
            result.Position = 0;
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }
}
