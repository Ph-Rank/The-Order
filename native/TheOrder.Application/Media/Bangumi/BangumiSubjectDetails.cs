namespace TheOrder.Application;

// Public, read-only subject data. Subject identity is provider + numeric id + media
// type; neither these fields nor the cache participate in library matching or edits.
public sealed record BangumiSubjectDetails(string Id, BangumiRelationKind Kind, string Title,
    string OriginalTitle, string? CoverUrl, string Summary, string? ReleaseDate, string? Platform,
    int? EpisodeCount, double? Score, int? RatingCount, DateTimeOffset FetchedAtUtc)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ChineseTitle { get; init; }

    public string Url => "https://bgm.tv/subject/" + Id;
    public BangumiMusicFacts? MusicFacts { get; init; }
    public BangumiBookFacts? BookFacts { get; init; }
    public ImmutableArray<string> ExternalLinks { get; init; } = [];
    public bool HasAmbiguousExternalIdentity { get; init; }
}

public sealed record BangumiSubjectDetailsResult(BangumiSubjectDetails Details, bool FromCache,
    bool IsStale, string? Warning);

public interface IBangumiSubjectDetailsProvider
{
    Task<BangumiSubjectDetails> FetchAsync(string subjectId, BangumiRelationKind expectedKind,
        CancellationToken cancellation);
}

public interface IBangumiSubjectDetailsReader
{
    Task<BangumiSubjectDetailsResult> LoadAsync(string subjectId, BangumiRelationKind expectedKind,
        bool forceRefresh, CancellationToken cancellation);
}

public interface IBangumiSubjectDetailsCache
{
    Task<BangumiSubjectDetails?> ReadAsync(string scope, string subjectId, BangumiRelationKind kind,
        CancellationToken cancellation);

    Task WriteAsync(string scope, BangumiSubjectDetails value, Func<bool> canCommit, CancellationToken cancellation);

    Task RemoveAsync(string scope, string subjectId, BangumiRelationKind kind, Func<bool> canCommit,
        CancellationToken cancellation);
}

// Bounded display metadata, scoped to the active Bangumi access lease. The optional
// disposable Profile cache survives restarts; it never contains user decisions or tokens.
public sealed class BangumiSubjectDetailsService(IBangumiSubjectDetailsProvider provider,
    Func<DateTimeOffset>? clock = null, BangumiAccessContext? access = null,
    IBangumiSubjectDetailsCache? cache = null) : IBangumiSubjectDetailsReader
{
    public const int MaximumEntries = 64, MaximumSummaryLength = 32768;
    private readonly BangumiReads reads = new(access, clock);
    private readonly RecentCache<string, BangumiSubjectDetails> saved = new(MaximumEntries);

    public static bool Valid(string subjectId, BangumiRelationKind expectedKind, BangumiSubjectDetails? value)
        => CatalogIds.IsNumber(subjectId) && Enum.IsDefined(expectedKind)
        && value is not null && value.Id == subjectId && value.Kind == expectedKind
        && MediaFields.Line(value.Title, 2000, false) && MediaFields.Line(value.OriginalTitle, 2000) &&
            MediaFields.Text(value.Summary, MaximumSummaryLength)
        && (value.ChineseTitle is null || MediaFields.Line(value.ChineseTitle, 2000))
        && (value.CoverUrl is null || BangumiRelationsService.ValidCoverUrl(value.CoverUrl))
        && (value.ReleaseDate is null || DateOnly.TryParseExact(value.ReleaseDate, "yyyy-MM-dd",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out _))
        && (value.Platform is null || MediaFields.Line(value.Platform, 200, false))
        && (value.EpisodeCount is null || value.EpisodeCount is > 0 and <= 1000000)
        && (value.Score is null && value.RatingCount is null || value.Score is >= 0 and <= 10 &&
            value.RatingCount is > 0)
        && (value.MusicFacts is null || expectedKind == BangumiRelationKind.Music && value.MusicFacts.IsValid)
        && (value.BookFacts is null || expectedKind == BangumiRelationKind.Book && value.BookFacts.IsValid)
        && value.ExternalLinks is { IsDefault: false, Length: <= 16 } &&
            value.ExternalLinks.All(x => AniListReference.TryParse(x, out var reference)
            && (expectedKind == BangumiRelationKind.Anime && reference!.Kind == AniListMediaKind.Anime
                || expectedKind == BangumiRelationKind.Book && reference!.Kind == AniListMediaKind.Manga))
        && value.FetchedAtUtc != default;

    public async Task<BangumiSubjectDetailsResult> LoadAsync(string subjectId, BangumiRelationKind expectedKind,
        bool forceRefresh, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!CatalogIds.IsNumber(subjectId) || !Enum.IsDefined(expectedKind))
            throw new InvalidDataException("Bangumi 作品身份无效。");
        using var read = reads.Begin(cancellation);
        cancellation = read.Token;
        var key = read.Scope + ":" + subjectId + ":" + (int)expectedKind;
        bool Usable(BangumiSubjectDetails? value) => Valid(subjectId, expectedKind, value) &&
            reads.Usable(value!.FetchedAtUtc);

        BangumiSubjectDetails? previous;
        lock (reads.Requests)
        {
            read.Check();
            previous = saved.Get(key);
            if (previous is not null && !Usable(previous))
            {
                saved.Remove(key);
                previous = null;
            }
            if (!forceRefresh && previous is not null && reads.Fresh(previous.FetchedAtUtc))
                return new(previous, true, false, null);
            read.Claim(key, forceRefresh);
        }
        void Remember(BangumiSubjectDetails value)
        {
            lock (reads.Requests)
                if (read.CanCommit()) saved.Put(key, value);
        }

        if (previous is null && cache is not null)
        {
            try
            {
                previous = await cache.ReadAsync(read.Scope, subjectId, expectedKind,
                    cancellation).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { }
            read.Check();
            if (!Usable(previous))
                previous = null;
            else
            {
                Remember(previous!);
                if (!forceRefresh && reads.Fresh(previous!.FetchedAtUtc))
                    return new(previous, true, false, null);
            }
        }
        try
        {
            var value = await provider.FetchAsync(subjectId, expectedKind, cancellation).ConfigureAwait(false);
            read.Check();
            if (!Valid(subjectId, expectedKind, value) || reads.Future(value.FetchedAtUtc))
                throw new BangumiRelationsException(MetadataFailure.InvalidResponse, "Bangumi 返回的作品身份或资料格式不一致。");
            var warning = cache is null ? null : await read.PersistAsync(
                () => cache.WriteAsync(read.Scope, value, read.CanCommit, cancellation),
                "资料已读取，但暂未保存离线缓存。").ConfigureAwait(false);
            read.Check();
            Remember(value);
            return new(value, false, false, warning);
        }
        catch (BangumiRelationsException e) when (e.Transient && previous is not null)
        {
            if (!read.CanFallback(previous.FetchedAtUtc)) throw;
            return new(previous, true, !reads.Fresh(previous.FetchedAtUtc), "暂时无法更新，显示上次读取的资料。" + e.Message);
        }
        catch (BangumiRelationsException e) when (!e.Transient)
        {
            // A denial or invalid response must never resurrect a formerly public item.
            lock (reads.Requests)
                if (read.OwnsKey) saved.Remove(key);
            if (cache is not null)
                await read.PersistAsync(() => cache.RemoveAsync(read.Scope, subjectId, expectedKind,
                    read.CanCommit, cancellation)).ConfigureAwait(false);
            throw;
        }
    }
}
