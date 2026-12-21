using System.Globalization;

namespace TheOrder.Infrastructure.Recognition;

public static partial class TitleMatching
{
    private const string TsukihimeRemakeSubtitle = " a piece of blue glass moon";
    internal const string TsukihimeRemakeTitle = "Tsukihime -A piece of blue glass moon-";

    private static readonly (string Key, string Pattern)[] Editions =
    [
        ("remake", @"\bremake(?:\s+for\s+(?:fhd|qhd|hd))?(?:\s+edition)?\b"),
        ("remastered", @"\bremaster(?:ed)?(?:\s+edition)?\b"),
        ("reboot", @"\bre\s*boot(?:\s+edition)?\b"),
        ("reflection-blue", @"\breflection\s*blue(?:\s+edition)?\b"),
        ("sana", @"\bsana(?:\s+edition)?\b"),
        .. new[] { "qhd", "fhd", "hd", "4k" }.Select(k => ("resolution:" + k, @"\b" + k + @"(?:\s+edition)?\b")),
        ("r18", @"\br\s*18(?:\s+edition)?\b"),
        ("all-ages", @"\ball\s*ages(?:\s+edition)?\b|全年[齢龄齡](?:版)?"),
        .. new[] { "complete", "ultimate", "deluxe", "definitive", "extended", "renewal", "special", "perfect" }
            .Select(k => (k, @"\b" + k + @"\s+edition\b")),
        ("remake", @"リメイク(?:版)?|重[製制]版"),
        ("remastered", @"リマスター(?:版)?")
    ];

    private static readonly (string Key, string Pattern)[] Expansions =
    [
        ("fd", @"\b(?:fd|fan\s*disc)(?:\s+edition)?\b|ファンディスク"),
        ("after", @"\bafter(?:\s*story)?\b|アフターストーリー"),
        ("new-episode", @"\bnew\s*(?:episode|chapter)\b|新[章篇編编]")
    ];

    private static readonly Dictionary<string, string> ChapterNumbers = new()
    {
        ["one"] = "1", ["i"] = "1",
        ["two"] = "2", ["ii"] = "2",
        ["three"] = "3", ["iii"] = "3",
        ["four"] = "4", ["iv"] = "4",
        ["five"] = "5", ["v"] = "5",
        ["six"] = "6", ["vi"] = "6",
        ["seven"] = "7", ["vii"] = "7",
        ["eight"] = "8", ["viii"] = "8",
        ["nine"] = "9", ["ix"] = "9",
        ["ten"] = "10", ["x"] = "10"
    };

    private static readonly Dictionary<char, int> ChapterDigits = new()
    {
        ['〇'] = 0, ['零'] = 0,
        ['一'] = 1, ['壱'] = 1, ['壹'] = 1,
        ['二'] = 2, ['弐'] = 2, ['貳'] = 2, ['贰'] = 2,
        ['三'] = 3, ['参'] = 3, ['參'] = 3,
        ['四'] = 4, ['五'] = 5, ['六'] = 6, ['七'] = 7, ['八'] = 8, ['九'] = 9
    };

    private static string Number(string value) =>
        double.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
        ? n.ToString("G", CultureInfo.InvariantCulture)
        : "NaN";

    private static string Chapter(string value)
    {
        if (Rx(@"^\d+$").IsMatch(value)) return Number(value);
        if (value.All(ChapterDigits.ContainsKey))
            return Number(string.Concat(value.Select(c => ChapterDigits[c].ToString(CultureInfo.InvariantCulture))));
        int total = 0, digit = 0;
        foreach (char c in value)
        {
            if (ChapterDigits.TryGetValue(c, out var d))
                digit = d;
            else
            {
                total += (digit == 0 ? 1 : digit) * (c == '百' ? 100 : 10);
                digit = 0;
            }
        }
        return (total + digit).ToString(CultureInfo.InvariantCulture);
    }

    private static bool PackageMarker(string marker) => marker.StartsWith("version:", StringComparison.Ordinal) ||
        marker.StartsWith("resolution:", StringComparison.Ordinal) || marker is "r18" or "all-ages";

    private sealed record Parsed(string Normalized, string? MatchKey, string Base,
        HashSet<string> Editions, HashSet<string> Expansions, string[] Numbers, bool HasChapter)
    {
        public bool HasEdition => Editions.Count > 0 || Expansions.Count > 0;
        public string BaseKey { get; } = Compact(Base);
        public bool Distinctive { get; } = IsDistinctiveKey(MatchKey);

        public ImmutableHashSet<string> Identity
        {
            get => field ??= [.. Editions.Concat(Expansions).Where(x => !PackageMarker(x))];
        }
    }

    private static Parsed Parse(string value) => ParseNormalized(Normalize(value));

    private static Parsed ParseNormalized(string normalized)
    {
        string basis = normalized;
        HashSet<string> editions = [], expansions = [];
        bool hasChapter = false;
        if (normalized is ("tsukihime" + TsukihimeRemakeSubtitle) or ("月姫" + TsukihimeRemakeSubtitle) or
            ("月姬" + TsukihimeRemakeSubtitle))
        {
            editions.Add("remake");
            basis = normalized[..^TsukihimeRemakeSubtitle.Length];
        }
        // Test editions against the full title. "HD" is evidence even within "remake for HD".
        foreach (var (key, pattern) in Editions)
        {
            var marker = Rx(pattern, true);
            if (marker.IsMatch(normalized)) editions.Add(key);
            basis = marker.Replace(basis, " ");
        }
        foreach (var p in new[]
        {
            @"\b(\d+)(?:st|nd|rd|th)?\s+anniversary(?:\s+edition)?\b",
            @"(\d+)周年(?:記念|纪念|紀念)?(?:版)?"
        })
            basis = Rx(p).Replace(basis, m =>
            {
                editions.Add("anniversary:" + Number(m.Groups[1].Value));
                return " ";
            });
        basis = Rx(@"\bv\s*(\d+(?:\s+\d+)*)\b").Replace(basis, m =>
        {
            editions.Add("version:" + Rx(@"\s+").Replace(m.Groups[1].Value, "."));
            return " ";
        });
        foreach (var (key, pattern) in Expansions)
        {
            var marker = Rx(pattern, true);
            if (marker.IsMatch(basis)) expansions.Add(key);
            basis = marker.Replace(basis, " ");
        }
        const string chapter = @"\b(?:episodes?|ep|chapters?|chap|volumes?|vol|part|act)\s*" +
            @"(\d+|viii|vii|iii|vi|iv|ii|ix|one|two|three|four|five|six|seven|eight|nine|ten|[ivx])\b";
        basis = Rx(chapter).Replace(basis, m =>
        {
            hasChapter = true;
            string number = m.Groups[1].Value;
            return " episode " + (ChapterNumbers.GetValueOrDefault(number) ?? Number(number)) + " ";
        });
        basis = Rx(@"第([0-9〇零一二三四五六七八九十百壱壹弐貳贰参參拾]+)(?:章|話|话|巻|卷|部|作)").Replace(basis, m =>
        {
            string n = Chapter(m.Groups[1].Value);
            hasChapter = true;
            return " episode " + n + " ";
        });
        basis = Rx(@"(^|\s)([〇零一二三四五六七八九十百壱壹弐貳贰参參拾]+)(?=\s|$)").Replace(basis,
            m => m.Groups[1].Value + Chapter(m.Groups[2].Value));
        basis = Rx(@"\b([ivx]+)$").Replace(basis, m => ChapterNumbers.GetValueOrDefault(m.Groups[1].Value) ?? m.Value);
        return new(normalized, ComparableKey(normalized), LibraryText.Trim(Layout(basis)), editions, expansions,
            [.. Rx(@"\d+").Matches(basis).Select(m => Number(m.Value))], hasChapter);
    }

    public static bool HasVersion(string value)
    {
        var p = Parse(value);
        return p.HasEdition || p.HasChapter;
    }

    // A numbered chapter is a separate work. Only strip edition or expansion markers.
    public static string? BaseTitle(string value)
    {
        var p = Parse(value);
        return p.HasEdition && !p.HasChapter && IsDistinctiveKey(ComparableKey(p.Base)) ? p.Base : null;
    }
}
