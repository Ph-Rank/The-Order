using System.Text;
using System.Text.RegularExpressions;

namespace TheOrder.Infrastructure.Legacy;

// Both the old name guard and recognition ignore packaging like [Windows, JP].
// They intentionally disagree on whitespace inside brackets. Keep the original
// token boundaries so a rescan cannot silently rename an existing entry.
internal static class TitlePackaging
{
    private const RegexOptions Flags = RegexOptions.CultureInvariant | RegexOptions.ECMAScript;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(1);
    private static readonly Regex Label = new(
        @"^(?:(?:pc|windows|win(?:32|64)|x(?:86|64)|chs|cht|cn|jp|en)|" +
        @"(?:简体|繁体|官方)?中文(?:版)?|官中(?:版)?|汉化(?:硬盘|整合)?版?|" +
        @"(?:日文|英文|日语|英语|简中|繁中)版?|免安装(?:版)?|硬盘版|绿色版|直装版|解压即玩)$",
        Flags | RegexOptions.IgnoreCase, Limit);
    private static readonly Regex Suffix = new(
        @"(?:[\s._-]+(?:chs|cht|x64|x86|win32|win64)|[\s._-]*" +
        @"(?:(?:简体|繁体|官方)中文(?:版)?|官中(?:版)?|汉化(?:硬盘|整合)?版|免安装(?:版)?|硬盘版|绿色版|直装版|解压即玩))$",
        Flags | RegexOptions.IgnoreCase, Limit);

    private static readonly Regex UnpairedSurrogate = new(
        @"[\uD800-\uDBFF](?![\uDC00-\uDFFF])|(?<![\uD800-\uDBFF])[\uDC00-\uDFFF]", Flags, Limit);
    private static readonly Regex Controls = new(@"[\x00-\x1f\x7f]", Flags, Limit);
    private static readonly Regex Brackets = new(@"\[([^\[\]]*)\]|【([^【】]*)】|\(([^()]*)\)", Flags, Limit);
    private const string Delimiters = @"[\s,+/|・]+";
    private static readonly Regex Separators = new(Delimiters, Flags, Limit);
    private static readonly Regex LegacySeparators = new(Delimiters, RegexOptions.CultureInvariant, Limit);

    public static string Strip(string value, bool legacyWhitespace)
    {
        if (value.Length > 500) return "";

        // .NET normalization rejects unpaired surrogates. Treat them as separators.
        value = UnpairedSurrogate.Replace(value, " ").Normalize(NormalizationForm.FormKC);
        value = LibraryText.Trim(Controls.Replace(value, " "));
        value = Brackets.Replace(value, RemoveLabels);

        string previous;
        do
        {
            previous = value;
            value = LibraryText.Trim(Suffix.Replace(value, ""));
        } while (value != previous);
        return value;

        string RemoveLabels(Match match)
        {
            string text = match.Groups.Cast<Group>().Skip(1).First(group => group.Success).Value;
            var parts = legacyWhitespace
                ? LegacySeparators.Split(text.Trim())
                : Separators.Split(LibraryText.Trim(text));
            var words = parts.Where(word => word.Length > 0).ToArray();
            return words.Length > 0 && words.All(word => Label.IsMatch(word)) ? " " : match.Value;
        }
    }
}
