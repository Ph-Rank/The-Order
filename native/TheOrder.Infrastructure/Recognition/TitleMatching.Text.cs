using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using TheOrder.Infrastructure.Legacy;

namespace TheOrder.Infrastructure.Recognition;

public static partial class TitleMatching
{
    // Folder, engine and installer names alone do not identify a work.
    private static readonly HashSet<string> Generic = new((
        "game games gamedata game32 game64 data datafiles engine content assets plugins binaries " +
        "win32 win64 windows x86 x64 www backup save saves savedata managed runtime resources system " +
        "start startup launch launcher main config settings setup install installer uninstall directx dotnet " +
        "advhd siglusengine onscripter nscripter kirikiri krkr krkrz artemis bgi rio reallive malie unityplayer " +
        "游戏 游戏目录 游戏文件 游戏本体 本体 新建文件夹").Split(' '), StringComparer.Ordinal);

    private static readonly ConcurrentDictionary<(string Pattern, bool IgnoreCase), Regex> Patterns = new();

    internal static Regex Rx(string pattern, bool ignoreCase = false) =>
        Patterns.GetOrAdd((pattern, ignoreCase), static key =>
        {
            var flags = RegexOptions.CultureInvariant | RegexOptions.ECMAScript;
            if (key.IgnoreCase) flags |= RegexOptions.IgnoreCase;
            return new Regex(key.Pattern, flags, TimeSpan.FromSeconds(1));
        });

    private static readonly (int[][] Latin, int[][] Lnm) Unicode = LoadUnicode();

    private static (int[][], int[][]) LoadUnicode()
    {
        using var stream = typeof(TitleMatching).Assembly
            .GetManifestResourceStream("TheOrder.Infrastructure.Recognition.RecognitionUnicode.json")!;
        using var document = JsonDocument.Parse(stream);
        int[][] Read(string key) => document.RootElement.GetProperty(key).EnumerateArray()
            .Select(r => r.EnumerateArray().Select(v => v.GetInt32()).ToArray()).ToArray();
        return (Read("latin"), Read("lettersNumbersMarks"));
    }

    private static bool Contains(int[][] ranges, int cp)
    {
        int low = 0, high = ranges.Length - 1;
        while (low <= high)
        {
            int mid = (low + high) / 2;
            if (cp < ranges[mid][0]) high = mid - 1;
            else if (cp > ranges[mid][1]) low = mid + 1;
            else return true;
        }
        return false;
    }

    private static string Layout(string value) => Rx(@"\s+").Replace(value, " ");

    internal static string Prepared(string value) => Layout(TitlePackaging.Strip(value, legacyWhitespace: false));

    private static string Fold(string value)
    {
        var result = new StringBuilder();
        bool latin = false;
        foreach (var rune in value.Normalize(NormalizationForm.FormD).EnumerateRunes())
        {
            bool mark = Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or
                UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
            if (mark && latin) continue;
            result.Append(rune.ToString());
            latin = Contains(Unicode.Latin, rune.Value);
        }
        return result.ToString().Normalize(NormalizationForm.FormC);
    }

    private static string Separate(string value)
    {
        var b = new StringBuilder();
        foreach (var rune in value.EnumerateRunes())
            b.Append(Contains(Unicode.Lnm, rune.Value) ? rune.ToString() : " ");
        return LibraryText.Trim(Layout(b.ToString()));
    }

    private static string NormalizeFolded(string value) => Separate(LegacyPathCase.Lower(value));

    public static string Normalize(string value) => NormalizeFolded(Fold(Prepared(value)));

    // Legacy index keys deliberately differ from title comparison: no accent fold,
    // and combining marks are omitted. Do not silently unify these algorithms.
    public static string IndexKey(string value) =>
        LegacyClientTextRules.LettersAndNumbers(LegacyPathCase.Lower(Prepared(value)));

    internal static string EvidenceKey(string value) =>
        LegacyClientTextRules.LettersAndNumbers(LegacyPathCase.Lower(value.Normalize(NormalizationForm.FormKC)));

    internal static string Compact(string value) => Rx(@"\s+").Replace(value, "");

    internal static string Brand(string value) => Compact(Rx("株式会社|有限会社").Replace(
        Rx(@"\b(?:copyright|corporation|company|co|ltd|limited|inc|llc|corp|\d{4})\b")
            .Replace(Normalize(value), ""), ""));

    internal static bool SameBrand(string a, string b) => Brand(a) is { Length: >= 3 } brand && brand == Brand(b);

    // A query needs a comparable title, not a full edition/expansion analysis.
    // These keys have accent folding. They cannot prove a spelling in the legacy index.
    internal static string? QueryKey(string value) => ComparableKey(Normalize(value));

    private static string? ComparableKey(string normalized)
    {
        var key = Compact(normalized);
        return normalized.Length == 0 || Generic.Contains(key) ? null : key;
    }

    private static bool Meaningful(string normalized) => ComparableKey(normalized) is not null;

    internal static bool IsDistinctiveKey(string? key) => key is not null &&
        (Rx("^[a-z0-9]+$", true).IsMatch(key) ? key.Length >= 4 : key.EnumerateRunes().Count() >= 2);

    public static string[] Variants(string value)
    {
        if (value.Length > 500) return [];
        var cleaned = Prepared(value);
        var folded = Fold(cleaned);
        var normalized = NormalizeFolded(folded);
        if (!Meaningful(normalized)) return [];
        var p = ParseNormalized(normalized);
        List<string> candidates = [LibraryText.Trim(value), cleaned];
        if (folded != cleaned) candidates.Add(folded);
        candidates.Add(Separate(cleaned));
        var joined = Rx(@"(?<=[\p{L}\p{N}])[-‐‑‒–—.]+(?=[\p{L}\p{N}])").Replace(cleaned, "");
        candidates.Add(LibraryText.Trim(Rx(@"[!:;☆†]").Replace(joined, "")));
        if (Rx(@"^[a-z]{1,4}\s+\d", true).IsMatch(cleaned))
            candidates.Add(Rx(@"^([a-z]{1,4})\s+(?=\d)", true).Replace(cleaned, "$1:"));
        candidates.Add(normalized);
        if (Rx(@"\bedition$").IsMatch(normalized))
            AddBase(Rx(@"\s+edition$").Replace(normalized, ""));
        if (p.HasEdition && Meaningful(p.Base)) AddBase(p.Base);

        HashSet<string> seen = new(StringComparer.Ordinal);
        return
        [
            .. candidates.Select(c => LibraryText.Trim(Layout(c)))
                .Where(c => Meaningful(Normalize(c)) && seen.Add(LegacyPathCase.Lower(c)))
                .Take(8)
        ];

        void AddBase(string title)
        {
            candidates.Add(title);
            if (Rx("^[a-z0-9 ]+$", true).IsMatch(title)) candidates.Add(Compact(title));
        }
    }
}
