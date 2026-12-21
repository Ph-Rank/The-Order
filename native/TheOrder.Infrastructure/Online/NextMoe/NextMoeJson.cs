using System.Text.RegularExpressions;
using TheOrder.Domain;
using static TheOrder.Infrastructure.Online.CatalogJson;

namespace TheOrder.Infrastructure.Online;

internal static class NextMoeJson
{
    internal static string? KunGalGalgameId(JsonElement work)
    {
        var claim = Field(work, "claim");
        var id = Text(claim, "site_work_id");
        return Text(work, "object") == "work" && Text(work, "medium") == "galgame" &&
            Text(claim, "site") == "kungal" && Text(claim, "state") is "live" or "draft" && CatalogIds.IsNextMoe(id)
                ? id
                : null;
    }

    internal static string Localized(JsonElement value)
    {
        var names = Field(value, "localized");
        var simplified = Text(Field(names, "zh-Hans"), "value");
        var traditional = Text(Field(names, "zh-Hant"), "value");
        var fallback = Text(value, "display_name");
        if (simplified.Length > 0) return simplified;
        return traditional.Length > 0 ? traditional : fallback;
    }

    internal static string? Image(JsonElement value)
    {
        var raw = Text(value, "url");
        return Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.UserInfo.Length == 0
            ? uri.AbsoluteUri
            : null;
    }

    internal static string? ReferenceUrl(string source, string id)
    {
        if (source == "vndb" && Regex.IsMatch(id, "^[vr][0-9]+$")) return "https://vndb.org/" + id;
        if (source == "dlsite" && Regex.IsMatch(id, "^(?:RJ|VJ|BJ)[0-9]{6,12}$"))
            return "https://www.dlsite.com/home/work/=/product_id/" + id + ".html";
        if (!CatalogIds.IsNextMoe(id)) return null;
        return source switch
        {
            "bangumi" => "https://bgm.tv/subject/" + id,
            "steam" => "https://store.steampowered.com/app/" + id + "/",
            "erogamescape" => "https://erogamescape.dyndns.org/~ap2/ero/toukei_kaiseki/game.php?game=" + id,
            "howlongtobeat" => "https://howlongtobeat.com/game/" + id,
            _ => null
        };
    }

    internal static ImmutableArray<CatalogLocalizedText> Names(JsonElement row)
    {
        var result = new List<CatalogLocalizedText>();
        var localized = Field(row, "localized");
        if (localized.ValueKind == JsonValueKind.Object)
            foreach (var p in localized.EnumerateObject().Take(32))
                if (Text(p.Value, "value") is { Length: > 0 and <= 2000 } name)
                    result.Add(new(p.Name, name,
                        IsMachine: Field(p.Value, "is_machine").ValueKind == JsonValueKind.True));
        foreach (var title in Rows(row, "titles").Take(128).Where(t => Text(t, "title_kind") == "official"))
            if (Text(title, "title") is { Length: > 0 and <= 2000 } name)
                result.Add(new(Text(title, "lang"), name,
                    IsMachine: Field(title, "is_machine").ValueKind == JsonValueKind.True));
        // Work summaries use olang; entities use lang. Keep the actual original
        // separately from translated names and never manufacture a kanji reading.
        if (Text(row, "display_name") is { Length: > 0 and <= 2000 } original)
            result.Add(new(Text(row, "lang") is { Length: > 0 } lang
                ? lang
                : Text(row, "olang"), original, "original"));
        if (Text(row, "latin") is { Length: > 0 and <= 2000 } latin)
            result.Add(new("en", latin, "romanization"));
        return result.DistinctBy(n => (n.Language, n.Value, n.Source)).Take(128).ToImmutableArray();
    }

    internal static JsonElement PreferredIntro(IEnumerable<JsonElement> source) =>
        source.Where(i => Text(i, "value").Length > 0)
        .OrderBy(i => CatalogLanguage.Normalize(Text(i, "lang")) switch
        {
            "zh-Hans" => 0,
            "zh-Hant" => 1,
            "ja" => 2,
            "en" => 3,
            _ => 10
        })
        .ThenBy(i => Field(i, "is_machine").ValueKind == JsonValueKind.True ? 1 : 0)
        .ThenBy(i => Text(i, "source") is "kungal" or "curated" ? 0 : 1).FirstOrDefault();

    internal static ImmutableArray<CatalogLocalizedText> Introductions(JsonElement row) => Rows(row, "intros").Take(64)
        .Where(i => Text(i, "value").Length is > 0 and <= 500000)
        .Select(i => new CatalogLocalizedText(Text(i, "lang"), Text(i, "value"), Text(i, "source"),
            Field(i, "is_machine").ValueKind == JsonValueKind.True)).ToImmutableArray();

    internal static CatalogEntityRef Ref(JsonElement row, CatalogEntityKind kind, string? subtitle = null,
        string? image = null) => new CatalogEntityRef(kind, Text(row, "id"), Localized(row), subtitle,
            image)
        { Names = Names(row) };
}
