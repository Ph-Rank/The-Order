using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using TheOrder.Application;

namespace TheOrder.Infrastructure.Online;

// Public reads, with optional independent Bangumi bearer authorization. The supplied
// network pool disables cookies/redirects; credentials are applied per exact request.
public sealed partial class BangumiRelationsProvider(HttpClient client, Func<DateTimeOffset>? clock = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null, TimeSpan? operationTimeout = null,
    BangumiAccessContext? access = null) : IBangumiRelationsProvider, IRelatedSemanticReader, IBangumiBookRelationsProvider
{
    private readonly BangumiSubjectRequests requests = new(client, clock, delay, access, MaximumResponseBytes, Timeout, TooLarge, relations: true);
    public const int MaximumResponseBytes = 2 * 1024 * 1024, MaximumRows = 1000;
    private readonly SemaphoreSlim queue = new(1);
    private DateTimeOffset Now => requests.Now;
    public Task<BangumiRelationsSnapshot> FetchAsync(string subjectId, CancellationToken cancellation)
        => FetchCoreAsync(subjectId, BangumiRelationKind.Game, cancellation);
    public Task<BangumiRelationsSnapshot> FetchBookAsync(string subjectId, CancellationToken cancellation)
        => FetchCoreAsync(subjectId, BangumiRelationKind.Book, cancellation);
    private async Task<BangumiRelationsSnapshot> FetchCoreAsync(string subjectId, BangumiRelationKind kind, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!BangumiRelationIdentityResolver.ValidSubjectId(subjectId)) throw new InvalidDataException("Bangumi 编号无效。");
        return await requests.ReadAsync(queue, operationTimeout, async budget =>
        {
            using var source = await GetAsync(subjectId, false, budget).ConfigureAwait(false);
            if (kind == BangumiRelationKind.Game) ValidateSource(subjectId, source.RootElement, budget.Access.Authorized);
            else _ = BangumiSubjectDetailsProvider.Map(subjectId, kind, source.RootElement, Now, budget.Access.Authorized);
            budget.Token.ThrowIfCancellationRequested();
            using var relations = await GetAsync(subjectId, true, budget).ConfigureAwait(false);
            var result = MapRelations(subjectId, relations.RootElement, Now);
            budget.Token.ThrowIfCancellationRequested();
            if (Now >= budget.Deadline) throw Timeout();
            return result;
        }, cancellation).ConfigureAwait(false);
    }
    private Task<JsonDocument> GetAsync(string subjectId, bool relations, BangumiSubjectRequests.Budget budget) =>
        requests.GetAsync("https://api.bgm.tv/v0/subjects/" + subjectId + (relations ? "/subjects" : ""), budget, BangumiSubjectRequests.Parse);

    public static void ValidateSource(string subjectId, JsonElement root, bool authorized = false)
    {
        if (root.ValueKind != JsonValueKind.Object || Id(root) != subjectId || Integer(root, "type") != 4)
            throw Invalid("Bangumi 返回的源编号不是指定的游戏，未读取关联作品。");
        if (root.TryGetProperty("nsfw", out var nsfw) && nsfw.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid();
        if (nsfw.ValueKind == JsonValueKind.True && !authorized)
            throw new BangumiRelationsException(BangumiRelationsFailure.Unavailable, "该 Bangumi 条目不在本次匿名公开读取范围内。");
    }
    public static BangumiRelationsSnapshot MapRelations(string subjectId, JsonElement root, DateTimeOffset fetchedAtUtc)
    {
        if (!BangumiRelationIdentityResolver.ValidSubjectId(subjectId) || root.ValueKind != JsonValueKind.Array || root.GetArrayLength() > MaximumRows) throw Invalid();
        var items = ImmutableArray.CreateBuilder<BangumiRelationItem>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal); int unsupported = 0; bool truncated = false;
        foreach (var row in root.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object) throw Invalid();
            var id = Id(row); var type = Integer(row, "type");
            var original = Text(row, "name", 2000); var chinese = Text(row, "name_cn", 2000); var relation = Text(row, "relation", 200);
            if (type is < 1 or > 100 || original.Length == 0 && chinese.Length == 0) throw Invalid();
            if (seen.TryGetValue(id, out var prior)) { if (prior != type) throw Invalid(); continue; }
            seen.Add(id, type);
            if (id == subjectId) continue;
            if (type is not (1 or 2 or 3 or 4)) { unsupported++; continue; }
            if (items.Count == BangumiRelationsService.MaxItems) { truncated = true; continue; }
            string? cover = null;
            if (row.TryGetProperty("images", out var images) && images.ValueKind == JsonValueKind.Object)
            {
                foreach (var size in new[] { "medium", "common", "small", "large", "grid" })
                    if (images.TryGetProperty(size, out var image) && image.ValueKind == JsonValueKind.String && BangumiRelationsService.ValidCoverUrl(image.GetString()))
                    { cover = image.GetString(); break; }
            }
            items.Add(new(id, (BangumiRelationKind)type, chinese.Length > 0 ? chinese : original, original, relation, cover));
        }
        return new(subjectId, fetchedAtUtc, items.ToImmutable()) { UnsupportedCount = unsupported, Truncated = truncated };
    }
    private static string Id(JsonElement root)
    {
        if (!root.TryGetProperty("id", out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var number)) throw Invalid();
        var id = number.ToString(CultureInfo.InvariantCulture);
        return BangumiRelationIdentityResolver.ValidSubjectId(id) ? id : throw Invalid();
    }
    private static int Integer(JsonElement root, string key) => root.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number) ? number : throw Invalid();
    private static string Text(JsonElement root, string key, int maximum)
    {
        if (!root.TryGetProperty(key, out var value) || value.ValueKind != JsonValueKind.String) throw Invalid();
        var text = value.GetString()!;
        if (text.Length > maximum || text.Any(char.IsControl)) throw Invalid();
        return text.Trim();
    }
    private static BangumiRelationsException Invalid(string message = "Bangumi 返回的关联资料格式无效，请稍后重试。") => new(BangumiRelationsFailure.InvalidResponse, message);
    private static BangumiRelationsException Timeout() => new(BangumiRelationsFailure.Timeout, "Bangumi 关联读取超时，请稍后重试。");
    private static BangumiRelationsException TooLarge() => new(BangumiRelationsFailure.ResponseTooLarge, "Bangumi 关联响应超过大小限制，未更新资料。");
}
