using System.Collections.Immutable;
using System.Security.Cryptography;
using TheOrder.Infrastructure.Legacy;
using TheOrder.Infrastructure.Recognition;

namespace TheOrder.Performance;

internal static class CodecAndIndex
{
    // For this mode the third argument is the repository's data directory.
    public static async Task RunAsync(string output, string data, int[] counts)
    {
        var codec = new NativeLibraryCodec();
        var results = new List<object>();
        foreach (var count in counts)
        {
            var entries = Program.Dataset(count);
            var bytes = codec.Encode(entries, Program.Date);
            var decode = await Program.Measure("decode", 1, 7, () =>
            {
                var decoded = codec.Decode(bytes);
                Program.Need(decoded.Length == count && decoded[^1].Name == entries[^1].Name, "Invalid decode");
                return Task.CompletedTask;
            });
            var encode = await Program.Measure("encode", 1, 7, () =>
            {
                Program.Need(codec.Encode(entries, Program.Date).AsSpan().SequenceEqual(bytes), "Non-deterministic encode");
                return Task.CompletedTask;
            });
            results.Add(new { count, bytes = bytes.Length, sha256 = Convert.ToHexString(SHA256.HashData(bytes)), decode, encode });
            Program.Write(Path.Combine(output, "codec.json"), results);
        }

        var path = Path.Combine(data, "title-index.json.gz");
        TitleIndex Fresh() => new(() => File.OpenRead(path));
        var comparisons = Enumerable.Range(0, 100)
            .Select(i => (Local: $"星空の𠮷と約束 {i} The Stellar Voyage Original Story",
                Other: $"星空の𠮷の約束 {i} The Stellar Voyage Alternative Story")).ToArray();
        var score = await Program.Measure("compare-100", 1, 11, () =>
        {
            foreach (var pair in comparisons)
                Program.Need(TitleMatching.Compare(pair.Local, pair.Other).Score > 0, "Invalid score");
            return Task.CompletedTask;
        });
        var load = await Program.Measure("index-load", 1, 7, async () =>
        {
            var index = Fresh();
            await index.FindAsync([], default);
            Program.Need(index.RecordCount > 1000 && index.TitleCount >= index.RecordCount, "Invalid title index");
        });
        var shared = Fresh();
        await shared.FindAsync([], default);
        var headings = Enumerable.Range(0, 40).Select(i => $"合成说明 {i:d3} 未收录篇章 abcdefghi 运行说明").ToImmutableArray();
        var readme = await Program.Measure("readme-40", 1, 11, async () =>
        {
            await shared.FindReadmeTitlesAsync(headings, default);
        });
        // Keep all observed instances alive so later collections cannot reclaim an earlier
        // index and invalidate a delta. Shared runtime pools can still grow or be trimmed.
        var retained = new List<TitleIndex> { shared };
        var increments = new List<long>();
        for (var i = 0; i < 4; i++)
        {
            long before = GC.GetTotalMemory(true);
            var next = Fresh();
            await next.FindAsync([], default);
            retained.Add(next);
            increments.Add(GC.GetTotalMemory(true) - before);
        }
        GC.KeepAlive(retained);
        Program.Write(Path.Combine(output, "recognition-index.json"), new { shared.RecordCount, shared.TitleCount,
            sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), retainedManagedIncrements = increments, load, readme, score });
    }
}
