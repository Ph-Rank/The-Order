using System.Text;

namespace TheOrder.Infrastructure.Recognition;

public sealed record TitleComparison(double Score, bool Exact, string? Conflict, string Version, bool Distinctive);

// Pure compatibility algorithm. No filesystem, network, repository, or UI access.
public static partial class TitleMatching
{
    public const string AlgorithmVersion = "recognition-v2-release-aware-9";

    internal static bool IdentitySource(string source) => source is "folder" or "custom-name" or
        "product-name" or "file-description" or "manual-title" or "config-title" or "readme-title";

    // A ranking compares the same local, catalog and release titles many times. Own the
    // parsed text only for that call; never keep local evidence on a shared service.
    internal sealed class Batch(CancellationToken cancellation)
    {
        private readonly Dictionary<string, Parsed> parsed = new(StringComparer.Ordinal);

        private Parsed Read(string title)
        {
            if (!parsed.TryGetValue(title, out var result)) parsed.Add(title, result = Parse(title));
            return result;
        }

        public string BaseKey(string title) => Read(title).BaseKey;
        public ImmutableHashSet<string> Identity(string title) => Read(title).Identity;

        public bool Exact(string left, string right, bool requireDistinctive = true)
        {
            cancellation.ThrowIfCancellationRequested();
            var a = Read(left);
            var b = Read(right);
            return a.MatchKey is not null && a.MatchKey == b.MatchKey &&
                (!requireDistinctive || (a.Distinctive && b.Distinctive));
        }

        // Both evidence scoring and edition checks compare the same pairs. Bound
        // retention to one dense candidate (40 observations x 200 names).
        private readonly Dictionary<(string, string), TitleComparison> comparisons = [];

        public TitleComparison Compare(string left, string right)
        {
            cancellation.ThrowIfCancellationRequested();
            var key = (left, right);
            if (comparisons.TryGetValue(key, out var result)) return result;
            if (comparisons.Count >= 40 * 200) comparisons.Clear();
            return comparisons[key] = TitleMatching.Compare(Read(left), Read(right));
        }
    }

    public static TitleComparison Compare(string local, string candidate) => Compare(Parse(local), Parse(candidate));

    private static TitleComparison Compare(Parsed left, Parsed right)
    {
        if (left.MatchKey is not { } a || right.MatchKey is not { } b)
            return new(0, false, "目录或引擎名称，缺少作品标识", "unspecified", false);

        bool distinctive = left.Distinctive && right.Distinctive;
        if (a == b) return new(1, true, null, "same", distinctive);

        var (version, conflict, ceiling) = CompareVersions(left, right);
        var first = a.EnumerateRunes().ToArray();
        var second = b.EnumerateRunes().ToArray();
        double score = .6 * Dice(first, second) + .4 * EditSimilarity(first, second);
        if (left.BaseKey.Length > 0 && left.BaseKey == right.BaseKey)
            score = Math.Max(score, version == "same" ? .96 : .88);

        // A short English title inside a longer word is weak evidence.
        var (shorter, longer, shortTitle, longTitle) = a.Length <= b.Length
            ? (a, b, left.Normalized, right.Normalized)
            : (b, a, right.Normalized, left.Normalized);
        if (Rx("^[a-z]+$", true).IsMatch(shortTitle) && longer.Contains(shorter, StringComparison.Ordinal)
            && !longTitle.Split(' ').Contains(shorter))
            ceiling = Math.Min(ceiling, shorter.Length <= 4 ? .3 : .6);
        if (!distinctive) ceiling = Math.Min(ceiling, .45);

        double rounded = Math.Floor(Math.Clamp(score, 0, ceiling) * 1000 + .5) / 1000;
        return new(rounded, false, conflict, version, distinctive);
    }

    // Stronger evidence takes precedence over weaker caps. A matching base
    // title cannot erase a different episode number or incompatible edition.
    private static (string Version, string? Conflict, double Ceiling) CompareVersions(Parsed left, Parsed right)
    {
        if (left.Expansions.Contains("new-episode") && right.HasChapter ||
            right.Expansions.Contains("new-episode") && left.HasChapter)
            return ("conflict", "新章与编号章节不同", .25);

        bool sameNumbers = left.Numbers.SequenceEqual(right.Numbers);
        if (!sameNumbers && left.Numbers.Length > 0 && right.Numbers.Length > 0)
            return ("conflict", "作品或篇章编号不同", .25);
        bool sameVersion = left.Editions.SetEquals(right.Editions) && left.Expansions.SetEquals(right.Expansions);
        if (!sameVersion && (Incompatible(left.Editions, right.Editions)
            || Incompatible(left.Expansions, right.Expansions)))
            return ("conflict", "版本或追加篇标识不同", .35);
        if (!sameNumbers) return ("unspecified", "作品编号未完整对应", .65);
        return sameVersion ? ("same", null, .96) : ("unspecified", null, .88);
    }

    private static bool Incompatible(HashSet<string> left, HashSet<string> right)
    {
        if (left.Count == 0 || right.Count == 0) return false;
        if (!left.Overlaps(right)) return true;

        // Two names may share an unrelated marker, for example "HD", while
        // disagreeing on the edition or the age restriction.
        return Disagree(tag => tag is "remake" or "remastered" or "reboot")
            || Disagree(tag => tag is "sana" or "reflection-blue")
            || Disagree(tag => tag is "r18" or "all-ages")
            || Disagree(tag => tag.StartsWith("resolution:", StringComparison.Ordinal))
            || Disagree(tag => tag.StartsWith("anniversary:", StringComparison.Ordinal))
            || Disagree(tag => tag.StartsWith("version:", StringComparison.Ordinal));

        bool Disagree(Func<string, bool> family) =>
            left.Any(family) && right.Any(family) && !left.Any(tag => family(tag) && right.Contains(tag));
    }

    private static double Dice(Rune[] left, Rune[] right)
    {
        if (left.Length < 2 || right.Length < 2) return 0;
        Dictionary<(Rune, Rune), int> pairs = [];
        for (int i = 1; i < left.Length; i++)
        {
            var key = (left[i - 1], left[i]);
            pairs[key] = pairs.GetValueOrDefault(key) + 1;
        }
        int common = 0;
        for (int i = 1; i < right.Length; i++)
        {
            var key = (right[i - 1], right[i]);
            if (pairs.GetValueOrDefault(key) > 0)
            {
                common++;
                pairs[key]--;
            }
        }
        return 2d * common / (left.Length + right.Length - 2);
    }

    private static double EditSimilarity(Rune[] left, Rune[] right)
    {
        if (left.Length == 0 || right.Length == 0) return 0;
        var row = new int[right.Length + 1];
        for (int j = 1; j < row.Length; j++) row[j] = j;
        for (int i = 1; i <= left.Length; i++)
        {
            int diagonal = row[0];
            row[0] = i;
            for (int j = 1; j < row.Length; j++)
            {
                int above = row[j];
                int replace = diagonal + (left[i - 1] == right[j - 1] ? 0 : 1);
                row[j] = Math.Min(replace, 1 + Math.Min(row[j - 1], above));
                diagonal = above;
            }
        }
        return 1 - (double)row[^1] / Math.Max(left.Length, right.Length);
    }
}
