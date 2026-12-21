using System.Globalization;
using TheOrder.Domain;

namespace TheOrder.Infrastructure.Online;

// Uses the existing shared public media pool. This endpoint supplies
// display facts only; it does not validate/alter a local game's metadata identity.
public sealed class BangumiSubjectDetailsProvider(HttpClient client, Func<DateTimeOffset>? clock = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null, TimeSpan? operationTimeout = null,
    BangumiAccessContext? access = null) : IBangumiSubjectDetailsProvider, IBangumiEpisodesProvider
{
    private readonly BangumiSubjectRequests requests = new(client, clock, delay, access, operationTimeout,
        relations: false);
    public const int MaximumResponseBytes = BangumiSubjectRequests.MaximumResponseBytes;

    private DateTimeOffset Now => requests.Now;

    public Task<BangumiSubjectDetails> FetchAsync(string subjectId, BangumiRelationKind expectedKind,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!CatalogIds.IsNumber(subjectId) || !Enum.IsDefined(expectedKind))
            throw new InvalidDataException("Bangumi 作品身份无效。");
        return ReadCoreAsync("https://api.bgm.tv/v0/subjects/" + subjectId,
            (root, stamp, authorized) => Map(subjectId, expectedKind, root, stamp, authorized), cancellation);
    }

    public Task<BangumiEpisodePage> FetchEpisodesAsync(string subjectId, int offset, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!CatalogIds.IsNumber(subjectId) ||
            offset is < 0 or > BangumiEpisodesService.MaximumOffset || offset % BangumiEpisodesService.PageSize != 0)
            throw new InvalidDataException("Bangumi 章节身份或页码无效。");
        return ReadCoreAsync("https://api.bgm.tv/v0/episodes?subject_id=" + subjectId + "&limit="
            + BangumiEpisodesService.PageSize.ToString(CultureInfo.InvariantCulture) + "&offset=" + offset
                .ToString(CultureInfo.InvariantCulture),
            (root, stamp, _) => MapEpisodes(subjectId, offset, root, stamp), cancellation);
    }

    private Task<T> ReadCoreAsync<T>(string url, Func<JsonElement, DateTimeOffset, bool, T> map,
        CancellationToken cancellation) =>
        requests.ReadAsync(async budget =>
        {
            using var document = await requests.GetAsync(url, budget).ConfigureAwait(false);
            return map(document.RootElement, Now, budget.Access.Authorized);
        }, cancellation);

    public static BangumiSubjectDetails Map(string subjectId, BangumiRelationKind expectedKind,
        JsonElement root, DateTimeOffset fetchedAtUtc, bool authorized = false)
    {
        if (!CatalogIds.IsNumber(subjectId) || !Enum.IsDefined(expectedKind)
            || root.ValueKind != JsonValueKind.Object ||
            Integer(root, "id")?.ToString(CultureInfo.InvariantCulture) != subjectId
            || Integer(root, "type") != (int)expectedKind)
            throw Invalid("Bangumi 返回的作品编号或媒体类型与关联卡片不一致。");
        // The official Subject schema requires nsfw. Absence is not evidence of public content.
        if (!root.TryGetProperty("nsfw", out var nsfw) ||
            nsfw.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw Invalid();
        if (nsfw.ValueKind == JsonValueKind.True && !authorized)
            throw new BangumiRelationsException(MetadataFailure.Unavailable, "该作品不在本次匿名公开读取范围内。可在原站查看。");
        var original = Text(root, "name", 2000, required: true);
        var chinese = Text(root, "name_cn", 2000, required: true);
        var summary = Text(root, "summary", BangumiSubjectDetailsService.MaximumSummaryLength,
            required: true, multiline: true);
        if (original.Length == 0 && chinese.Length == 0) throw Invalid();
        string? cover = null;
        if (root.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Object)
            foreach (var size in new[] { "large", "common", "medium", "small", "grid" })
                if (images.TryGetProperty(size, out var image) && image.ValueKind == JsonValueKind.String &&
                    BangumiRelationsService.ValidCoverUrl(image.GetString()))
                {
                    cover = image.GetString();
                    break;
                }
        var date = Text(root, "date", 100);
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            date = "";
        var platform = Text(root, "platform", 200);
        var eps = Integer(root, "eps");
        if (eps is not (> 0 and <= 1000000)) eps = null;
        double? score = null;
        int? votes = null;
        if (root.TryGetProperty("rating", out var rating) && rating.ValueKind == JsonValueKind.Object
            && Integer(rating, "total") is > 0 and var count && rating.TryGetProperty("score", out var scoreValue)
            && scoreValue.ValueKind == JsonValueKind.Number && scoreValue.TryGetDouble(out var number) &&
            double.IsFinite(number) && number is >= 0 and <= 10)
        {
            score = number;
            votes = count;
        }
        var identityLinks = AniListBridgeLinks.MapEvidence(root, expectedKind);
        var result = new BangumiSubjectDetails(subjectId, expectedKind, chinese.Length > 0 ? chinese : original,
            original, cover,
            summary, date.Length == 0 ? null : date, platform.Length == 0 ? null : platform, eps,
            score, votes, fetchedAtUtc)
        {
            MusicFacts = expectedKind == BangumiRelationKind.Music ? BangumiMusicFactsMapping.Map(root) : null,
            BookFacts = expectedKind == BangumiRelationKind.Book ? BangumiBookFactsMapping.Map(root) : null,
            ExternalLinks = identityLinks.Links,
            HasAmbiguousExternalIdentity = identityLinks.Ambiguous,
            ChineseTitle = chinese.Length > 0 ? chinese : null
        };
        if (!BangumiSubjectDetailsService.Valid(subjectId, expectedKind, result)) throw Invalid();
        return result;
    }

    public static BangumiEpisodePage MapEpisodes(string subjectId, int offset, JsonElement root,
        DateTimeOffset fetchedAtUtc)
    {
        if (!CatalogIds.IsNumber(subjectId) ||
            offset is < 0 or > BangumiEpisodesService.MaximumOffset
            || root.ValueKind != JsonValueKind.Object || Integer(root, "offset") != offset
            || Integer(root, "limit") != BangumiEpisodesService.PageSize ||
            Integer(root, "total") is not (>= 0 and <= BangumiEpisodesService.MaximumTotal)
            || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array
            || data.GetArrayLength() > BangumiEpisodesService.PageSize)
            throw Invalid("Bangumi 章节分页资料无效。");
        var rows = new List<BangumiEpisode>();
        foreach (var row in data.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || Integer(row, "id") is not > 0
                || Integer(row, "subject_id")?.ToString(CultureInfo.InvariantCulture) != subjectId
                || Integer(row, "type") is not (>= 0 and <= 6) || !row.TryGetProperty("sort", out var sort)
                || sort.ValueKind != JsonValueKind.Number || !sort.TryGetDecimal(out var number))
                throw Invalid("Bangumi 返回了其他作品或无效的章节资料。");
            var original = Text(row, "name", 2000, required: true);
            var chinese = Text(row, "name_cn", 2000, required: true);
            var airdate = Text(row, "airdate", 100, required: true);
            rows.Add(new(Integer(row, "id")!.Value, subjectId, Integer(row, "type")!.Value, number,
                chinese.Length > 0 ? chinese : original, original, airdate.Length == 0 ? null : airdate,
                Text(row, "duration", 200, required: true), Text(row, "desc", 32768, required: true, multiline: true)));
        }
        var page = new BangumiEpisodePage(subjectId, offset, Integer(root, "total")!.Value,
            rows.ToArray(), fetchedAtUtc);
        if (!BangumiEpisodesService.Valid(subjectId, offset, page))
            throw Invalid("Bangumi 章节身份或分页资料不一致。");
        return page;
    }

    private static int? Integer(JsonElement root, string key) => root.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    private static string Text(JsonElement root, string key, int limit, bool required = false, bool multiline = false)
    {
        if (!root.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
            return required ? throw Invalid() : "";
        if (value.ValueKind != JsonValueKind.String) throw Invalid();
        var text = value.GetString()!;
        if (!(multiline ? MediaFields.Text(text, limit) : MediaFields.Line(text, limit)))
            throw Invalid();
        return text.Trim();
    }

    private static BangumiRelationsException Invalid(string message = "Bangumi 返回的作品资料格式无效，请稍后重试。") =>
        new(MetadataFailure.InvalidResponse, message);
}
