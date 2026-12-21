using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace TheOrder.Application;

public enum AniListMediaKind { Anime, Manga }

public sealed record AniListReference(int Id, AniListMediaKind Kind, bool MyAnimeList = false)
{
    public string Url => (MyAnimeList
        ? "https://myanimelist.net/"
        : "https://anilist.co/") + (Kind == AniListMediaKind.Anime ? "anime/" : "manga/") + Id;

    public static bool TryParse(string? value, out AniListReference? result)
    {
        result = null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var u) || u.Scheme != "https" || !u.IsDefaultPort ||
            u.UserInfo.Length > 0
            || u.Query.Length > 0 || u.Fragment.Length > 0 || u.Host is not ("anilist.co" or "myanimelist.net") ||
            value != u.AbsoluteUri)
            return false;
        var parts = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 2 or > 3 || parts[0] is not ("anime" or "manga") || !int.TryParse(parts[1], out var id)
            || id <= 0 || parts[1] != id.ToString(CultureInfo.InvariantCulture))
            return false;
        result = new(id, parts[0] == "anime"
            ? AniListMediaKind.Anime
            : AniListMediaKind.Manga, u.Host == "myanimelist.net");
        return true;
    }
}

public sealed record AniListSource(string BangumiId, AniListMediaKind Kind, string Title, string OriginalTitle,
    string? Date, string? Platform, int? Episodes, ImmutableArray<string> ExternalLinks)
{
    public BookEntityLevel? BookLevel { get; init; }
    public bool HasAmbiguousExternalIdentity { get; init; }

    public string Fingerprint => HasAmbiguousExternalIdentity
        ? Sha256Hex.Json(new
        {
            BangumiId,
            Kind,
            Title,
            OriginalTitle,
            Date,
            Platform,
            Episodes,
            ExternalLinks,
            BookLevel,
            HasAmbiguousExternalIdentity
        })
        : Kind == AniListMediaKind.Anime
        ? Sha256Hex.Json(new { BangumiId, Kind, Title, OriginalTitle, Date, Platform, Episodes, ExternalLinks })
        : Sha256Hex.Json(new
        {
            BangumiId,
            Kind,
            Title,
            OriginalTitle,
            Date,
            Platform,
            Episodes,
            ExternalLinks,
            BookLevel
        });

    public string? ExpectedFormat => Kind == AniListMediaKind.Anime ? Platform?.ToUpperInvariant() switch
    { "TV" => "TV", "剧场版" or "MOVIE" => "MOVIE", "OVA" => "OVA", "WEB" or "ONA" => "ONA", _ => null }
        : Platform?.Contains("小说", StringComparison.Ordinal) == true
            ? "NOVEL"
            : Platform?.Contains("漫画", StringComparison.Ordinal) == true ? "MANGA" : null;

    public bool IsValid => CatalogIds.IsNumber(BangumiId) && Enum.IsDefined(Kind)
        && MediaFields.Text(Title, 2000, false) && MediaFields.Text(OriginalTitle, 2000)
        && (Date is null || AniListValidation.Date(Date)) && MediaFields.OptionalText(Platform, 200)
        && (Episodes is null or > 0 and <= 1000000) && ExternalLinks is { IsDefault: false, Length: <= 16 }
        && ExternalLinks.All(x => AniListReference.TryParse(x, out var r) && r!.Kind == Kind);

    public static AniListSource From(BangumiSubjectDetails value)
    {
        if (value.Kind is not (BangumiRelationKind.Anime or BangumiRelationKind.Book) ||
            !BangumiSubjectDetailsService.Valid(value.Id, value.Kind, value))
            throw new InvalidDataException("这类作品不使用 AniList 资料。");
        return new(value.Id, value.Kind == BangumiRelationKind.Anime ? AniListMediaKind.Anime : AniListMediaKind.Manga,
            value.Title, value.OriginalTitle, value.ReleaseDate, value.Platform, value.EpisodeCount,
            value.ExternalLinks)
        {
            BookLevel = value.Kind == BangumiRelationKind.Book
                ? value.BookFacts?.Level ?? BookEntityLevel.Unknown
                : null,
            HasAmbiguousExternalIdentity = value.HasAmbiguousExternalIdentity
        };
    }
}

public sealed record AniListMedia(int Id, int? MalId, AniListMediaKind Kind, string Title, string NativeTitle,
    string EnglishTitle, string Format, string Status, string? CoverUrl, string? StartDate, string? EndDate,
    int? Episodes, int? Chapters, int? Volumes, ImmutableArray<string> Synonyms)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RomajiTitle { get; init; }

    public string Url => new AniListReference(Id, Kind).Url;
    public string TypeName => Kind == AniListMediaKind.Anime
        ? "动画"
        : Format.Length == 0 ? "书籍" : Format == "NOVEL" ? "轻小说 / 小说" : "漫画";
}

public sealed record AniListPerson(int Id, string Name, string NativeName, string? ImageUrl);

public sealed record AniListVoiceRole(AniListPerson Person, string? RoleNotes, string? DubGroup);

public sealed record AniListCharacter(AniListPerson Person, string Role, ImmutableArray<AniListPerson> VoiceActors)
{
    public ImmutableArray<AniListVoiceRole> VoiceRoles { get; init; } = [];
}

public sealed record AniListStaff(AniListPerson Person, string Role);

public sealed record AniListRelation(AniListMedia Media, string Relation);

public sealed record AniListDetails(AniListMedia Media, string Description, ImmutableArray<string> Studios,
    ImmutableArray<string> Genres,
    ImmutableArray<string> Tags, ImmutableArray<AniListCharacter> Characters, ImmutableArray<AniListStaff> Staff,
    ImmutableArray<AniListRelation> Relations,
    int PeoplePage, bool MoreCharacters, bool MoreStaff, DateTimeOffset FetchedAtUtc)
{
    // Optional additions keep existing profile caches readable.
    public ImmutableArray<AniListWatchLink> WatchLinks { get; init; } = [];
    public AniListTrailer? Trailer { get; init; }
    public bool HasPlaybackMetadata { get; init; }
    public ImmutableArray<BookExternalLink> BookLinks { get; init; } = [];
    public bool HasBookLinkMetadata { get; init; }
}

public sealed record AniListBinding(string SourceFingerprint, int MediaId, AniListMediaKind Kind, string Evidence)
{
    // Legacy user confirmations remain valid. Old automatic choices must be
    // re-evaluated because their candidate search did not record completeness.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int AutomaticPolicyVersion { get; init; }

    [JsonIgnore] public bool NeedsReview { get; init; }
    [JsonIgnore] public string? ConfirmedFormat { get; init; }
    [JsonIgnore] public bool IsUserDecision { get; init; }
}

public sealed record AniListCacheValue(string Key, DateTimeOffset CachedAtUtc,
    ImmutableArray<AniListMedia>? Search = null,
    AniListDetails? Details = null, AniListBinding? Binding = null, bool Rejected = false) : IMetadataEntry
{
    bool IMetadataEntry.Incomplete => Details is { Media.Kind: AniListMediaKind.Anime, HasPlaybackMetadata: false };

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SearchComplete { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BookLinkSupplement? BookSupplement { get; init; }
}

public sealed record AniListSearchCandidates(AniListMedia[] Items, bool Complete);

public sealed record AniListMatch(ImmutableArray<AniListMedia> Candidates, AniListBinding? Binding,
    string? Notice = null)
{
    public MediaIdentityDecisionDocument? Decisions { get; init; }

}

public sealed record AniListResult(AniListDetails Details, bool FromCache, bool IsStale, string? Warning);

public sealed class AniListException(MetadataFailure failure, string message) : MetadataException(failure, message);

public interface IAniListProvider
{
    Task<AniListMedia[]> SearchAsync(AniListSource source, string? query, CancellationToken cancellation);

    // Existing adapters remain usable, but a bounded array is not proof that
    // all candidates were examined. Only an adapter with pagination evidence
    // may opt into automatic association.
    async Task<AniListSearchCandidates> SearchCandidatesAsync(AniListSource source, string? query,
        CancellationToken cancellation)
        => new(await SearchAsync(source, query, cancellation).ConfigureAwait(false), false);

    Task<AniListMedia> ResolveAsync(AniListReference reference, CancellationToken cancellation);

    Task<AniListDetails> FetchAsync(int id, AniListMediaKind kind, int peoplePage, CancellationToken cancellation);
}

// The book-reading pane can refresh details, but never makes identity decisions.
public interface IAniListDetailsReader
{
    Task<AniListResult> LoadAsync(int id, AniListMediaKind kind, bool refresh, int peoplePage,
        CancellationToken cancellation);
}

public sealed record AniListAssessment(bool Conflict, bool RequiresReview, bool ManualCompatible,
    bool StrongEvidence, ImmutableArray<string> Evidence)
{
    public bool AcceptsBinding(bool manual) => manual ? ManualCompatible : !Conflict;
}

public static class AniListMatching
{
    public static AniListMedia? AutomaticCandidate(AniListSource source, IEnumerable<AniListMedia> candidates)
    {
        var winners = candidates.Where(x => Assess(source, x).StrongEvidence).DistinctBy(x => x.Id).Take(2).ToArray();
        return winners.Length == 1 ? winners[0] : null;
    }

    public static AniListAssessment Assess(AniListSource source, AniListMedia media)
    {
        if (!source.IsValid || !AniListValidation.Media(media))
            return new(true, true, false, false, ["来源资料或候选条目无效"]);
        var evidence = new List<string>();
        var anime = source.Kind == AniListMediaKind.Anime;
        var standalone = !anime && source.BookLevel is BookEntityLevel.Volume or BookEntityLevel.Publication;
        var incompatible = source.Kind != media.Kind || source.HasAmbiguousExternalIdentity;
        evidence.Add(source.Kind == media.Kind ? "媒体类型一致" : "媒体类型不同");
        if (source.HasAmbiguousExternalIdentity) evidence.Add("来源外部编号不完整或有歧义，请先核对来源记录");
        if (standalone && media.Volumes is > 1) evidence.Add("单卷 / 出版记录不能关联到多卷条目");
        var titleMatch = MatchesTitle(source, media);
        evidence.Add(titleMatch ? "标题有对应项" : "请核对不同语言的标题");
        var expected = source.ExpectedFormat;
        if (expected is not null)
        {
            bool same = expected == media.Format || expected == "MANGA" && media.Format == "ONE_SHOT";
            incompatible |= !same;
            evidence.Add(same ? "发行形式一致" : $"发行形式不同：{source.Platform} / {media.Format}");
        }
        var differentYear = false;
        if (source.Date is { } date && media.StartDate is { } start)
        {
            differentYear = !date.AsSpan(0, 4).SequenceEqual(start.AsSpan(0, 4));
            if (anime)
                evidence.Add(differentYear ? $"发行年份不同：{date} / {start}" : "发行年份一致");
            else
                evidence.Add(differentYear
                    ? $"日期不同：Bangumi {date} / AniList {start}（出版与连载口径可能不同，请核对）"
                    : "记录年份一致（仅供参考）");
        }
        var difference = 0;
        if (anime && source.Episodes is { } eps && media.Episodes is { } actual)
        {
            difference = Math.Abs(eps - actual);
            evidence.Add(difference == 0 ? "集数一致" : $"集数口径不同：Bangumi {eps} / AniList {actual}");
        }
        if (!source.ExternalLinks.IsEmpty)
        {
            var agrees = source.ExternalLinks.All(link => AniListReference.TryParse(link, out var r) &&
                r!.Kind == media.Kind
                && (r.MyAnimeList ? media.MalId == r.Id : media.Id == r.Id));
            incompatible |= !agrees;
            evidence.Add(agrees ? "原站明确编号对应" : "原站编号与候选不一致");
        }

        // A user may accept a date or title discrepancy, never a different medium,
        // explicit identity, or individual book edition masquerading as a series.
        var conflict = incompatible || standalone && media.Volumes is > 1 || anime && differentYear;
        var review = conflict || !titleMatch || differentYear || difference != 0;
        // Book dates can refer to serialization or printing. Only anime can use
        // the premiere heuristic. Allow one extra TV episode only on the exact day.
        var strong = anime && !conflict && titleMatch && expected == media.Format
            && PremiereMatches(source.Date, media.StartDate, difference, media.Format);
        return new(conflict, review, !incompatible && !standalone, strong, [.. evidence]);
    }

    private static bool PremiereMatches(string? date, string? start, int difference, string format)
    {
        if (date is not { Length: 10 } || start is not { Length: 10 }
            || !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
                out var day)
            || !DateOnly.TryParseExact(start, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var other))
            return false;
        return difference == 0
            ? Math.Abs(day.DayNumber - other.DayNumber) <= 3
            : difference == 1 && format == "TV" && day == other;
    }

    private static bool MatchesTitle(AniListSource source, AniListMedia media)
    {
        static string Normalize(string value) =>
            string.Concat(value.Normalize(NormalizationForm.FormKC).Where(char.IsLetterOrDigit)).ToUpperInvariant();
        var name = Normalize(source.Title);
        var original = string.IsNullOrWhiteSpace(source.OriginalTitle) ? null : Normalize(source.OriginalTitle);
        bool Same(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            var title = Normalize(value);
            return title == name || title == original;
        }
        return Same(media.Title) || Same(media.NativeTitle) || Same(media.EnglishTitle) || media.Synonyms.Any(Same);
    }
}

public static class AniListValidation
{
    public const int MaximumPeoplePage = 10;

    public static bool PeoplePage(int page) => page is > 0 and <= MaximumPeoplePage;

    public static bool Date(string value) => value.Length is 4 or 7 or 10 &&
        DateTime.TryParse(value + (value.Length == 4
        ? "-01-01"
        : value.Length == 7 ? "-01" : ""), CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    public static bool Image(string? url) => url is { Length: <= 2048 } &&
        Uri.TryCreate(url, UriKind.Absolute, out var u)
        && u.Scheme == "https" && u.IsDefaultPort && u.UserInfo.Length == 0 && u.Query.Length == 0 &&
        u.Fragment.Length == 0
        && u.Host == "s4.anilist.co" && u.AbsolutePath.StartsWith("/file/anilistcdn/", StringComparison.Ordinal)
        && url == u.AbsoluteUri && !url.Contains("/../", StringComparison.Ordinal);

    public static bool Media(AniListMedia? m) => MediaCore(m, requireFormat: true);
    public static bool RelationMedia(AniListMedia? m) => MediaCore(m, requireFormat: false);

    private static bool MediaCore(AniListMedia? m, bool requireFormat) => m is not null && m.Id > 0 &&
        Enum.IsDefined(m.Kind) && (m.MalId is null or > 0)
        && MediaFields.Text(m.Title, 2000, false) && MediaFields.Text(m.NativeTitle, 2000) &&
        MediaFields.Text(m.EnglishTitle, 2000) && MediaFields.OptionalText(m.RomajiTitle, 2000)
        && (MediaFields.Text(m.Format, 64, false) || !requireFormat && m.Format == "")
        && MediaFields.Text(m.Status, 64) && (m.CoverUrl is null || Image(m.CoverUrl))
            && (m.StartDate is null || Date(m.StartDate))
        && (m.EndDate is null || Date(m.EndDate)) && (m.Episodes is null or > 0 and <= 1000000)
        && (m.Chapters is null or > 0 and <= 1000000) && (m.Volumes is null or > 0 and <= 1000000) &&
        MediaFields.Texts(m.Synonyms, 30, 2000);

    public static bool Person(AniListPerson? p) => p is not null && p.Id > 0 && MediaFields.Text(p.Name, 1000, false) &&
        MediaFields.Text(p.NativeName, 1000) && (p.ImageUrl is null || Image(p.ImageUrl));

    public static bool Details(AniListDetails? d) => d is not null && Media(d.Media) &&
        MediaFields.Text(d.Description, 32768)
        && MediaFields.Texts(d.Studios, 40, 1000) && MediaFields.Texts(d.Genres, 50, 200) &&
        MediaFields.Texts(d.Tags, 100, 200)
        && d.Characters is { IsDefault: false, Length: <= 24 } &&
        d.Characters.All(x => x is not null && Person(x.Person) && MediaFields.Text(x.Role, 100) &&
            x.VoiceActors is { IsDefault: false, Length: <= 8 } && x.VoiceActors.All(Person)
            && x.VoiceRoles is { IsDefault: false, Length: <= 8 } &&
            x.VoiceRoles.All(r => r is not null && Person(r.Person) && MediaFields.OptionalText(r.RoleNotes, 1000) &&
                MediaFields.OptionalText(r.DubGroup, 500)))
        && d.Staff is { IsDefault: false, Length: <= 32 } &&
        d.Staff.All(x => x is not null && Person(x.Person) && MediaFields.Text(x.Role, 300))
        && d.Relations is { IsDefault: false, Length: <= 100 } &&
        d.Relations.All(x => x is not null && RelationMedia(x.Media) && MediaFields.Text(x.Relation, 100, false))
        && d.WatchLinks is { IsDefault: false, Length: <= 24 } && d.WatchLinks.All(AniListPlayback.ValidWatchLink)
        && d.BookLinks is { IsDefault: false, Length: <= 96 } && d.BookLinks.All(BookOutlets.ValidRaw)
        && (d.Trailer is null || AniListPlayback.ValidTrailer(d.Trailer))
        && PeoplePage(d.PeoplePage) && d.FetchedAtUtc != default;

    public static bool Cache(AniListCacheValue? v)
    {
        if (v is null || !MediaFields.Text(v.Key, 100, false) || v.CachedAtUtc == default)
            return false;
        var payloads = (v.Search is null ? 0 : 1) + (v.Details is null ? 0 : 1) + (v.Binding is null ? 0 : 1)
            + (v.BookSupplement is null ? 0 : 1);
        if (v.Rejected) return payloads == 0;
        if (payloads != 1) return false;
        if (v.Search is { } rows)
            return !rows.IsDefault && rows.Length <= 20 && v.Key.StartsWith("search:", StringComparison.Ordinal) &&
                rows.All(Media);
        if (v.Details is { } page)
            return Details(page) && v.Key == $"media:{(int)page.Media.Kind}:{page.Media.Id}:{page.PeoplePage}";
        if (v.BookSupplement is { } book)
            return book.IsValid && v.Key == book.Key && v.CachedAtUtc == book.FetchedAtUtc;
        return v.Binding is { } proof && Sha256Hex.IsValid(proof.SourceFingerprint) &&
            v.Key == "binding:" + proof.SourceFingerprint
            && proof.MediaId > 0 && Enum.IsDefined(proof.Kind) && MediaFields.Text(proof.Evidence, 1000, false)
            && proof.AutomaticPolicyVersion is >= 0 and <= 1;
    }
}
