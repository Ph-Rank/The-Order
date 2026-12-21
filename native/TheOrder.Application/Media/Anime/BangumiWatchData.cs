using System.IO.Compression;

namespace TheOrder.Application;

// A revision owns immutable compressed bytes and its exact-ID index. The same
// revision can pass through transport, validation, storage and queries without
// reparsing, even when a checked timestamp or an update warning changes.
public sealed class BangumiWatchDataset
{
    public string Repository { get; }
    public string Revision { get; }
    public DateTimeOffset UpdatedAtUtc { get; }
    public string Version { get; }
    public string Sha256 { get; }
    public ReadOnlyMemory<byte> GzipJson => bytes;
    private readonly byte[] bytes;
    private readonly Lazy<BangumiWatchIndex> index;
    internal BangumiWatchIndex Index => index.Value;

    public BangumiWatchDataset(string repository, string revision, DateTimeOffset updatedAtUtc,
        string version, string sha256, ReadOnlyMemory<byte> gzipJson)
    {
        (Repository, Revision, UpdatedAtUtc, Version, Sha256) = (repository, revision, updatedAtUtc, version, sha256);
        bytes = gzipJson.ToArray();
        index = new(() => BangumiWatchIndex.Parse(this));
    }

    public string SourceUrl => "https://github.com/" + Repository + "/blob/" + Revision + "/dist/data.json";
    public string DataVersion => Version + " · " + Revision[..10];

    public ReadOnlyMemory<byte> Decode()
    {
        if (Repository is not ("bangumi-data/bangumi-data" or "wan0ge/bangumi-data") || Revision is not { Length: 40 }
            || !Revision.All(char.IsAsciiHexDigit) || Version is not { Length: > 0 and <= 80 } ||
            !Sha256Hex.IsValid(Sha256)
            || GzipJson is not { Length: > 0 and <= 4 * 1024 * 1024 })
            throw new InvalidDataException("放送数据格式无效。");
        using var source = new MemoryStream(bytes, writable: false);
        using var gzip = new GZipStream(source, CompressionMode.Decompress);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        int size;
        while ((size = gzip.Read(buffer)) > 0)
        {
            if (output.Length + size > 12 * 1024 * 1024) throw new InvalidDataException("放送数据超过大小限制。");
            output.Write(buffer, 0, size);
        }
        var json = output.GetBuffer().AsMemory(0, (int)output.Length);
        if (!Sha256Hex.Bytes(json.Span).Equals(Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("放送数据校验失败。");
        return json;
    }

    internal BangumiWatchDataset WithBundledProvenance(BangumiWatchDataset? built)
    {
        if (built is null || Revision != built.Revision || Sha256 != built.Sha256) return this;
        if (Repository != built.Repository) throw new InvalidDataException("放送数据来源不一致。");
        // An identical revision still needs its own hash check. Keep the parsed
        // copy only if the cached metadata also agrees with the bundled proof.
        if (Version == built.Version && UpdatedAtUtc.EqualsExact(built.UpdatedAtUtc) &&
            bytes.AsSpan().SequenceEqual(built.bytes))
            return this;
        Validate();
        return built;
    }

    public static BangumiWatchDataset Create(string repository, string revision, DateTimeOffset updated,
        string version, byte[] json)
    {
        if (json.Length is < 1 or > 12 * 1024 * 1024) throw new InvalidDataException("放送数据超过大小限制。");
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, true))
            gzip.Write(json);
        return new(repository, revision, updated, version, Sha256Hex.Bytes(json),
            output.GetBuffer().AsMemory(0, (int)output.Length));
    }

    internal void Validate() => _ = index.Value;

    public (int InputItems, int IndexedItems, int RejectedRows, int RejectedSites,
        int AmbiguousIdentityKeys) Statistics() => Index.Statistics;
}

public sealed record BangumiWatchSnapshot(BangumiWatchDataset Primary, BangumiWatchDataset? Supplement,
    DateTimeOffset CheckedAtUtc, string? UpdateWarning = null)
{
    public BangumiWatchSnapshot Verified()
    {
        if (Primary?.Repository != "bangumi-data/bangumi-data" || Supplement is not null &&
            Supplement.Repository != "wan0ge/bangumi-data")
            throw new InvalidDataException("放送数据来源不一致。");
        Primary.Validate();
        Supplement?.Validate();
        return this;
    }

    public WatchDataResult Find(WatchDataQuery query) =>
        Verified().Primary.Index.Find(query, Supplement?.Index, UpdateWarning);
}

public sealed record WatchDataQuery(AnimeWatchIdentity Identity, string? Format = null, string? StartDate = null);

public enum WatchDataMatch
{
    Matched,
    MatchedNoBroadcast,
    NotRecorded,
    AmbiguousIdentity,
    IdentityConflict,
    GranularityConflict,
    MatchedFilteredBroadcast
}

public sealed record WatchDataResult(WatchLink[] Links, WatchDataMatch Match, string? Message, string DataVersion,
    int? RecordOrdinal = null, string? ItemType = null, string? Begin = null);

public interface IBangumiWatchSnapshotStore
{
    Task<BangumiWatchSnapshot?> ReadAsync(CancellationToken cancellation);

    Task WriteAsync(BangumiWatchSnapshot value, CancellationToken cancellation);
}

public interface IBangumiWatchDataProvider
{
    Task<BangumiWatchSnapshot> BuiltInAsync(CancellationToken cancellation);

    Task<BangumiWatchSnapshot> UpdateAsync(BangumiWatchSnapshot previous, CancellationToken cancellation);
}
