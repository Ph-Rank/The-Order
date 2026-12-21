using System.Collections.Immutable;
namespace TheOrder.Infrastructure.Online;

public static class BangumiBookFactsMapping
{
    private static readonly HashSet<string> LinkFields = new(StringComparer.Ordinal)
    {
        "官方网站",
        "官网",
        "官方站点",
        "连载地址",
        "连载网站",
        "阅读地址",
        "试读",
        "試し読み",
        "电子版",
        "电子书",
        "纸质书",
        "纸质购买",
        "购买链接",
        "出版社",
        "出版方"
    };
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "作者",
        "原作",
        "作画",
        "插图",
        "插画",
        "出版社",
        "连载杂志",
        "连载刊物",
        "文库",
        "书系",
        "丛书",
        "ISBN",
        "ISBN-13",
        "ISBN-10",
        "册数",
        "话数",
        "卷数",
        "卷",
        "卷次",
        "发售日",
        "出版日期",
        "开始",
        "结束",
        "连载开始",
        "连载结束",
        "版本",
        "页数",
        "单行本",
        "新装版",
        "文库版"
    };

    public static BangumiBookFacts Map(JsonElement root)
    {
        var facts = new List<BookFactValue>();
        var isbnValues = new List<string>();
        var external = new List<BookExternalLink>();
        if (root.TryGetProperty("infobox", out var box) && box.ValueKind == JsonValueKind.Array)
            foreach (var field in box.EnumerateArray().Take(256))
            {
                if (facts.Count >= 64) break;
                if (field.ValueKind != JsonValueKind.Object)
                    throw new BangumiRelationsException(MetadataFailure.InvalidResponse, "Bangumi 书籍字段格式不一致。");
                if (!field.TryGetProperty("key", out var name) || name.ValueKind != JsonValueKind.String ||
                    name.GetString() is not { } key || !(Allowed.Contains(key) || LinkFields.Contains(key))
                    || !field.TryGetProperty("value", out var value))
                    continue;
                var values = new List<string>();
                foreach (var (entry, text) in BangumiInfobox.Values(value, includeArrayStrings: true))
                {
                    var label = entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("k", out var k) &&
                        k.ValueKind == JsonValueKind.String
                        ? k.GetString() : null;
                    Add(string.IsNullOrWhiteSpace(label) ? text : label + " · " + text, text);
                }
                if (values.Count > 0) facts.Add(new(key, values.Distinct().ToImmutableArray()));
                void Add(string text, string identifierValue)
                {
                    if (!MediaFields.Text(text, 2000, false)) return;
                    values.Add(text.Trim());
                    var address = identifierValue.Trim();
                    if (LinkFields.Contains(key) && MediaLinks.SafeUrl(address) && external.Count < 96)
                        external.Add(new(0, key, address, key));
                    // Keep the label for display, but parse identity from its original value.
                    if (key is "ISBN" or "ISBN-13" or "ISBN-10" && BookIsbn.Normalize(identifierValue) is { } isbn)
                        isbnValues.Add(isbn);
                }
            }
        ImmutableArray<string> Read(params string[] names) => facts.Where(x => names
            .Contains(x.Name, StringComparer.Ordinal)).SelectMany(x => x.Values).Distinct().Take(64).ToImmutableArray();
        int? Count(string key) => root.TryGetProperty(key, out var n) && n.ValueKind == JsonValueKind.Number &&
            n.TryGetInt32(out var count) && count is >= 0 and <= 1000000
            ? count
            : null;
        bool? series = root.TryGetProperty("series", out var flag) &&
            flag.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? flag.GetBoolean()
            : null;
        var isbns = isbnValues.Distinct().Take(64).ToImmutableArray();
        return new(series, Count("volumes"), Count("eps"), isbns, Read("作者", "原作"), Read("插图", "插画", "作画"),
            Read("出版社"), Read("连载杂志", "连载刊物"), Read("文库", "书系", "丛书"), Read("卷", "卷次").FirstOrDefault())
        {
            RawFacts = facts.ToImmutableArray(),
            ExternalLinks = external.Distinct().ToImmutableArray(),
            HasExternalLinkMetadata = true
        };
    }
}
