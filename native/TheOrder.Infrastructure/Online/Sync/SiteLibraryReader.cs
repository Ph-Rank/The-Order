using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using TheOrder.Domain;

namespace TheOrder.Infrastructure.Online;

public sealed class SiteLibraryReader(HttpClient client) : ISiteLibraryReader
{
    private const int MaximumRecords = 100_000;
    private const int VndbPageSize = 100;

    public async Task<SiteLibraryRecords> ReadBangumiAsync(BangumiAccount account, BangumiAccessSnapshot access,
        CancellationToken cancellation)
    {
        var records = new Dictionary<string, SiteLibraryRecord>(StringComparer.Ordinal);
        int? expected = null;
        for (var offset = 0; ; offset += SiteLibraryReadback.PageSize)
        {
            cancellation.ThrowIfCancellationRequested();
            using var request = access.CreateLibraryPage(account.Username, offset);
            using var document = await PageAsync(request, cancellation).ConfigureAwait(false);
            var page = document.RootElement;
            var total = Number(page, "total", 0, MaximumRecords);
            var items = Array(page, "data");
            if (Number(page, "offset") != offset || Number(page, "limit") != SiteLibraryReadback.PageSize ||
                expected is not null && expected != total ||
                items.GetArrayLength() > Math.Min(SiteLibraryReadback.PageSize, total - offset))
                throw Inconsistent();
            expected = total;
            foreach (var item in items.EnumerateArray()) Collect(records, BangumiItem(item));
            // The server counts collections before removing inaccessible subject details.
            if (offset + SiteLibraryReadback.PageSize >= total)
                return new([.. records.Values], total - records.Count);
        }
    }

    public async Task<SiteLibraryRecords> ReadVndbAsync(VndbAccount account, string token,
        CancellationToken cancellation)
    {
        if (!VndbAuthorization.ValidAccount(account) || !account.Access.HasFlag(VndbListAccess.Read))
            throw new CollectionSyncException(CollectionSyncFailure.MissingReadPermission);
        var records = new Dictionary<string, SiteLibraryRecord>(StringComparer.Ordinal);
        int? total = null;
        long cursor = 0;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            var fields = new Dictionary<string, object>
            {
                ["user"] = account.Id,
                ["sort"] = "id",
                ["results"] = VndbPageSize,
                ["fields"] =
                    "id,vn.title,vn.alttitle,vote,labels.id,labels.label,notes,started,finished,added,voted,lastmod,releases.id,releases.list_status"
            };
            if (total is null)
                fields["count"] = true;
            else
                fields["filters"] = new[] { "id", ">", "v" + cursor.ToString(CultureInfo.InvariantCulture) };
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.vndb.org/kana/ulist")
            {
                Content = JsonContent.Create(fields)
            };
            request.Headers.Authorization = new("Token", VndbAuthorization.NormalizeToken(token));
            using var document = await PageAsync(request, cancellation).ConfigureAwait(false);
            var page = document.RootElement;
            total ??= Number(page, "count", 0, MaximumRecords);
            var items = Array(page, "results");
            if (items.GetArrayLength() > VndbPageSize) throw Invalid();
            var previous = cursor;
            foreach (var json in items.EnumerateArray())
            {
                var item = VndbItem(json);
                var id = long.Parse(item.WorkId.AsSpan(1), CultureInfo.InvariantCulture);
                if (id < cursor) throw Inconsistent();
                cursor = id;
                Collect(records, item);
            }
            if (records.Count > total) throw Inconsistent();
            if (!Boolean(page, "more"))
            {
                if (records.Count != total) throw Inconsistent();
                return new([.. records.Values], 0);
            }
            if (cursor == previous || records.Count >= total) throw Inconsistent();
        }
    }

    private Task<JsonDocument> PageAsync(HttpRequestMessage request, CancellationToken cancellation)
        => CollectionRequest.SendAsync(client, request, async (response, deadline) =>
        {
            if (response.StatusCode == HttpStatusCode.Forbidden)
                throw new CollectionSyncException(request.RequestUri!.Host == "api.bgm.tv"
                    ? CollectionSyncFailure.Rejected
                    : CollectionSyncFailure.MissingReadPermission, 403);
            CollectionRequest.Check(response.StatusCode, HttpStatusCode.OK);
            try
            {
                await response.Content.LoadIntoBufferAsync(8 * 1024 * 1024, deadline).ConfigureAwait(false);
                await using var stream = await response.Content.ReadAsStreamAsync(deadline).ConfigureAwait(false);
                return await JsonDocument.ParseAsync(stream, cancellationToken: deadline).ConfigureAwait(false);
            }
            catch (JsonException)
            {
                throw Invalid();
            }
        }, cancellation);

    private static SiteLibraryRecord BangumiItem(JsonElement item)
    {
        var id = Number(item, "subject_id", 1);
        var type = Number(item, "subject_type", 1);
        var hasSubject = item.TryGetProperty("subject", out var subject) && subject.ValueKind != JsonValueKind.Null;
        if (hasSubject && (Number(subject, "id", 1) != id ||
            subject.TryGetProperty("type", out _) && Number(subject, "type") != type))
            throw Invalid();
        var original = hasSubject ? Text(subject, "name") ?? "" : "";
        var title = hasSubject ? Text(subject, "name_cn") : null;
        if (string.IsNullOrWhiteSpace(title)) title = original;
        var workId = id.ToString(CultureInfo.InvariantCulture);
        var labels = Array(item, "tags").EnumerateArray().Select(tag =>
            new SiteLibraryLabel(null, tag.ValueKind == JsonValueKind.String
                ? tag.GetString()!
                : throw Invalid())).ToImmutableArray();
        var score = Number(item, "rate", 0, 10);
        var state = CollectionProgress.ForCode(CollectionSite.Bangumi, Number(item, "type", 1, 5))?.Local ??
            throw Invalid();
        var updated = Text(item, "updated_at");
        DateTimeOffset? timestamp = null;
        if (updated is not null)
        {
            if (!DateTimeOffset.TryParse(updated, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
                out var date))
                throw Invalid();
            timestamp = date;
        }
        return new(workId, string.IsNullOrWhiteSpace(title)
            ? "#" + workId
            : title, original, type, score == 0 ? null : score, state, labels)
        {
            Notes = Text(item, "comment"),
            IsPrivate = item.TryGetProperty("private", out _) ? Boolean(item, "private") : null,
            Episodes = OptionalNumber(item, "ep_status"),
            Volumes = OptionalNumber(item, "vol_status"),
            Updated = timestamp
        };
    }

    private static SiteLibraryRecord VndbItem(JsonElement item)
    {
        var id = Text(item, "id");
        if (!CatalogIds.IsVndb(id)) throw Invalid();
        var vn = Property(item, "vn");
        var title = Text(vn, "title");
        if (string.IsNullOrWhiteSpace(title)) throw Invalid();
        var vote = Property(item, "vote").ValueKind == JsonValueKind.Null ? (int?)null : Number(item, "vote", 10, 100);
        var labels = Array(item, "labels").EnumerateArray().Select(label =>
            new SiteLibraryLabel(Number(label, "id"), Text(label, "label") ?? throw Invalid())).ToImmutableArray();
        var states = labels.Select(label => CollectionProgress.ForCode(CollectionSite.Vndb, label.Id)?.Local)
            .OfType<string>().Distinct().ToArray();
        var state = states.Length == 1 ? states[0] : null;
        return new(id!, title, Text(vn, "alttitle") ?? "", 4, vote, state, labels)
        {
            ConflictingStatus = states.Length > 1,
            Notes = Text(item, "notes"),
            Started = Text(item, "started"),
            Finished = Text(item, "finished"),
            Added = Unix(item, "added"),
            Updated = Unix(item, "lastmod"),
            Voted = Unix(item, "voted"),
            Releases = Array(item, "releases").EnumerateArray().Select(release =>
                CatalogIds.IsVndb(Text(release, "id"), 'r')
                    ? new SiteLibraryRelease(Text(release, "id")!, Number(release, "list_status", 0, 4))
                    : throw Invalid()).ToImmutableArray()
        };
    }

    private static void Collect(Dictionary<string, SiteLibraryRecord> records, SiteLibraryRecord item)
    {
        if (records.TryAdd(item.WorkId, item)) return;
        var existing = records[item.WorkId];
        if (existing with { Labels = item.Labels, Releases = item.Releases } != item ||
            !existing.Labels.SequenceEqual(item.Labels) || !existing.Releases.SequenceEqual(item.Releases))
            throw Inconsistent();
    }

    private static JsonElement Property(JsonElement json, string key)
        => json.ValueKind == JsonValueKind.Object && json.TryGetProperty(key, out var value) ? value : throw Invalid();

    private static JsonElement Array(JsonElement json, string key)
        => Property(json, key) is { ValueKind: JsonValueKind.Array } array ? array : throw Invalid();

    private static bool Boolean(JsonElement json, string key) => Property(json, key).ValueKind switch
    { JsonValueKind.True => true, JsonValueKind.False => false, _ => throw Invalid() };

    private static int Number(JsonElement json, string key, int min = 0, int max = int.MaxValue)
        => Property(json, key) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var number) &&
            number >= min && number <= max
            ? number
            : throw Invalid();

    private static int? OptionalNumber(JsonElement json, string key) => json.TryGetProperty(key, out _)
        ? Number(json, key)
        : null;

    private static string? Text(JsonElement json, string key)
    {
        if (json.ValueKind != JsonValueKind.Object) throw Invalid();
        if (!json.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : throw Invalid();
    }

    private static DateTimeOffset? Unix(JsonElement json, string key)
    {
        if (!json.TryGetProperty(key, out var n) || n.ValueKind == JsonValueKind.Null) return null;
        if (n.ValueKind != JsonValueKind.Number || !n.TryGetInt64(out var epoch) || epoch is < 0 or > 253402300799)
            throw Invalid();
        return DateTimeOffset.FromUnixTimeSeconds(epoch);
    }

    private static CollectionSyncException Invalid() => new(CollectionSyncFailure.InvalidResponse);

    private static CollectionSyncException Inconsistent() => new(CollectionSyncFailure.LibraryChanged);
}
