using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TheOrder.Application.Migrations;

public sealed class MigrationPlan
{
    internal MigrationPlan(ImportDataset dataset, string targetDigest, string targetScope,
        ImmutableArray<ImportRow> rows,
        ImmutableArray<ImportReviewDecision> reviews)
    {
        Dataset = dataset;
        TargetDigest = targetDigest;
        TargetScope = targetScope;
        Rows = rows;
        Reviews = reviews.IsDefault ? [] : reviews;
        Id = ImportHash.Of(new
        {
            policy = 5,
            dataset.Manager,
            dataset.Format,
            dataset.DocumentDigest,
            dataset.SourceTimeZone,
            Reviews,
            normalized = ImportHash.Of(dataset.Games),
            targetDigest,
            targetScope,
            rows = rows.Select(r => new
            {
                r.RecordKey,
                r.Match,
                r.Action,
                r.TargetKey,
                r.Reasons,
                r.Fields,
                r.CandidateKeys,
                r.StatusBefore,
                r.StatusAfter,
                r.HumanReviewed,
                reviewTargets = r.ReviewCandidates.Select(c => c.TargetKey)
            })
        });
    }

    public string Id { get; }
    public string TargetDigest { get; }
    public string TargetScope { get; }
    public ImmutableArray<ImportRow> Rows { get; }
    public ImportDataset Dataset { get; }
    public ImmutableArray<ImportReviewDecision> Reviews { get; }
    internal IEnumerable<ImportRow> Operations => Rows.Where(row => row.Applies);

    internal ImmutableArray<LibraryEntry> Project(ImmutableArray<LibraryEntry> entries, Func<string> now,
        CancellationToken cancellation)
    {
        // Source games and decisions have identical order. Only inserts append.
        ImmutableArray<LibraryEntry>.Builder? results = null;
        var assigned = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < Rows.Length; i++)
        {
            cancellation.ThrowIfCancellationRequested();
            var row = Rows[i];
            if (!row.Applies) continue;
            if (!assigned.Add(row.GameId)) throw new InvalidDataException("同一次导入不能把多个来源记录合并到同一条目。");
            results ??= entries.ToBuilder();
            if (row.Destination is { } target)
            {
                if ((uint)target.Index >= entries.Length || entries[target.Index].Id != target.Id)
                    throw new StaleLibraryRequestException();
                results[target.Index] = MigrationProjection.Apply(row, Dataset.Games[i], Dataset,
                    entries[target.Index], now());
            }
            else results.Add(MigrationProjection.Apply(row, Dataset.Games[i], Dataset, null, now()));
        }
        return results?.ToImmutable() ?? entries;
    }
}

public static class ImportHash
{
    public static string Bytes(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public static string Text(string text) => Bytes(Encoding.UTF8.GetBytes(text));
    public static string Of<T>(T value) => Bytes(JsonSerializer.SerializeToUtf8Bytes(value));

    internal static string TargetKey(LibraryEntry entry) => Text(entry.Id)[..20];

    public static string Key(string manager, string sourceId) => Text(manager + "\0" + sourceId)[..20];

    public static string GuidFor(string input) => new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(input)).AsSpan(0, 16))
        .ToString("D");

    public static string Snapshot(ImmutableArray<LibraryEntry> entries, ILibraryCodec codec) =>
        Bytes(codec.Encode(entries, "2000-01-01T00:00:00.000Z"));
}
