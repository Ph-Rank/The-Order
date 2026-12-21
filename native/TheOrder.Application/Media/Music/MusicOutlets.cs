using System.Text.RegularExpressions;

namespace TheOrder.Application;

public enum MusicOutletKind { Listening, Purchase, Information }

public enum MusicOutletSort { DomesticFirst, SourceOrder, PlatformName }

public sealed record MusicOutletRelationship(MusicBrainzReference Entity, string Type, string Direction,
    string OriginalUrl, string? TypeId = null, string? UrlId = null);

// Entity is the exact MB Release/Recording which supplied this URL, not a group or Work.
public sealed record MusicOutletLink(MusicBrainzReference Entity, string Platform, string Url, MusicOutletKind Kind,
    string TargetLayer, ImmutableArray<string> Regions, ImmutableArray<WatchLinkEvidence> Sources)
{
    public string RelationshipType { get; init; } = "";
    // Optional for old remote caches. Normalization must not invent a lost original URL.
    public ImmutableArray<MusicOutletRelationship> Relationships { get; init; } = [];
}

public sealed record MusicOutletSnapshot(MusicBrainzReference Entity, string Title, string Artist, string? GroupId,
    ImmutableArray<string> Formats, int? TrackCount, string? Date, string? Barcode,
    ImmutableArray<MusicOutletLink> Links, DateTimeOffset FetchedAtUtc)
{
    public string? ReleaseStatus { get; init; }
    public string CacheKey => $"outlets:{(int)Entity.Kind}:{Entity.Id}";
}

public sealed record MusicOutletResult(MusicOutletSnapshot Snapshot, bool FromCache, bool IsStale, string? Warning);

public sealed record MusicDigitalOutletResult(MusicOutletResult[] Editions, bool Incomplete, string? Warning);

public interface IMusicOutletProvider
{
    Task<MusicOutletSnapshot> FetchOutletsAsync(MusicBrainzReference reference, CancellationToken cancellation);
}

public interface IMusicListeningReader
{
    Task<MusicOutletResult> LoadOutletsAsync(MusicBrainzReference reference, bool refresh,
        CancellationToken cancellation);

    Task<MusicDigitalOutletResult> LoadDigitalOutletsAsync(MusicOutletSnapshot current, CancellationToken cancellation);

    Task<AppleCatalogResult> SearchAppleAsync(MusicOutletSnapshot current, string country, bool refresh,
        CancellationToken cancellation);

    Task<MediaUserLinks> ReadAppleChoicesAsync(MusicBrainzReference release, CancellationToken cancellation);

    Task<MediaUserLinks> ChangeAppleChoiceAsync(MusicBrainzReference release, AppleAlbumCandidate? candidate,
        MediaIdentityReference target, long revision, CancellationToken cancellation);
}

public static class MusicOutlets
{
    public static bool Reference(MusicBrainzReference? value) => value is not null &&
        MusicBrainzReference.ValidId(value.Id)
        && value.Kind is MusicBrainzEntityKind.Release or MusicBrainzEntityKind.Recording;

    public static bool OtherDigitalRelease(MusicOutletSnapshot current, MusicOutletSnapshot other) =>
        other.Entity.Kind == MusicBrainzEntityKind.Release && OtherDigitalRelease(current, other.Entity.Id,
            other.GroupId, other.ReleaseStatus, other.Formats);

    internal static bool OtherDigitalRelease(MusicOutletSnapshot current, string id, string? group,
        string? status, ImmutableArray<string> formats) =>
        current.GroupId is not null && current.GroupId == group && current.Entity.Id != id
        && status == "Official" && formats.Length > 0 && formats.All(f => f == "Digital Media");

    public static string[] StoreCountries => ["JP", "CN", "US"];

    public static bool Country(string? value) => value is "JP" or "CN" or "US";
    public static bool Valid(MusicOutletLink? link) => VerifiedDestination(link) is not null;

    private static Destination? VerifiedDestination(MusicOutletLink? link)
    {
        if (link is null || !Reference(link.Entity) || !Enum.IsDefined(link.Kind)
            || !MediaFields.Line(link.Platform, 100, false) || !MediaLinks.TryParse(link.Url, out var uri) ||
            IsListingUrl(uri)
            || !MediaFields.Line(link.RelationshipType, 200, false) ||
            link.TargetLayer is not ("Album" or "Recording" or "Page")
            || !MediaFields.Lines(link.Regions, 16, 20) || link.Sources is not
            {
                IsDefault: false,
                Length: > 0 and <= 8
            }
            || !link.Sources.All(s => s is not null && MediaFields.Line(s.Source, 100, false) &&
                MediaLinks.SafeUrl(s.Url)
                && MediaFields.Line(s.Note, 1000) && (s.DataVersion is null || MediaFields.Line(s.DataVersion, 100))))
            return null;

        var target = Classify(uri, link.Entity, link.RelationshipType);
        if (link.Kind == MusicOutletKind.Listening &&
            (target.Kind != link.Kind || target.Layer != link.TargetLayer || target.Platform != link.Platform))
            return null;
        if (link.Kind == MusicOutletKind.Purchase && target.Kind != link.Kind) return null;
        if (link.Relationships is not { IsDefault: false, Length: <= 16 }) return null;
        foreach (var row in link.Relationships)
            if (row is null || row.Entity != link.Entity || !MediaFields.Line(row.Type, 200, false) ||
                row.Direction != "forward"
                || !MediaLinks.TryParse(row.OriginalUrl, out var source) || Platform(source).Url != target.Url
                || row.TypeId is not null && !MusicBrainzReference.ValidId(row.TypeId)
                || row.UrlId is not null && !MusicBrainzReference.ValidId(row.UrlId))
                return null;
        return target;
    }

    public static bool Valid(MusicOutletSnapshot? value) => value is not null && Reference(value.Entity)
        && MediaFields.Line(value.Title, 2000, false) && MediaFields.Line(value.Artist, 2000)
        && (value.GroupId is null || value.Entity.Kind == MusicBrainzEntityKind.Release &&
            MusicBrainzReference.ValidId(value.GroupId))
        && MediaFields.Lines(value.Formats, 16, 100) && value.TrackCount is null or >= 0 and <= 5000
        && (value.Date is null || MusicBrainzValidation.Date(value.Date))
        && (value.Barcode is null || MediaFields.Line(value.Barcode, 100)) && value.FetchedAtUtc != default
        && (value.ReleaseStatus is null || value.Entity.Kind == MusicBrainzEntityKind.Release &&
            MediaFields.Line(value.ReleaseStatus, 100))
        && value.Links is { IsDefault: false, Length: <= 64 } &&
        value.Links.All(l => Valid(l) && l.Entity == value.Entity);

    public static MusicOutletLink? FromRelationship(MusicBrainzReference entity, string type, string direction,
        bool ended, string url, DateTimeOffset stamp, string? typeId = null, string? urlId = null)
    {
        if (!Reference(entity) || direction != "forward" || ended || !MediaLinks.TryParse(url, out var uri) ||
            IsListingUrl(uri)
            || !MediaFields.Line(type, 200, false))
            return null;
        var target = Classify(uri, entity, type);
        return new(entity, target.Platform, target.Url, target.Kind, target.Layer, target.Regions,
            [new("MusicBrainz", entity.Url, type + " · 来源收录，当前地区与订阅条件以平台为准", stamp)])
        { RelationshipType = type, Relationships = [new(entity, type, direction, url, typeId, urlId)] };
    }

    private readonly record struct Destination(string Platform, string Layer, string Url,
        ImmutableArray<string> Regions,
        MusicOutletKind Kind = MusicOutletKind.Information);

    private static Destination Classify(Uri uri, MusicBrainzReference entity, string type)
    {
        var target = Platform(uri);
        // A domain alone never establishes playback, nor can an album URL stand for a recording.
        if (type is "streaming" or "free streaming" or "paid streaming" && target.Platform != uri.Host
            && target.Layer == (entity.Kind == MusicBrainzEntityKind.Release ? "Album" : "Recording"))
            return target with { Kind = MusicOutletKind.Listening };
        if (type is "purchase for download" or "purchase for mail-order")
            return target with
            {
                Kind = MusicOutletKind.Purchase,
                Platform = target.Platform == "Apple Music" ? "iTunes 商店" : target.Platform
            };
        return target;
    }

    // Classify the target of the URL first. Only Classify can grant listening or
    // purchase status, using the relationship and the exact MusicBrainz entity.
    private static Destination Platform(Uri uri)
    {
        var query = MediaLinks.QueryWithoutTracking(uri,
            static key => key is "si" or "uo" or "app" or "at" or "ct" or "itsct" or "itscg" or "ls");
        var url = uri.GetLeftPart(UriPartial.Path) + query + uri.Fragment;
        var path = uri.AbsolutePath.Trim('/').Split('/');

        switch (uri.Host)
        {
            case "open.spotify.com":
                if (path.Length == 3 && path[0].StartsWith("intl-")) path = path[1..];
                return new("Spotify", AlbumOrTrack(path, static id => Regex.IsMatch(id, "^[A-Za-z0-9]{10,30}$")), url, []);
            case "deezer.com" or "www.deezer.com":
                if (path.Length == 3 && path[0].Length == 2) path = path[1..];
                return new("Deezer", AlbumOrTrack(path, Digits), url, []);
            case string host when host.EndsWith(".bandcamp.com", StringComparison.Ordinal):
                return new("Bandcamp", AlbumOrTrack(path), url, []);
            case "listen.tidal.com" or "tidal.com":
                return new("Tidal", path.Length >= 2 ? AlbumOrTrack(path.AsSpan()[^2..]) : "Page", url, []);
            case "open.qobuz.com" or "www.qobuz.com":
                var layer = path.Contains("album") ? "Album" : path.Contains("track") ? "Recording" : "Page";
                return new("Qobuz", layer, url, []);
            case "music.apple.com" or "itunes.apple.com":
                return Apple(uri, path, url);
            case "music.youtube.com":
                return new("YouTube Music", YouTubeLayer(path, Query(uri.Query)), url, []);
            case "music.163.com" or "m.music.163.com":
                return NetEase(uri) ?? new Destination("网易云音乐", "Page", url, []);
            case "y.qq.com" or "i.y.qq.com":
                return new("QQ 音乐", QqLayer(path, uri.Query), url, []);
            case "www.kugou.com" or "kugou.com" or "m.kugou.com" or "pc.service.kugou.com":
                return new("酷狗音乐", KugouLayer(uri), url, []);
            default:
                return new(uri.Host, "Page", url, []);
        }
    }

    private static string AlbumOrTrack(ReadOnlySpan<string> path, Func<string, bool>? valid = null)
    {
        if (path is not ["album" or "track", var id] || valid?.Invoke(id) == false) return "Page";
        return path[0] == "album" ? "Album" : "Recording";
    }

    private static Destination Apple(Uri uri, string[] path, string url)
    {
        var store = uri.Host == "music.apple.com" ? "Apple Music" : "iTunes 商店";
        var id = path[^1];
        if (id.StartsWith("id", StringComparison.Ordinal)) id = id[2..];
        if (path is not [{ Length: 2 }, "album" or "song", .., _] || !Digits(id))
            return new(store, "Page", url, []);

        var song = path[1] == "song" || HasQueryParameter(uri.Query, "i");
        return new(store, song ? "Recording" : "Album", url, [path[0].ToUpperInvariant()]);
    }

    private static string YouTubeLayer(string[] path, Dictionary<string, string> query)
    {
        if (path is ["playlist"] && query.TryGetValue("list", out var list) &&
            Regex.IsMatch(list, "^OLAK5uy_[A-Za-z0-9_-]{10,100}$"))
            return "Album";
        if (path is ["watch"] && query.TryGetValue("v", out var video) &&
            Regex.IsMatch(video, "^[A-Za-z0-9_-]{11}$"))
            return "Recording";
        return "Page";
    }

    private static Destination? NetEase(Uri uri)
    {
        // The same link may use a hash route or a path. Keep only an unambiguous ID.
        string route = uri.Fragment.StartsWith("#/") ? uri.Fragment[1..] : uri.PathAndQuery;
        var parts = route.Split('?', 2);
        var kind = parts[0].Trim('/');
        if (kind is not ("album" or "song") || parts.Length < 2 ||
            !Query(parts[1]).TryGetValue("id", out var id) || !Digits(id))
            return null;
        return new("网易云音乐", kind == "album" ? "Album" : "Recording", $"https://music.163.com/{kind}?id={id}", []);
    }

    private static string QqLayer(string[] path, string query)
    {
        const string midPattern = "^[A-Za-z0-9]{1,64}$";
        if (path is [.., "albumDetail" or "songDetail", var mid] && Regex.IsMatch(mid, midPattern))
            return path[^2] == "albumDetail" ? "Album" : "Recording";
        if (path is [.., "album" or "cover" or "song", var file] && Regex.IsMatch(file, @"^[A-Za-z0-9]{1,64}\.html$"))
            return path[^2] == "song" ? "Recording" : "Album";

        string? kind = path[^1] switch { "album.html" => "album", "songDetail.html" => "song", _ => null };
        if (kind is null) return "Page";
        var values = Query(query);
        if (values.TryGetValue(kind + "mid", out var key) && Regex.IsMatch(key, midPattern) ||
            values.TryGetValue(kind + "id", out var id) && Digits(id))
            return kind == "album" ? "Album" : "Recording";
        return "Page";
    }

    private static string KugouLayer(Uri uri)
    {
        string path = uri.AbsolutePath;
        if (Regex.IsMatch(path, @"^/album/info/[A-Za-z0-9]+/?$") ||
            Regex.IsMatch(path, @"^/yy/album/single/[1-9][0-9]*\.html$") ||
            uri.Host == "pc.service.kugou.com" && Regex.IsMatch(path, @"^/yueku/v9/album/single/[1-9][0-9]*-[0-9]+\.html$"))
            return "Album";
        if (Regex.IsMatch(path, @"^/song(?:-[0-9]+)?/[A-Za-z0-9]+\.html$")) return "Recording";
        if (path.Trim('/') == "song" && Query(uri.Fragment.TrimStart('#')).TryGetValue("hash", out var hash)
            && Regex.IsMatch(hash, "^[A-Fa-f0-9]{32}$"))
            return "Recording";
        return "Page";
    }

    private static bool IsListingUrl(Uri uri)
    {
        var path = uri.AbsolutePath.Trim('/');
        if (uri.Fragment.StartsWith("#/search", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("search/", StringComparison.OrdinalIgnoreCase) ||
            path.Equals("search", StringComparison.OrdinalIgnoreCase))
            return true;
        if (uri.Host is "y.qq.com" or "i.y.qq.com" && path is "n/ryqq/search" or "n/yqq/search.html")
            return true;
        if (uri.Host is "www.kugou.com" or "kugou.com" && path == "yy/html/search.html")
            return true;
        return path.Length == 0 && uri.Fragment.Length == 0 &&
            uri.Host is "music.163.com" or "m.music.163.com" or "y.qq.com" or "i.y.qq.com"
            or "kugou.com" or "www.kugou.com" or "open.spotify.com" or "music.apple.com" or
                "itunes.apple.com" or "deezer.com" or "www.deezer.com";
    }

    internal static Dictionary<string, string> Query(string text) =>
        text.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(x => x.Split('=', 2)).Where(x => x.Length == 2).GroupBy(x => x[0], StringComparer.Ordinal)
        .Where(x => x.Count() == 1).ToDictionary(x => x.Key, x => x.Single()[1], StringComparer.Ordinal);

    internal static bool HasQueryParameter(string text, string name) =>
        text.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Any(x => Uri.UnescapeDataString(x.Split('=')[0]).Equals(name, StringComparison.OrdinalIgnoreCase));

    public static bool Digits(string value) => value is { Length: > 0 and <= 20 } &&
        value[0] is >= '1' and <= '9' && value.All(char.IsAsciiDigit);

    public static string PurposeLabel(MusicOutletLink link) => link.Kind switch
    {
        MusicOutletKind.Listening when link.RelationshipType is "streaming" or "free streaming"
            && link.Sources.Any(x => x.Source == "MusicBrainz" && x.Url == link.Entity.Url) => "正版收听 · MusicBrainz 收录",
        MusicOutletKind.Listening => "平台收听入口",
        MusicOutletKind.Purchase => "购买页面",
        _ => "资料链接"
    };

    public static ImmutableArray<MusicOutletLink> Merge(IEnumerable<MusicOutletLink> input, MusicOutletSort sort)
    {
        var rows = new Dictionary<(MusicBrainzReference, string), MusicOutletLink>();
        foreach (var value in input.Take(256))
        {
            // Reclassify disposable metadata with the same rules as live links. Keep original proof.
            if (VerifiedDestination(value) is not { } target) continue;
            var item = value with
            {
                Platform = target.Platform,
                Url = target.Url,
                Kind = target.Kind,
                TargetLayer = target.Layer
            };
            var key = (item.Entity, item.Url);
            if (!rows.TryGetValue(key, out var old))
            {
                rows.Add(key, item);
                continue;
            }
            var preferred = item.Kind < old.Kind || item.Kind == old.Kind &&
                StringComparer.Ordinal.Compare(item.RelationshipType, old.RelationshipType) < 0
                ? item
                : old;
            rows[key] = preferred with
            {
                Sources = old.Sources.Concat(item.Sources).Distinct().Take(8).ToImmutableArray(),
                Regions = old.Regions.Concat(item.Regions).Distinct().Take(16).ToImmutableArray(),
                Relationships = old.Relationships.Concat(item.Relationships).Distinct().Take(16).ToImmutableArray()
            };
        }
        return MediaLinks.OrderPlatforms(rows.Values, x => x.Platform, sort == MusicOutletSort.DomesticFirst
            ? ["网易云音乐", "QQ 音乐", "酷狗音乐"]
            : [], sort == MusicOutletSort.PlatformName).ToImmutableArray();
    }
}
