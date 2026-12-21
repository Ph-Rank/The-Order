using System.Text;
using System.Text.RegularExpressions;

namespace TheOrder.Infrastructure.Legacy;

// Only the legacy naming-protection predicate, not the matching/scoring engine.
internal static class LegacyTitleProtection
{
    private const RegexOptions Flags = RegexOptions.CultureInvariant | RegexOptions.ECMAScript;

    // This is the fixed legacy name-protection vocabulary. New recognition
    // markers (for example the Tsukihime subtitle) must not change it.
    private const string VersionMarker =
        @"\b(?:remake(?:\s+for\s+(?:fhd|qhd|hd))?(?:\s+edition)?|" +
        @"remaster(?:ed)?(?:\s+edition)?|re\s*boot(?:\s+edition)?|" +
        @"reflection\s*blue(?:\s+edition)?|sana(?:\s+edition)?|" +
        @"(?:qhd|fhd|hd|4k)(?:\s+edition)?|r\s*18(?:\s+edition)?|all\s*ages(?:\s+edition)?|" +
        @"(?:complete|ultimate|deluxe|definitive|extended|renewal|special|perfect)\s+edition|" +
        @"(?:fd|fan\s*disc)(?:\s+edition)?|after(?:\s*story)?|new\s*(?:episode|chapter))\b|" +
        @"全年[齢龄齡](?:版)?|リメイク(?:版)?|重[製制]版|リマスター(?:版)?|ファンディスク|アフターストーリー|新[章篇編编]|" +
        @"\b\d+(?:st|nd|rd|th)?\s+anniversary(?:\s+edition)?\b|\d+周年(?:記念|纪念|紀念)?(?:版)?|" +
        @"\bv\s*\d+(?:\s+\d+)*\b|" +
        @"\b(?:episodes?|ep|chapters?|chap|volumes?|vol|part|act)\s*" +
        @"(?:\d+|viii|vii|iii|vi|iv|ii|ix|one|two|three|four|five|six|seven|eight|nine|ten|[ivx])\b|" +
        @"第[0-9〇零一二三四五六七八九十百壱壹弐貳贰参參拾]+(?:章|話|话|巻|卷|部|作)";

    public static bool HasVersion(string value)
    {
        var s = TitlePackaging.Strip(value, legacyWhitespace: true);
        // Accent folding applies to Latin only, preserving Japanese voiced marks.
        s = Regex.Replace(s.Normalize(NormalizationForm.FormD), @"([A-Za-z\u00c0-\u024f])\p{M}+", "$1")
            .Normalize(NormalizationForm.FormC);
        s = LegacyPathCase.Lower(s);
        s = Regex.Replace(s, @"[^\p{L}\p{N}\p{M}]+", " ").Trim();
        return Regex.IsMatch(s, VersionMarker, Flags);
    }
}
