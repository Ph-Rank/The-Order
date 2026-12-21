using System.Globalization;
using System.Text.Json;
using static TheOrder.Application.WatchLinkKind;

namespace TheOrder.Application;

// Only exact IDs may match. A present null is an ambiguous key, even if the
// second ID is unique. A supplement may enrich an existing row, never create one.
internal sealed class BangumiWatchIndex
{
    private sealed record Site(string Key, string Id, string Url, WatchLinkKind Kind, string Platform,
        string[] Regions, string? Season, string? Comment);

    private sealed record Row(int Ordinal, AnimeWatchIdentity Identity, string Type, DateOnly? Date,
        Site[] Sites, int DeclaredBroadcasts);

    private readonly Dictionary<string, Row?> bangumi = new(StringComparer.Ordinal);
    private readonly Dictionary<int, Row?> aniList = [];
    private readonly HashSet<string> shared = new(StringComparer.Ordinal);
    private readonly WatchLinkEvidence listed;
    private readonly int inputItems;
    private int indexedItems;
    private int rejectedSites;

    private BangumiWatchIndex(WatchLinkEvidence proof, int count) => (listed, inputItems) = (proof, count);

    internal (int InputItems, int IndexedItems, int RejectedRows, int RejectedSites, int AmbiguousIdentityKeys)
        Statistics => (inputItems, indexedItems, inputItems - indexedItems, rejectedSites,
            bangumi.Values.Count(x => x is null) + aniList.Values.Count(x => x is null));

    internal WatchDataResult Find(WatchDataQuery query, BangumiWatchIndex? supplement, string? warning)
    {
        var row = Resolve(query.Identity, out var match);
        var version = listed.DataVersion!;
        if (row is null)
            return new([], match, match switch
            {
                WatchDataMatch.AmbiguousIdentity => "放送数据中的作品编号存在重复，暂未采用该映射。",
                WatchDataMatch.IdentityConflict => "放送数据的作品编号不一致，暂未采用该映射。",
                _ => warning
            }, version);
        if (!Granularity(row, query))
            return new([], WatchDataMatch.GranularityConflict, "放送数据的类型或首播季度与当前条目不一致，暂未采用该映射。",
                version, row.Ordinal, row.Type, row.Date?.ToString("yyyy-MM-dd"));
        var extra = supplement?.Resolve(row.Identity, out _);
        if (extra is not null && (extra.Type != row.Type || row.Date is null || extra.Date != row.Date))
            extra = null;
        var links = new List<WatchLink>();
        foreach (var site in row.Sites)
        {
            var url = site.Url;
            var kind = site.Kind;
            var note = listed.Note;
            WatchLinkEvidence[] sources;
            if (shared.Contains(url))
            {
                kind = Information;
                note = "此平台链接被多个条目共用，可能为系列或合集页。";
                sources = [listed];
            }
            // Never infer a season ID from a media ID. Require a single explicit
            // match in a fork row of the same identity, format and premiere date.
            else if (kind == Information && site.Key.StartsWith("bilibili", StringComparison.Ordinal)
                && extra?.Sites.Where(s => s.Key == site.Key && s.Id == site.Id).ToArray() is [{ Season: { } id }]
                && supplement is not null && !supplement.shared.Contains(id))
            {
                url = "https://www.bilibili.com/bangumi/play/ss" + id;
                kind = Playback;
                sources = [listed, supplement.listed,
                    new("Bilibili 作品页", site.Url, "主库 media_id 对应的作品页；编号未被用来推算 season_id。", DataVersion: version)];
            }
            else sources = [listed];
            links.Add(new(row.Identity, site.Platform, url, kind, [.. site.Regions],
                WatchLinkVerification.ProviderListed,
                sources, site.Comment is { } comment ? note + " " + comment : note));
        }
        var merged = WatchLinks.Merge(query.Identity, links, WatchLinkSort.SourceOrder);
        var status = merged.Length > 0 ? WatchDataMatch.Matched
            : row.DeclaredBroadcasts > 0 ? WatchDataMatch.MatchedFilteredBroadcast
            : WatchDataMatch.MatchedNoBroadcast;
        if (status == WatchDataMatch.MatchedFilteredBroadcast)
            warning ??= "上游收录了放送站点，但当前链接格式暂不支持，已保留其他来源。";
        return new(merged, status, warning, version, row.Ordinal, row.Type, row.Date?.ToString("yyyy-MM-dd"));
    }

    private Row? Resolve(AnimeWatchIdentity id, out WatchDataMatch match)
    {
        match = WatchDataMatch.NotRecorded;
        if (!id.IsValid)
        {
            match = WatchDataMatch.IdentityConflict;
            return null;
        }
        Row? bg = null, ani = null;
        if (id.BangumiId is { } bid && bangumi.TryGetValue(bid, out bg) && bg is null
            || id.AniListId is { } aid && aniList.TryGetValue(aid, out ani) && ani is null)
        {
            match = WatchDataMatch.AmbiguousIdentity;
            return null;
        }
        var row = bg ?? ani;
        if (row is null) return null;
        bool differentRows = bg is not null && ani is not null && !ReferenceEquals(bg, ani);
        if (differentRows || !row.Identity.Matches(id))
        {
            match = WatchDataMatch.IdentityConflict;
            return null;
        }
        match = WatchDataMatch.Matched;
        return row;
    }

    private static bool Granularity(Row row, WatchDataQuery query)
    {
        var type = query.Format?.ToUpperInvariant() switch
        {
            "TV" or "TV_SHORT" => "tv",
            "MOVIE" or "剧场版" => "movie",
            "OVA" => "ova",
            "ONA" or "WEB" => "web",
            _ => null
        };
        if (type is not null && type != row.Type) return false;
        if (row.Date is not { } date || query.StartDate is not { Length: >= 4 } expected)
            return true;
        if (!int.TryParse(expected.AsSpan(0, 4), out var year)) return false;
        if (DateOnly.TryParseExact(expected, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out var exact) && Math.Abs(date.DayNumber - exact.DayNumber) <= 3)
            return true;
        if (year != date.Year) return false;
        return expected.Length < 7 || int.TryParse(expected.AsSpan(5, 2), out var month) &&
            month is >= 1 and <= 12 && (month - 1) / 3 == (date.Month - 1) / 3;
    }

    internal static BangumiWatchIndex Parse(BangumiWatchDataset source)
    {
        using var document = JsonDocument.Parse(source.Decode(), new JsonDocumentOptions { MaxDepth = 48 });
        var root = document.RootElement;
        var fields = new HashSet<string>(StringComparer.Ordinal);
        RequireUniqueFields(root, fields);
        if (!root.TryGetProperty("siteMeta", out var metadata) || metadata.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array ||
            items.GetArrayLength() is < 1 or > 25000)
            throw new InvalidDataException("放送数据缺少完整目录。");
        RequireUniqueFields(metadata, fields);

        bool supplement = source.Repository == "wan0ge/bangumi-data";
        var proof = supplement
            ? new WatchLinkEvidence(source.Repository, source.SourceUrl,
                "明确 season_id；已核对主库作品编号、类型、首播日期和 media_id。", DataVersion: source.DataVersion)
            : new WatchLinkEvidence("bangumi-data", source.SourceUrl,
                "放送站点收录；未核验当前版权或播放权限。", DataVersion: source.DataVersion);
        var index = new BangumiWatchIndex(proof, items.GetArrayLength());
        var reader = new RowReader(metadata, fields, supplement);
        var firstRow = new Dictionary<string, int>(StringComparer.Ordinal);
        int ordinal = 0;
        foreach (var item in items.EnumerateArray())
        {
            ordinal++;
            var row = reader.ReadRow(item, ordinal);
            if (row is null) continue;
            index.Add(row, firstRow, supplement);
        }
        if (index.indexedItems == 0) throw new InvalidDataException("放送数据没有可核对的作品编号。");
        index.rejectedSites = reader.RejectedSites;
        return index;
    }

    private void Add(Row row, Dictionary<string, int> firstRow, bool supplement)
    {
        indexedItems++;
        if (row.Identity.BangumiId is { } bg && !bangumi.TryAdd(bg, row)) bangumi[bg] = null;
        if (row.Identity.AniListId is { } ani && !aniList.TryAdd(ani, row)) aniList[ani] = null;
        foreach (var site in row.Sites)
        {
            var target = supplement ? site.Season! : site.Url;
            if (!firstRow.TryAdd(target, row.Ordinal) && firstRow[target] != row.Ordinal)
                shared.Add(target);
        }
    }

    // These caches end with the JSON document. No JsonElement survives publication of the index.
    private sealed class RowReader(JsonElement metadata, HashSet<string> fields, bool supplement)
    {
        private sealed record Station(string Key, string? Title, string? Template, string[]? Regions);
        private readonly Dictionary<string, Station?> stations = new(StringComparer.Ordinal);
        public int RejectedSites { get; private set; }

        public Row? ReadRow(JsonElement item, int ordinal)
        {
            RequireUniqueFields(item, fields);
            var type = Text(item, "type", 20);
            if (type is not ("tv" or "web" or "movie" or "ova") ||
                !item.TryGetProperty("sites", out var sites) || sites.ValueKind != JsonValueKind.Array ||
                sites.GetArrayLength() > 64)
                return null;

            string? bg = null;
            int? ani = null;
            bool conflict = false;
            var links = new List<Site>();
            int broadcastCount = 0;
            foreach (var site in sites.EnumerateArray())
            {
                RequireUniqueFields(site, fields);
                var key = Text(site, "site", 100);
                var id = Text(site, "id", 500);
                if (key is null || id is null) continue;

                if (key == "bangumi" && CatalogIds.IsNumber(id))
                {
                    conflict |= bg is not null && bg != id;
                    bg = id;
                }
                if (key == "aniList" && CatalogIds.IsNumber(id) && int.TryParse(id, out var number))
                {
                    conflict |= ani is not null && ani != number;
                    ani = number;
                }

                if (StationFor(key) is not { } station) continue;
                broadcastCount++;
                // Keep rows without an explicit season in the supplement's identity
                // indexes. They still prevent an ambiguous match.
                var season = supplement ? Text(site, "season_id", 20) : null;
                if (supplement && !CatalogIds.IsNumber(season)) continue;
                if (ReadSite(site, station, id, season) is { } link) links.Add(link);
                else RejectedSites++;
            }

            if (conflict || ani is null && bg is null) return null;
            var date = DateTimeOffset.TryParse(Text(item, "begin", 100), CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var instant) ? DateOnly.FromDateTime(instant.UtcDateTime) : (DateOnly?)null;
            return new(ordinal, new(ani, bg), type, date, links.ToArray(), broadcastCount);
        }

        private static Site? ReadSite(JsonElement site, Station station, string id, string? season)
        {
            if (station.Template is not { } template || !template.Contains("{{id}}", StringComparison.Ordinal) ||
                station.Title is null)
                return null;
            var url = Text(site, "url", 2048) ?? template.Replace("{{id}}", id, StringComparison.Ordinal);
            var regions = site.TryGetProperty("regions", out _) ? Regions(site) : station.Regions;
            if (regions is null || Destination(station.Key, url) is not { } kind) return null;
            return new(station.Key, id, url, kind, station.Title, regions, season, Text(site, "comment", 800));
        }

        private Station? StationFor(string key)
        {
            if (stations.TryGetValue(key, out var station)) return station;
            if (metadata.TryGetProperty(key, out var meta) && Text(meta, "type", 20) == "onair")
            {
                RequireUniqueFields(meta, fields);
                station = new(key, Text(meta, "title", 100), Text(meta, "urlTemplate", 2048), Regions(meta));
            }
            stations.Add(key, station);
            return station;
        }
    }

    private static void RequireUniqueFields(JsonElement value, HashSet<string> fields)
    {
        if (value.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("放送数据包含重复或无效字段。");
        fields.Clear();
        foreach (var field in value.EnumerateObject())
            if (!fields.Add(field.Name)) throw new InvalidDataException("放送数据包含重复或无效字段。");
    }

    private static string? Text(JsonElement value, string key, int cap) => value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty(key, out var item)
        && item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s && MediaFields.Line(s, cap)
            ? s
            : null;

    private static string[]? Regions(JsonElement owner)
    {
        if (!owner.TryGetProperty("regions", out var value)) return [];
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() > 64) return null;
        var output = new List<string>();
        foreach (var r in value.EnumerateArray())
        {
            if (r.ValueKind != JsonValueKind.String || r.GetString() is not { Length: 2 } s ||
                !s.All(char.IsAsciiLetterUpper))
                return null;
            output.Add(s);
        }
        return output.Distinct().ToArray();
    }

    // Key, destination and purpose form a single allowlist. A remote template
    // cannot promote an information page to a player or add another host.
    private static WatchLinkKind? Destination(string key, string url)
    {
        if (!MediaLinks.TryParse(url, out var uri)) return null;
        var p = uri.AbsolutePath;
        bool Starts(string prefix) => p.StartsWith(prefix, StringComparison.Ordinal);
        bool Numbered(string prefix) => Starts(prefix) && CatalogIds.IsNumber(p[prefix.Length..].TrimEnd('/'));
        // Only a literal player host can assert playback.
        var player = uri.Host == uri.IdnHost ? Playback : Information;
        return (key, uri.IdnHost) switch
        {
            ("bilibili" or "bilibili_hk_mo" or "bilibili_hk_mo_tw" or "bilibili_tw",
                "www.bilibili.com" or "bilibili.com")
                => Numbered("/bangumi/media/md")
                    ? Information
                    : Numbered("/bangumi/play/ss") || Numbered("/bangumi/play/ep") ? player : null,
            ("acfun", "www.acfun.cn") when Starts("/bangumi/aa") => player,
            ("youku", "list.youku.com") when Starts("/show/id_") => Information,
            ("youku", "v.youku.com") when Starts("/v_show/id_") => player,
            ("qq", "v.qq.com") when Starts("/detail/") => Information,
            ("qq", "v.qq.com") when Starts("/x/cover/") || Starts("/x/page/") => player,
            ("iqiyi", "www.iqiyi.com") when Starts("/a_") => Information,
            ("iqiyi", "www.iqiyi.com") when Starts("/v_") => player,
            ("letv", "www.le.com") when Starts("/comic/") => Information,
            ("mgtv", "www.mgtv.com") when Starts("/h/") || Starts("/b/") => Information,
            ("nicovideo", "ch.nicovideo.jp") when p.Length > 1 &&
                !p.Contains("redirect", StringComparison.OrdinalIgnoreCase) => Information,
            ("netflix", "www.netflix.com") when Starts("/title/") => Information,
            ("netflix", "www.netflix.com") when Starts("/watch/") => player,
            ("gamer" or "gamer_hk", "acg.gamer.com.tw") when p == "/acgDetail.php" => Information,
            ("gamer" or "gamer_hk", "anime.gamer.com.tw") when p == "/animeRef.php" => Information,
            ("gamer" or "gamer_hk", "anime.gamer.com.tw") when p == "/animeVideo.php" => player,
            ("muse_hk" or "muse_tw" or "ani_one" or "ani_one_asia" or "youtube" or "tropics" or "mighty",
                "www.youtube.com")
                when p == "/playlist" && uri.Query.Contains("list=", StringComparison.Ordinal)
                    || p == "/watch" && uri.Query.Contains("v=", StringComparison.Ordinal) => player,
            ("viu", "www.viu.com") when Starts("/ott/") && p.Contains("/vod/", StringComparison.Ordinal) => Information,
            ("mytv", "www.mytvsuper.com") when Starts("/tc/programme/") => Information,
            ("disneyplus", "www.disneyplus.com") when Starts("/series/") || Starts("/movies/") => Information,
            ("abema", "abema.tv") when Starts("/video/title/") => Information,
            ("abema", "abema.tv") when Starts("/video/episode/") => player,
            ("unext", "video.unext.jp") when Starts("/title/") => Information,
            ("crunchyroll", "www.crunchyroll.com") when p.Contains("/series/", StringComparison.Ordinal) ||
                p.Contains("/watch/", StringComparison.Ordinal) => Information,
            ("danime", "animestore.docomo.ne.jp") when p == "/animestore/ci_pc" => Information,
            ("prime", "www.amazon.co.jp" or "www.amazon.com") when Starts("/gp/video/detail/") => Information,
            _ => null
        };
    }
}
