using System.Globalization;
using System.Text.RegularExpressions;
using static TheOrder.Application.BookOutletKind;
using static TheOrder.Application.BookOutletLevel;

namespace TheOrder.Application;

// Provider statements, not independent copyright or availability verification.
// Optional fields are additive to existing, disposable metadata caches.
public sealed record BookExternalLink(int Id, string Site, string? Url, string Type,
    string? Language = null, string? Notes = null, bool IsDisabled = false);

public enum BookOutletKind { Reading, Sample, Ebook, Print, Official, Information }

public enum BookOutletLevel { Unspecified, Series, Volume, Publication, Chapter, Collection }

public sealed record BookOutletEvidence(BookIdentity Identity, string Format, string SourceUrl,
    BookExternalLink Original, DateTimeOffset FetchedAtUtc)
{
    public string? CrossReference { get; init; }
}

public sealed record BookOutletLink(string Platform, string Url, BookOutletKind Kind, BookOutletLevel Level,
    string? Language, string? Storefront, string? Volume, string? Isbn, string Purpose, BookOutletEvidence[] Sources);

public sealed record BookLinkReview(BookExternalLink Original, string Reason);

public sealed record BookOutletSet(BookOutletLink[] Links, BookLinkReview[] Excluded);

public static class BookOutlets
{
    public static bool ValidRaw(BookExternalLink? value) => value is not null && value.Id >= 0
        && MediaFields.Text(value.Site, 100, false) && MediaFields.OptionalText(value.Url, 2048)
        && MediaFields.Text(value.Type, 100) && MediaFields.OptionalText(value.Language, 100)
        && MediaFields.OptionalText(value.Notes, 500);

    private static bool Match(string value, string pattern) => Regex.IsMatch(value, pattern,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));

    public static string Medium(string format) => format switch
    {
        "NOVEL" or "小说" or "轻小说" => "NOVEL",
        "MANGA" or "ONE_SHOT" or "漫画" => "MANGA",
        _ => ""
    };

    public static BookOutletSet FromAniList(AniListDetails details)
    {
        var work = details.Media;
        if (work.Kind != AniListMediaKind.Manga || !AniListValidation.Details(details)) return new([], []);
        var identity = new BookIdentity("AniList", work.Id.ToString(CultureInfo.InvariantCulture), BookEntityLevel.Unknown);
        return From(identity, work.Format, work.Url, details.BookLinks, details.FetchedAtUtc);
    }

    public static BookOutletSet FromBangumi(BangumiSubjectDetails details)
    {
        if (details.Kind != BangumiRelationKind.Book ||
            !BangumiSubjectDetailsService.Valid(details.Id, details.Kind, details))
            return new([], []);
        return From(BookSource.From(details).Identity, details.Platform ?? "", details.Url,
            details.BookFacts?.ExternalLinks ?? [], details.FetchedAtUtc);
    }

    public static BookOutletSet From(BookIdentity identity, string format, string sourceUrl,
        IEnumerable<BookExternalLink> input, DateTimeOffset fetched)
    {
        if (!identity.IsValid || !MediaLinks.SafeUrl(sourceUrl) || fetched == default)
            return new([], []);
        var links = new List<BookOutletLink>();
        var excluded = new List<BookLinkReview>();
        string medium = Medium(format);
        foreach (var raw in input.Take(96))
        {
            if (!ValidRaw(raw)) continue;
            if (raw.IsDisabled)
            {
                excluded.Add(new(raw, "来源已停用此链接"));
                continue;
            }
            if (!MediaLinks.TryParse(raw.Url, out var uri))
            {
                excluded.Add(new(raw, "地址不符合安全外链规则"));
                continue;
            }
            var path = uri.AbsolutePath;
            var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
            if (raw.Type == "SOCIAL" || path is "" or "/" ||
                Match(path, @"/(search|searching|s|login|signin|account|redirect|out)(/|$)")
                || query.Any(q => Match(Uri.UnescapeDataString(q.Split('=')[0]),
                    @"^(q|query|search|keyword|keywords|redirect|redirect_url|url|target|returnUrl|next)$")))
            {
                excluded.Add(new(raw, "首页、搜索、社交或跳转地址不作为条目入口"));
                continue;
            }

            var route = Destination(raw, uri.IdnHost, path, query, medium == "NOVEL");
            if (route.MangaOnly && medium != "MANGA"
                || medium == "NOVEL" && Match(path, @"(?:^|[-_/])(manga|comics|comic|comicslist)(?:[-_/]|$)")
                || medium == "MANGA" && Match(path, @"(?:^|[-_/])(light-novel|novel)(?:[-_/]|$)"))
            {
                excluded.Add(new(raw, "目标页面明确的漫画／小说类型与当前条目冲突"));
                continue;
            }

            var kind = route.Classify(raw, path);
            var level = PublicationLevel(route.Level, path, out var volume);
            string? isbn = null;
            foreach (var segment in path.Split('/'))
                if (BookIsbn.Normalize(segment) is { } number) isbn = number;
            var proof = new BookOutletEvidence(identity, format, sourceUrl, raw, fetched);
            links.Add(new(route.Platform, raw.Url!, kind, level, raw.Language, route.Market, volume,
                isbn, route.Description, [proof]));
        }
        return new(Merge(links), excluded.ToArray());
    }

    // A recognized platform with an unrecognized route is still a source, never a purchase link.
    private readonly record struct Route(string Platform, bool Matches, BookOutletKind Kind = Reading,
        BookOutletLevel Level = Series, string? Market = null, bool MangaOnly = false, string? Purpose = null)
    {
        // Describe the site's original route, even when this particular reference
        // narrows it to a sample, print product or digital edition.
        public string Description => !Matches ? "资料来源" : Purpose ?? Kind switch
        {
            Official when Level == Series => "选卷与购买",
            Official => "出版物与购买",
            _ => "资料来源"
        };

        public BookOutletKind Classify(BookExternalLink link, string path)
        {
            if (!Matches) return Information;
            if (link.Type is "试读" or "試し読み" || link.Notes is "Sample" or "Preview" or "試し読み" or "试读")
                return BookOutletKind.Sample;
            if (Kind == Official)
            {
                if (link.Type is "纸质书" or "纸质购买") return Print;
                if (link.Type is "电子书" or "电子版") return Ebook;
            }
            return Match(path, @"(?:^|[-_/])(paperback|hardcover|tpb)(?:[-_/]|$)") ? Print : Kind;
        }
    }

    private static BookOutletLevel PublicationLevel(BookOutletLevel level, string path, out string? volume)
    {
        var number = Regex.Match(path, @"(?:^|[-_/])(?:vol(?:ume)?|book)[-_/](\d{1,4})(?:[-_/]|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
        volume = number.Success ? number.Groups[1].Value : null;
        if (Match(path, @"(?:^|[-_/])(omnibus|box-set|complete|collected)(?:[-_/]|$)")) return Collection;
        return volume is not null ? Volume : level;
    }

    private static Route Destination(BookExternalLink raw, string host, string path, string[] query, bool novel)
    {
        bool Is(string pattern) => Match(path, pattern);
        var level = path.StartsWith("/series/", StringComparison.Ordinal) ? Series : Publication;
        return host switch
        {
            // Digital bookstores
            "bookwalker.jp" or "global.bookwalker.jp" or "www.bookwalker.com.tw" or "bookwalker.com.tw" =>
                new("BOOK☆WALKER", Is(@"^/(de[0-9a-f-]{32,36}|series/[0-9]+(?:/list)?|book/[0-9]+)/?$"),
                    Ebook, level, Market: host switch
                    {
                        "bookwalker.jp" => "JP",
                        "global.bookwalker.jp" => null,
                        _ => "TW"
                    }),
            "ebookjapan.yahoo.co.jp" => new("ebookjapan", Is(@"^/books/[0-9]+(?:/[0-9a-z-]+)?/?$"), Ebook,
                path.Trim('/').Split('/').Length == 2 ? Series : Publication, "JP"),
            "play.google.com" => new("Google Play Books",
                path.StartsWith("/store/books/details", StringComparison.Ordinal)
                && query.Any(x => x.StartsWith("id=", StringComparison.Ordinal) && x.Length > 3), Ebook, Publication),

            // Reading services and chapter links
            "mangaplus.shueisha.co.jp" or "mangamillion.shueisha.co.jp" =>
                new(host.StartsWith("mangaplus", StringComparison.Ordinal) ? "MANGA Plus" : "MANGA MILLION",
                    Is(@"^/(titles|[a-z-]+/title|viewer)/[0-9]+/?$"), Reading,
                    path.Contains("/viewer/", StringComparison.Ordinal) ? Chapter : Series,
                    MangaOnly: host == "mangaplus.shueisha.co.jp"),
            "comic-walker.com" => new("Kadocomi", Is(@"^/(detail/KC_[A-Z0-9_]+|contents/detail/[A-Z0-9_]+)(/|$)"),
                Reading, path.Contains("/episodes/", StringComparison.Ordinal) ? Chapter : Series, MangaOnly: true),
            "manga.bilibili.com" => new("哔哩哔哩漫画", Is(@"^/detail/mc[0-9]+/?$"), MangaOnly: true),
            "ac.qq.com" => new("腾讯动漫", Is(@"^/Comic/comicInfo/id/[0-9]+/?$"), MangaOnly: true),
            "www.kuaikanmanhua.com" => new("快看漫画", Is(@"^/web/topic/[0-9]+/?$"), MangaOnly: true),
            "www.viz.com" when Is(@"^/(shonenjump|vizmanga)/chapters/[a-z0-9-]+/?$") =>
                new("VIZ", true, Purpose: "选卷与购买"),
            "www.viz.com" => new("VIZ", Is(@"^/[a-z0-9]+(?:-[a-z0-9]+)+/?$")
                && (raw.Notes == "Volumes" || raw.Type == "engtl"), Official),
            "j-novel.club" => new("J-Novel Club", Is(@"^/(s|series)/[a-z0-9-]+/?$")),
            "younganimal.com" or "manga-park.com" or "zebrack-comic.shueisha.co.jp" =>
                new(raw.Site, Is(@"^/(series|title)/[a-z0-9]+/?$"), MangaOnly: true),
            "shonenjumpplus.com" or "pocket.shonenmagazine.com" or "comic-days.com" =>
                new(raw.Site, Is(@"^/episode/[0-9]+/?$"), Reading, Chapter, MangaOnly: host == "shonenjumpplus.com"),
            "www.sunday-webry.com" or "sunday-webry.com" => new("Sunday Webry",
                path == "/detail.php" ? query.Any(x => Match(x, @"^title_id=[0-9]+$")) : Is(@"^/episode/[0-9]+/?$"),
                Reading, path == "/detail.php" ? Series : Chapter, MangaOnly: true),
            "www.shonenjump.com" => new("Shonen Jump", Is(@"^/j/rensai/[a-z0-9_-]+\.html$"), MangaOnly: true),
            "piccoma.com" when !novel => new("Piccoma", Is(@"^/web/product/[0-9]+/?$")),
            "www.lezhin.com" when !novel => new("Lezhin", Is(@"^/[a-z-]+/comic/[a-z0-9_-]+/?$")),
            "series.naver.com" => new("Naver Series", path == (novel ? "/novel/detail.series" : "/comic/detail.series")
                && query.Any(x => Match(x, @"^productNo=[0-9]+$"))),
            "page.kakao.com" when !novel => new("KakaoPage", Is(@"^/content/[0-9]+/?$")),
            "www.ono.live" or "www.mangas.io" when !novel => new(raw.Site, Is(@"^/(manga|lire)/[a-z0-9-]+/?$")),

            // Official publisher catalogs and product pages
            "yenpress.com" or "kodansha.us" or "sevenseasentertainment.com" =>
                new(host switch { "yenpress.com" => "Yen Press", "kodansha.us" => "Kodansha USA", _ => "Seven Seas" },
                    Is(@"^/(series|titles|books)/[a-z0-9-]+/?$"), Official, level),
            "www.kadokawa.co.jp" or "www.kadokawa.com.tw" => new(host.EndsWith(".tw", StringComparison.Ordinal)
                ? "台湾角川"
                : "KADOKAWA",
                Is(@"^/products?/[a-z0-9-]+/?$"), Official, Publication),
            "dengekibunko.jp" or "sneakerbunko.jp" or "mfbunkoj.jp" =>
                new(host switch { "dengekibunko.jp" => "电击文库", "sneakerbunko.jp" => "角川Sneaker文库", _ => "MF文库J" },
                    Is(@"^/(product|series)/[a-z0-9-]+/?$"), Official),
            "herobunko.com" => new("Hero文库", Is(@"^/category/books/[a-z0-9-]+/?$"), Official),
            "www.hakusensha.co.jp" => new("白泉社", Is(@"^/comicslist/[0-9]+/?$"), Official, Publication),
            "www.darkhorse.com" when !novel => new("Dark Horse", Is(@"^/books/[0-9-]+/[a-z0-9-]+/?$"),
                Official, Publication),
            "www.amazon.co.jp" or "www.amazon.com" or "www.amazon.co.uk" or "www.amazon.de" or "www.amazon.fr" =>
                new("Amazon", Is(@"/(dp|gp/product)/[A-Z0-9]{10}/?$"), Official, Publication,
                    host switch
                    {
                        "www.amazon.co.jp" => "JP",
                        "www.amazon.co.uk" => "GB",
                        "www.amazon.de" => "DE",
                        "www.amazon.fr" => "FR",
                        _ => "US"
                    },
                    Purpose: "商品页 · 格式未标注"),
            _ => new(raw.Site, false, Information, Unspecified)
        };
    }

    private static string Resource(BookOutletLink value, Uri uri) =>
        MediaLinks.ExternalResourceKey(uri, preserveFragment: true, preserveTag: true)
        + "|" + value.Kind + "|" + value.Level + "|" + value.Volume + "|" + value.Isbn;

    public static string Key(BookOutletLink value) =>
        Resource(value, new Uri(value.Url)) + "|" + LanguageName(value.Language);

    public static BookOutletLink[] Merge(IEnumerable<BookOutletLink> input)
    {
        // Only an unambiguous language can be inherited by an unlabelled copy.
        var known = new Dictionary<string, string?>(StringComparer.Ordinal);
        var links = new List<(string Key, BookOutletLink Link)>();
        foreach (var link in input)
        {
            if (!MediaLinks.TryParse(link.Url, out var uri)) continue;
            var key = Resource(link, uri);
            links.Add((key, link));
            if (!string.IsNullOrEmpty(link.Language) && !known.TryAdd(key, link.Language)
                && LanguageName(known[key]) != LanguageName(link.Language))
                known[key] = null;
            if (links.Count == 192) break;
        }
        var resolved = links.Select(x => (x.Key, Link: string.IsNullOrEmpty(x.Link.Language) &&
            known.GetValueOrDefault(x.Key) is { } lang
            ? x.Link with { Language = lang } : x.Link));
        return resolved.GroupBy(x => (x.Key, LanguageName(x.Link.Language)), x => x.Link)
            .Select(g => g.First() with { Sources = g.SelectMany(x => x.Sources).Distinct().Take(8).ToArray() })
            .OrderBy(x => x.Platform, StringComparer.CurrentCulture).ToArray();
    }

    public static string KindName(BookOutletLink value) => value.Kind switch
    {
        BookOutletKind.Reading => "阅读／连载",
        BookOutletKind.Sample => "试读",
        BookOutletKind.Ebook => "电子书",
        BookOutletKind.Print => "纸质书",
        BookOutletKind.Official => value.Purpose,
        _ => "资料来源"
    };

    public static string ScopeName(BookOutletLink link, BookSource current)
    {
        if (link.Level == BookOutletLevel.Series)
            return current.Identity.Level is BookEntityLevel.Volume or BookEntityLevel.Publication ? "前往本系列" : "系列入口";
        if (link.Level == BookOutletLevel.Collection) return "合订本／套装 · 请核对版本";
        if (link.Volume is { } volume)
            return "平台第 " + volume + " 卷" + (current.Volume is { } selected && selected != volume
                ? " · 与当前卷不同"
                : " · 版本以平台为准");
        if (link.Isbn is { } isbn)
            return current.Isbns.Contains(isbn, StringComparer.Ordinal) ? "对应 ISBN " + isbn
                       : (current.Isbns.Length > 0 ? "其他出版物 · ISBN " : "出版物 · ISBN ") + isbn;
        return link.Level switch
        {
            BookOutletLevel.Chapter => "平台章节页",
            BookOutletLevel.Publication => "出版物入口 · 请核对卷册与版本",
            _ => "作品入口 · 层级未标注"
        };
    }

    public static string LanguageName(string? language) => language switch
    {
        "Japanese" or "ja" or "jpn" => "日语",
        "English" or "en" or "eng" => "英语",
        "Chinese" or "zh" or "chi" or "zho" => "中文",
        "Korean" or "ko" => "韩语",
        "French" or "fr" => "法语",
        "German" or "de" => "德语",
        "Spanish" or "es" => "西班牙语",
        "Thai" or "th" => "泰语",
        "Indonesian" or "id" => "印尼语",
        null or "" => "语言未标注",
        _ => language
    };
}
