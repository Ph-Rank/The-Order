using System.Text.RegularExpressions;
using TheOrder.Domain;
using static TheOrder.Infrastructure.Online.NextMoeJson;
using static TheOrder.Infrastructure.Online.CatalogJson;

namespace TheOrder.Infrastructure.Online;

// One catalog response supplies a portable Galgame snapshot and richer display
// data. Only the former is written into the library.
public static partial class NextMoeMetadata
{
    private static ImmutableArray<string> Unique(IEnumerable<string> source) =>
        [.. source.Where(s => s.Length > 0).Distinct(StringComparer.Ordinal)];

    private static double? Number(JsonElement value) => value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var number) && double.IsFinite(number)
        ? number
        : null;

    private static long? Integer(JsonElement value, long maximum = 9007199254740991)
    {
        var n = Number(value);
        return n is >= 0 && n <= maximum && Math.Floor(n.Value) == n ? (long)n.Value : null;
    }

    private static int? Dimension(JsonElement value)
    {
        var n = Integer(value, 65535);
        return n > 0 ? (int)n : null;
    }

    private static readonly HashSet<string> ReferenceHosts =
    [
        "vndb.org", "bgm.tv", "bangumi.tv", "chii.in", "store.steampowered.com", "erogamescape.dyndns.org",
        "howlongtobeat.com", "www.dlsite.com", "www.kungal.com"
    ];

    private static bool VisibleTag(JsonElement tag) => Text(tag, "tier") != "hidden" &&
        Text(tag, "spoiler") is "" or "none";

    internal static (string? Url, ImmutableArray<WorkCover>? Covers) MapCovers(JsonElement work, bool includeExplicit)
    {
        string? Allowed(JsonElement cover) => !includeExplicit && Text(cover, "sexual") == "explicit"
            ? null
            : Image(cover);
        // Unclassified gallery rows can be discs, soundtracks, back scans or books.
        // Only the declared primary image is an automatic catalog fallback.
        var coverUrl = Allowed(Field(work, "cover"));
        ImmutableArray<WorkCover>? covers = null;
        var coverRows = Field(work, "covers");
        if (coverRows.ValueKind != JsonValueKind.Undefined)
        {
            if (coverRows.ValueKind != JsonValueKind.Array || coverRows.GetArrayLength() > 500)
                throw new OnlineException(OnlineFailure.InvalidResponse);
            var seenIds = new HashSet<string>();
            var seenUrls = new HashSet<string>();
            var builder = ImmutableArray.CreateBuilder<WorkCover>();
            foreach (var c in coverRows.EnumerateArray())
            {
                var cid = Text(c, "id");
                var url = Allowed(c);
                var sexual = Text(c, "sexual");
                if (!CatalogIds.IsNextMoe(cid) || Field(c, "id").GetString() != cid || url is null ||
                    url.Length > 8192 || seenIds.Contains(cid) || seenUrls.Contains(url))
                    continue;
                seenIds.Add(cid);
                seenUrls.Add(url);
                builder.Add(new(cid, url, Dimension(Field(c, "width")), Dimension(Field(c, "height")),
                    Integer(Field(c, "vote_count")), sexual is "safe" or "suggestive" or "explicit"
                    ? sexual
                    : null));
            }
            covers = builder.ToImmutable();
        }
        return (CoverQuality.Select(covers ?? [], coverUrl, includeExplicit), covers);
    }

    public static WorkMetadata Map(JsonElement work, bool includeExplicit, DateTimeOffset now)
    {
        var id = Text(work, "id");
        // WorkMetadata is the local Galgame model, not a generic ACGN work.
        // Older catalog snapshots omitted medium; preserve that compatibility,
        // but never erase an explicit non-game (or malformed) discriminator.
        if (Text(work, "object") != "work" || !CatalogIds.IsNextMoe(id)
            || Field(work, "medium").ValueKind != JsonValueKind.Undefined && Text(work, "medium") != "galgame")
            throw new OnlineException(OnlineFailure.InvalidResponse);
        var title = Localized(work);
        if (title.Length == 0) title = "作品 " + id;
        var original = Text(work, "display_name");
        if (original.Length == 0) original = title;
        var (aliases, evidence) = Titles(work, title, original);
        var (coverUrl, covers) = MapCovers(work, includeExplicit);
        var references = References(work);
        var ratings = Ratings(work);
        var intro = PreferredIntro(Rows(work, "intros"));
        var presentation = Presentation(work, includeExplicit, Text(intro, "source"));
        var date = Text(work, "release_date");
        return new(
            Id: id, Title: title, OriginalTitle: original,
            Aliases: aliases, TitleEvidence: evidence,
            CoverUrl: coverUrl, Covers: covers, BannerUrl: Image(Field(work, "banner")),
            Description: Text(intro, "value"),
            ReleaseDate: DatePattern().IsMatch(date) ? date : null,
            ReleaseDatePrecision: NullText(work, "release_date_precision"),
            Developers: Unique(Rows(work, "companies")
                .Where(c => Text(c, "attribution_role") == "developer").Select(Localized)),
            Tags: Unique(Rows(work, "tags").Where(VisibleTag).Select(Localized)),
            Ratings: ratings,
            Characters: [.. presentation.Characters.Where(c => c.Spoiler is "" or "none")
                .Select(c => new WorkCharacter(c.Entity.Id, c.Entity.Name, c.OriginalName,
                    c.Entity.ImageUrl, c.Role, [.. c.Voices.Select(v => v.Name)]))],
            References: references,
            WebUrl: "https://www.kungal.com/galgame/" + id,
            ContentRating: NullText(work, "content_rating"),
            FetchedAt: now.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'"))
        {
            Presentation = presentation,
            CatalogIdentity = WorkIdentity(work)
        };
    }

    private static (ImmutableArray<string> Aliases, ImmutableArray<TitleEvidence> Evidence) Titles(
        JsonElement work, string title, string original)
    {
        var aliases = ImmutableArray.CreateBuilder<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var evidence = new Dictionary<(string Text, string Kind), TitleEvidence>();
        void Add(string name, string kind, bool machine, string? language)
        {
            // An alias may be too long for recognition evidence and still be
            // a valid display name. Keep the two limits independent.
            if (name.Length == 0) return;
            if (name != title && name != original && seen.Add(name)) aliases.Add(name);
            if (name.Length >= 500) return;
            var key = (name, kind);
            if (evidence.TryGetValue(key, out var old))
                evidence[key] = old with
                {
                    IsMachine = old.IsMachine || machine,
                    Language = old.Language == language ? language : null
                };
            else if (evidence.Count < 499) evidence.Add(key, new(name, kind, machine, language));
        }
        Add(Text(work, "latin"), "latin", false, null);
        foreach (var row in Rows(work, "titles"))
        {
            var kind = Text(row, "title_kind");
            if (kind is not ("official" or "alias" or "abbreviation")) kind = "unknown";
            var language = Text(row, "lang");
            string? lang = language.Length is > 0 and <= 32 ? language : null;
            bool machine = Field(row, "is_machine").ValueKind != JsonValueKind.False;
            Add(Text(row, "title"), kind, machine, lang);
            Add(Text(row, "latin"), kind, machine, lang);
        }
        return (aliases.ToImmutable(), [.. evidence.Values]);
    }

    private static ImmutableArray<WorkReference> References(JsonElement work)
    {
        var references = ImmutableArray.CreateBuilder<WorkReference>();
        var knownLinks = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in Rows(work, "refs"))
        {
            var source = Text(row, "source");
            if (source.Length == 0) continue;
            var externalId = Text(row, "external_id");
            if (externalId.Length == 0) continue;
            var url = ReferenceUrl(source, externalId);
            references.Add(new(source, externalId, url));
            if (url is not null) knownLinks.Add(url);
        }
        foreach (var link in Rows(work, "links"))
            if (Text(link, "source") is { Length: > 0 } source &&
                Uri.TryCreate(Text(link, "url"), UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
                uri.UserInfo.Length == 0 && uri.IsDefaultPort && ReferenceHosts.Contains(uri.Host) &&
                knownLinks.Add(uri.AbsoluteUri))
                references.Add(new(source, uri.AbsoluteUri, uri.AbsoluteUri));
        return references.ToImmutable();
    }

    private static ImmutableArray<SourceRating> Ratings(JsonElement work)
    {
        // NextMoe delivers VNDB scores out of 10. The direct VNDB endpoint uses 100.
        var ratings = ImmutableArray.CreateBuilder<SourceRating>();
        foreach (var r in Rows(work, "ratings").OrderBy(r => Text(r, "source") == "nextmoe" ? 0 : 1))
        {
            var source = Text(r, "source");
            double scale = source switch
            {
                "nextmoe" or "vndb" or "bangumi" => 10,
                "erogamescape" or "howlongtobeat" => 100,
                "dlsite" => 5,
                _ => 0
            };
            var score = Number(Field(r, "score"));
            if (scale > 0 && score >= 0 && score <= scale)
                ratings.Add(new(source, score.Value, scale, Integer(Field(r, "vote_count"))));
        }
        return ratings.ToImmutable();
    }

    private static CatalogWorkIdentity WorkIdentity(JsonElement work) => new(
        Unique(Rows(work, "companies").Take(64)
            .Where(c => Text(c, "attribution_role") is "developer" or "publisher")
            .SelectMany(c => new[] { Localized(c), Text(c, "display_name") }).Where(n => n.Length <= 100))
            .Take(32).ToImmutableArray(),
        Unique(Rows(work, "links").Take(64).Where(l => Text(l, "source") == "official_site")
            .Select(l => Text(l, "url"))
            .Where(u => u.Length <= 2048 && Uri.TryCreate(u, UriKind.Absolute, out var uri) &&
                uri.Scheme == "https" && uri.UserInfo.Length == 0 && uri.IsDefaultPort))
            .Take(32).ToImmutableArray());

    private static string? NullText(JsonElement value, string field) => Text(value, field) is { Length: > 0 } text
        ? text
        : null;

    [GeneratedRegex("^[0-9]{4}-[0-9]{2}-[0-9]{2}$")]
    private static partial Regex DatePattern();

    private static ImmutableArray<CatalogEntityRef> Entities(JsonElement root, string block, CatalogEntityKind kind) =>
        [.. Rows(root, block).Take(500).Where(r => CatalogIds.IsNextMoe(Text(r, "id")))
            .Select(r => block == "companies" ? Ref(r, kind) with
        {
            Relation = Text(r, "attribution_role")
        } : Ref(r, kind)).DistinctBy(r => r.Id)];

    private static ImmutableArray<CatalogCharacter> Characters(JsonElement work, bool explicitContent)
    {
        var groups = CatalogRosterDto.Groups(work);
        return [.. groups.Select(g =>
        {
            var best = g.OrderByDescending(c => Image(Field(c, "image")) is not null ? 4 : 0)
                .ThenByDescending(c => Text(c, "roster_role") is "main" or "secondary" or "appears" ? 2 : 0)
                .ThenByDescending(c => Text(c, "identity").Length > 0 ? 1 : 0).First();
            var spoiler = g.Select(c => Text(c, "spoiler")).OrderByDescending(s => s switch
            {
                "major" => 2,
                "minor" => 1,
                _ => 0
            }).First();
            var image = Field(best, "image");
            var portrait = explicitContent || Text(image, "sexual") != "explicit" ? Image(image) : null;
            var voices = CatalogRosterDto.Voices(g.OrderByDescending(c => c.Equals(best)).SelectMany(c => Rows(c, "voices")))
                .Select(v => Ref(v, CatalogEntityKind.CreditName));
            return new CatalogCharacter(Ref(best, CatalogEntityKind.Character, image: portrait),
                Text(best, "display_name"), Text(best, "roster_role"), spoiler, [.. voices]);
        })];
    }

    private static CatalogPresentation Presentation(JsonElement work, bool explicitContent, string introSource)
    {
        var art = new List<CatalogArt>();
        void Art(JsonElement image, string kind, string? caption = null)
        {
            if (Image(image) is { } url && Text(image, "sexual") != "explicit" &&
                Field(image, "width").ValueKind == JsonValueKind.Number &&
                Field(image, "height").ValueKind == JsonValueKind.Number &&
                Field(image, "width").TryGetInt32(out var w) && Field(image, "height").TryGetInt32(out var h) &&
                w is >= 640 and <= 65535 && h is >= 180 and <= 65535 && w / (double)h >= 1.35)
                art.Add(new(url, w, h, kind, caption));
        }
        Art(Field(work, "banner"), "banner");
        foreach (var s in Rows(work, "screenshots").Take(200)) Art(s, "screenshot", Text(s, "caption"));
        foreach (var c in Rows(work, "covers").Take(200)) Art(c, "cover");
        var credits = Rows(work, "credits").Take(64)
            .Select(g => new CatalogCredit(Text(g, "role_name") is { Length: > 0 } n
            ? n
            : Text(g, "role_key"), [.. Rows(g, "credits").Take(500).Where(p => CatalogIds.IsNextMoe(Text(p, "id")))
                .DistinctBy(p => Text(p, "id")).Select(p => Ref(p, CatalogEntityKind.CreditName))])
            {
                RoleKey = Text(g, "role_key")
            }).Where(g => !g.People.IsEmpty).ToImmutableArray();
        var tags = Rows(work, "tags").Take(200).Where(t => VisibleTag(t) && CatalogIds.IsNextMoe(Text(t, "id")))
            .Select(t => Ref(t, CatalogEntityKind.Tag)).DistinctBy(t => t.Id).ToImmutableArray();
        var related = Rows(work, "relations").Take(64).Select(r => (Row: Field(r, "work"),
            Relation: Text(r, "phrase"), Type: Text(r, "relation_type")))
            .Where(r => CatalogIds.IsNextMoe(Text(r.Row, "id")) && KunGalGalgameId(r.Row) is not null)
            .Select(r => Ref(r.Row, CatalogEntityKind.Work, r.Relation, Image(Field(r.Row, "cover"))) with
            {
                Relation = r.Type,
                KunGalGalgameId = KunGalGalgameId(r.Row)
            })
            .GroupBy(r => r.Id).Select(group =>
            {
                var first = group.First();
                var evidence = group.Select(r => new CatalogRelationEvidence(r.Relation ?? "", r.Subtitle ?? ""))
                    .Distinct().ToImmutableArray();
                return evidence.Length > 1 ? first with { RelationEvidence = evidence } : first;
            }).ToImmutableArray();
        return new CatalogPresentation(introSource, [.. art.DistinctBy(a => a.Url).Take(64)],
            Entities(work, "companies", CatalogEntityKind.Company), Entities(work, "engines", CatalogEntityKind.Engine),
            Entities(work, "series", CatalogEntityKind.Series), tags, Characters(work, explicitContent),
            credits, related)
        {
            LanguageSchema = CatalogLanguage.DisplaySchema,
            RelatedSchema = CatalogRelatedWorks.Schema,
            Names = Names(work),
            Introductions = Introductions(work)
        };
    }
}
