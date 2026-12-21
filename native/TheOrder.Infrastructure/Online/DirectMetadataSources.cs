using System.Net;
using System.Net.Http.Json;
using TheOrder.Domain;
using static TheOrder.Infrastructure.Online.CatalogJson;

namespace TheOrder.Infrastructure.Online;

// Public, exact-ID reads only. This transport never shares NextMoe credentials, cookies or redirects.
public sealed class DirectMetadataSources(HttpClient client, BangumiAccessContext? access = null)
    : IDirectMetadataSource
{
    private readonly BangumiAccessContext authorization = access ?? new();
    private readonly SemaphoreSlim queue = new(1);
    private DateTimeOffset next;

    public async Task<WorkMetadata> FetchAsync(string source, string id, bool allowAdult,
        CancellationToken cancellation)
    {
        id = DirectMetadataIdentity.Normalize(source, id);
        var lease = source == "bangumi" ? authorization.Capture() : null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation,
            lease?.Changed ?? CancellationToken.None);
        await queue.WaitAsync(linked.Token).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            if (client.DefaultRequestHeaders.Authorization is not null ||
                client.DefaultRequestHeaders.Contains("Cookie"))
                throw new InvalidDataException("资料源网络配置无效，未发送请求。");
            if (next > DateTimeOffset.UtcNow)
                await Task.Delay(next - DateTimeOffset.UtcNow, timeout.Token).ConfigureAwait(false);
            using var request = source == "bangumi" ? new HttpRequestMessage(HttpMethod.Get,
                "https://api.bgm.tv/v0/subjects/" + id)
                : new HttpRequestMessage(HttpMethod.Post, "https://api.vndb.org/kana/vn")
                {
                    Content = JsonContent.Create(new
                    {
                        filters = new object[] { "id", "=", id },
                        fields = "title,alttitle,aliases,released,description,image.url,image.sexual,rating," +
                            "votecount,developers.name,tags.name,tags.spoiler,va.character.name," +
                            "va.character.original,va.character.image.url,va.character.image.sexual,va.staff.name",
                        results = 1
                    })
                };
            request.Headers.UserAgent.ParseAdd("TheOrder/1.1 (https://github.com/Ph-Rank/The-Order)");
            lease?.Authorize(request);
            next = DateTimeOffset.UtcNow.AddSeconds(2);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized && lease?.Authorized == true)
            {
                authorization.Reject(lease);
                throw new BangumiRelationsException(MetadataFailure.Unauthorized, "番组计划授权已失效，请在设置中重新授权。");
            }
            if (response.StatusCode == HttpStatusCode.NotFound)
                throw new InvalidDataException("该编号不存在或资料源未开放匿名读取，请核对编号及访问权限。");
            if ((int)response.StatusCode == 429)
            {
                next = DateTimeOffset.UtcNow.AddSeconds(60);
                throw new InvalidDataException("资料源请求过于频繁，请稍后重试。");
            }
            if (!response.IsSuccessStatusCode)
                throw new InvalidDataException("资料源暂时无法读取（HTTP " + (int)response.StatusCode + "），书架未改变。");
            var bytes = await HttpResponseLimits.ReadBodyAsync(response.Content, 2_097_152,
                static () => new InvalidDataException("资料源响应超过大小限制。"), timeout.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
            linked.Token.ThrowIfCancellationRequested();
            return Map(source, id, doc.RootElement, allowAdult);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested &&
            lease?.Changed.IsCancellationRequested != true)
        {
            throw new InvalidDataException("资料源读取超时，书架未改变，请重试。");
        }
        catch (HttpRequestException)
        {
            throw new InvalidDataException("无法连接资料源，书架未改变，请检查网络。");
        }
        finally
        {
            queue.Release();
        }
    }

    public static WorkMetadata Map(string source, string id, JsonElement json, bool allowAdult)
    {
        id = DirectMetadataIdentity.Normalize(source, id);
        return source == "bangumi" ? Bangumi(id, json, allowAdult) : Vndb(id, json, allowAdult);
    }

    private static WorkMetadata Bangumi(string id, JsonElement subject, bool allowAdult)
    {
        if (subject.ValueKind != JsonValueKind.Object || !subject.TryGetProperty("id", out var returned) ||
            returned.ToString() != id || Number(subject, "type") != 4)
            throw new InvalidDataException("该编号不是游戏条目。");
        var adult = Flag(subject, "nsfw");
        if (adult && !allowAdult) throw new InvalidDataException("该作品需要先在设置中允许 NSFW 内容。");

        var names = Titles(subject, "name_cn", "name");
        var rating = Node(subject, "rating");
        var developers = RowsLimited(subject, "infobox")
            .Where(row => Text(row, "key") is "开发" or "开发商" or "制作")
            .Select(row => Text(row, "value"));
        var origin = new WorkReference("bangumi", id, "https://bgm.tv/subject/" + id);
        var cover = Url(Text(Node(subject, "images"), "large"));
        return Snapshot(subject, origin, names, Text(subject, "date")) with
        {
            CoverUrl = cover,
            Description = Text(subject, "summary", 200000),
            Developers = Names(developers, 100),
            Tags = Tags(RowsLimited(subject, "tags")),
            Ratings = Rating(origin, Number(rating, "score"), 10, Number(rating, "total")),
            ContentRating = adult ? "adult" : null
        };
    }

    private static WorkMetadata Vndb(string id, JsonElement json, bool allowAdult)
    {
        var results = Field(json, "results");
        if (results.ValueKind != JsonValueKind.Array || results.GetArrayLength() != 1)
            throw new InvalidDataException("未找到唯一的指定作品。");
        var work = results[0];
        if (Text(work, "id") != id) throw new InvalidDataException("资料源返回了不同编号。");

        var names = Titles(work, "alttitle", "title");
        var image = Node(work, "image");
        var cover = Url(Text(image, "url"));
        if (!allowAdult && Number(image, "sexual") > 0) cover = null;
        var origin = new WorkReference("vndb", id, "https://vndb.org/" + id);
        var developers = RowsLimited(work, "developers").Select(row => Text(row, "name"));
        return Snapshot(work, origin, names, Text(work, "released")) with
        {
            CoverUrl = cover,
            Description = Text(work, "description", 200000),
            Developers = Names(developers, 100),
            Tags = Tags(RowsLimited(work, "tags").Where(row => Number(row, "spoiler") == 0)),
            Ratings = Rating(origin, Number(work, "rating"), 100, Number(work, "votecount")),
            Characters = [.. Voices(work, allowAdult)]
        };
    }

    private static IEnumerable<WorkCharacter> Voices(JsonElement work, bool allowAdult)
    {
        var groups = RowsLimited(work, "va")
            .GroupBy(row => Text(Node(row, "character"), "id"))
            .Where(group => group.Key.Length > 0).Take(100);
        foreach (var group in groups)
        {
            var character = Node(group.First(), "character");
            var image = Node(character, "image");
            var voices = Names(group.Select(row => Text(Node(row, "staff"), "name")), 20);
            yield return new(group.Key, Text(character, "name"), Text(character, "original"),
                !allowAdult && Number(image, "sexual") > 0 ? null : Url(Text(image, "url")), "", voices);
        }
    }

    private static (string Display, string Original) Titles(JsonElement value, string localized, string original)
    {
        var title = Text(value, localized);
        var name = Text(value, original);
        if (title.Length == 0) title = name;
        if (title.Length == 0) throw new InvalidDataException("作品缺少标题。");
        return (title, name);
    }

    private static ImmutableArray<string> Names(IEnumerable<string> values, int count) =>
        [.. values.Where(value => value.Length > 0).Distinct().Take(count)];

    private static ImmutableArray<string> Tags(IEnumerable<JsonElement> tags) =>
        Names(tags.Select(row => Text(row, "name")), 500);

    private static ImmutableArray<SourceRating> Rating(WorkReference origin, double score, int scale, double votes) =>
        score > 0 ? [new(origin.Source, score, scale, votes)] : [];

    // Both direct sources identify a work by the exact requested reference.
    // They never infer the NextMoe id or write the user's personal rating.
    private static WorkMetadata Snapshot(JsonElement work, WorkReference origin,
        (string Display, string Original) names, string date)
    {
        string? precision = date.Length switch { 10 => "day", 7 => "month", 4 => "year", _ => null };
        var aliases = RowsLimited(work, "aliases").Where(x => x.ValueKind == JsonValueKind.String)
            .Select(x => Limit(x.GetString() ?? "", 2000)).Take(100);
        return new(Id: origin.Source + ":" + origin.Id, Title: names.Display, OriginalTitle: names.Original,
            Aliases: [.. aliases], TitleEvidence: null, CoverUrl: null, Covers: null, BannerUrl: null,
            Description: "", ReleaseDate: precision is null ? null : date, ReleaseDatePrecision: precision,
            Developers: [], Tags: [], Ratings: [], Characters: [], References: [origin], WebUrl: origin.Url,
            ContentRating: null, FetchedAt: DateTimeOffset.UtcNow.ToString("O"));
    }

    private static IEnumerable<JsonElement> RowsLimited(JsonElement value, string key) =>
        Rows(value, key).Take(1001);

    private static string Limit(string x, int max) => x.Length > max || x.Contains('\0')
        ? throw new InvalidDataException("资料源字段超过限制或格式无效。")
        : x;

    private static string Text(JsonElement x, string key, int max = 2000) => Limit(Str(x, key), max);

    private static double Number(JsonElement x, string key) => Field(x, key) is { ValueKind: JsonValueKind.Number } v &&
        v.TryGetDouble(out var n) && double.IsFinite(n)
        ? n
        : 0;

    private static string? Url(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == "https" && uri.UserInfo.Length == 0 && uri.Port == 443
        ? value
        : null;
}
