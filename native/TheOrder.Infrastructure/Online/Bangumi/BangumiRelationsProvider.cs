using System.Globalization;
using TheOrder.Domain;

namespace TheOrder.Infrastructure.Online;

// Public reads, with optional independent Bangumi bearer authorization. The supplied
// network pool disables cookies/redirects; credentials are applied per exact request.
public sealed partial class BangumiRelationsProvider(HttpClient client, Func<DateTimeOffset>? clock = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null, TimeSpan? operationTimeout = null,
    BangumiAccessContext? access = null) : IBangumiRelationsProvider, IRelatedSemanticReader,
    IBangumiBookRelationsProvider
{
    private readonly BangumiSubjectRequests requests = new(client, clock, delay, access, operationTimeout,
        relations: true);
    public const int MaximumResponseBytes = BangumiSubjectRequests.MaximumResponseBytes, MaximumRows = 1000;

    private DateTimeOffset Now => requests.Now;

    public Task<BangumiRelationsSnapshot> FetchAsync(string subjectId, CancellationToken cancellation)
        => FetchCoreAsync(subjectId, BangumiRelationKind.Game, cancellation);

    public Task<BangumiRelationsSnapshot> FetchBookAsync(string subjectId, CancellationToken cancellation)
        => FetchCoreAsync(subjectId, BangumiRelationKind.Book, cancellation);

    private Task<BangumiRelationsSnapshot> FetchCoreAsync(string subjectId, BangumiRelationKind kind,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!CatalogIds.IsNumber(subjectId))
            throw new InvalidDataException("Bangumi 编号无效。");
        return requests.ReadAsync(async budget =>
        {
            using var source = await GetAsync(subjectId, false, budget).ConfigureAwait(false);
            if (kind == BangumiRelationKind.Game)
                ValidateSource(subjectId, source.RootElement, budget.Access.Authorized);
            else
                _ = BangumiSubjectDetailsProvider.Map(subjectId, kind, source.RootElement, Now,
                    budget.Access.Authorized);
            budget.Token.ThrowIfCancellationRequested();
            using var relations = await GetAsync(subjectId, true, budget).ConfigureAwait(false);
            return MapRelations(subjectId, relations.RootElement, Now);
        }, cancellation);
    }

    private Task<JsonDocument> GetAsync(string subjectId, bool relations, BangumiSubjectRequests.Budget budget) =>
        requests.GetAsync("https://api.bgm.tv/v0/subjects/" + subjectId + (relations ? "/subjects" : ""), budget);

    public static void ValidateSource(string subjectId, JsonElement root, bool authorized = false)
    {
        if (root.ValueKind != JsonValueKind.Object || Id(root) != subjectId || Integer(root, "type") != 4)
            throw Invalid("Bangumi 返回的源编号不是指定的游戏，未读取关联作品。");
        if (root.TryGetProperty("nsfw", out var nsfw) &&
            nsfw.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw Invalid();
        if (nsfw.ValueKind == JsonValueKind.True && !authorized)
            throw new BangumiRelationsException(MetadataFailure.Unavailable, "该 Bangumi 条目不在本次匿名公开读取范围内。");
    }

    // Validate every row, including duplicates and records beyond the display limit.
    // Reverse evidence needs every label, while cards keep just the first row per id.
    private static IEnumerable<(JsonElement Row, string Id, int Kind, string Original, string Chinese,
        string Label, bool Duplicate)>
        ReadRelations(string subjectId, JsonElement root)
    {
        if (!CatalogIds.IsNumber(subjectId) || root.ValueKind != JsonValueKind.Array ||
            root.GetArrayLength() > MaximumRows)
            throw Invalid();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in root.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) throw Invalid();
            var id = Id(row);
            var type = Integer(row, "type");
            var original = Text(row, "name", 2000);
            var chinese = Text(row, "name_cn", 2000);
            var relation = Text(row, "relation", 200);
            if (type is < 1 or > 100 || original.Length == 0 && chinese.Length == 0) throw Invalid();
            var duplicate = !seen.TryAdd(id, type);
            if (duplicate && seen[id] != type) throw Invalid();
            if (id != subjectId) yield return (row, id, type, original, chinese, relation, duplicate);
        }
    }

    public static BangumiRelationsSnapshot MapRelations(string subjectId, JsonElement root, DateTimeOffset fetchedAtUtc)
    {
        var items = ImmutableArray.CreateBuilder<BangumiRelationItem>();
        int unsupported = 0;
        bool truncated = false;
        foreach (var (row, id, type, original, chinese, relation, duplicate) in ReadRelations(subjectId, root))
        {
            if (duplicate) continue;
            if (type is not (1 or 2 or 3 or 4))
            {
                unsupported++;
                continue;
            }
            if (items.Count == BangumiRelationsService.MaxItems)
            {
                truncated = true;
                continue;
            }
            string? cover = null;
            if (row.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Object)
            {
                foreach (var size in new[] { "medium", "common", "small", "large", "grid" })
                    if (images.TryGetProperty(size, out var image) && image.ValueKind == JsonValueKind.String &&
                        BangumiRelationsService.ValidCoverUrl(image.GetString()))
                    {
                        cover = image.GetString();
                        break;
                    }
            }
            items.Add(new(id, (BangumiRelationKind)type, chinese.Length > 0 ? chinese : original,
                original, relation, cover));
        }
        return new(subjectId, fetchedAtUtc, items.ToImmutable())
        {
            UnsupportedCount = unsupported,
            Truncated = truncated
        };
    }

    private static string Id(JsonElement root)
    {
        if (!root.TryGetProperty("id", out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt64(out var number))
            throw Invalid();
        var id = number.ToString(CultureInfo.InvariantCulture);
        return CatalogIds.IsNumber(id) ? id : throw Invalid();
    }

    private static int Integer(JsonElement root, string key) => root.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number) ? number : throw Invalid();

    private static string Text(JsonElement root, string key, int maximum)
    {
        if (!root.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String)
            throw Invalid();
        var text = value.GetString()!;
        if (!MediaFields.Line(text, maximum)) throw Invalid();
        return text.Trim();
    }

    private static BangumiRelationsException Invalid(string message = "Bangumi 返回的关联资料格式无效，请稍后重试。") =>
        new(MetadataFailure.InvalidResponse, message);
}
