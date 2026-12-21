using System.Text;
using System.Text.RegularExpressions;

namespace TheOrder.Application.Playground;

internal static class PlaygroundText
{
    internal static readonly Regex Space = new(@"\s+", RegexOptions.CultureInvariant);
    private static readonly Regex Terms = new(@"[a-z0-9]+|[\p{IsCJKUnifiedIdeographs}\p{IsHiragana}\p{IsKatakana}]{1,}",
        RegexOptions.CultureInvariant);
    internal static readonly Regex PrivatePath = new(@"(?i)(?:[a-z]:[\\/]|\\\\)[^\r\n，。；;\s]{1,500}",
        RegexOptions.CultureInvariant);
    internal static readonly Regex CitationMarker = new(@"\[\[([A-Za-z0-9_-]{1,160})\]\]",
        RegexOptions.CultureInvariant);

    private static readonly (string From, string To)[] Equivalents =
    [
        ("シナリオ", "剧情"), ("情节", "剧情"), ("故事", "剧情"), ("story", "剧情"), ("plot", "剧情"),
        ("キャラクター", "角色"), ("人物", "角色"), ("character", "角色"), ("好感", "喜欢"), ("喜爱", "喜欢"),
        ("好き", "喜欢"), ("like", "喜欢"), ("サウンド", "音乐"), ("音樂", "音乐"), ("music", "音乐"), ("recommend", "推荐")
    ];

    internal static string Normalize(string text)
    {
        var n = Space.Replace(text.Normalize(NormalizationForm.FormKC).ToLowerInvariant(), " ").Trim();
        foreach (var (a, b) in Equivalents) n = n.Replace(a, b, StringComparison.Ordinal);
        return n;
    }

    private static IEnumerable<string> Tokens(string text)
    {
        foreach (Match match in Terms.Matches(text))
        {
            var value = match.Value;
            yield return value;
            if (value.Any(c => c > 127) && value.Length > 2)
                for (int i = 0; i < value.Length - 1; i++) yield return value.Substring(i, 2);
        }
    }

    internal static Func<string, double> ScoreFor(IEnumerable<string> queries)
    {
        var variants = queries.Distinct(StringComparer.Ordinal)
            .Select(q => string.IsNullOrWhiteSpace(q) ? null : Normalize(q))
            .Select(q => (Needle: q, Terms: q is null
                ? []
                : Tokens(q).Distinct(StringComparer.Ordinal).Take(40).ToArray()))
            .ToArray();
        return text =>
        {
            string? normalized = null;
            double best = 0;
            foreach (var (needle, terms) in variants)
            {
                if (needle is null)
                {
                    best = Math.Max(best, 1);
                    continue;
                }
                normalized ??= Normalize(text);
                double score = normalized.Contains(needle, StringComparison.Ordinal) ? 12 : 0;
                foreach (var term in terms)
                    if (normalized.Contains(term, StringComparison.Ordinal)) score += term.Length > 1 ? 2 : .2;
                best = Math.Max(best, score);
            }
            return best;
        };
    }

    internal static string Bounded(string value, int max = 1200) => value.Length <= max
        ? value
        : MediaFields.Prefix(value, max) + "…";

    internal static string Redacted(string value, int max = 1600) =>
        Bounded(PrivatePath.Replace(value, "[本地路径已省略]"), max);

    internal static string Hash(string value) => Hash(Encoding.UTF8.GetBytes(value));
    internal static string Hash(byte[] bytes) => "sha256:" + Sha256Hex.Bytes(bytes);

    internal static bool PrivateOpinion(string text) => new[]
    {
        "密码",
        "密钥",
        "api key",
        "身份证",
        "银行卡",
        "住址",
        "手机号",
        "宗教",
        "种族",
        "病历",
        "诊断",
        "password",
        "sk-",
        "c:\\",
        "d:\\"
    }
        .Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));
}
