using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using TheOrder.Application;

namespace TheOrder.Infrastructure.Legacy;

public sealed class LegacyClientTextRules : IClientTextRules
{
    private static readonly CompareInfo Names = CultureInfo.GetCultureInfo("zh-CN").CompareInfo;
    private static readonly CompareInfo Ids = CultureInfo.GetCultureInfo("en-US").CompareInfo;
    public string NormalizeSearch(string value)
    {
        // JS normalization retains lone UTF-16 surrogates; its L/N filter then removes them.
        if (value.Length == 0) return value;
        var valid = Filter(value, static rune => rune != Rune.ReplacementChar);
        // .NET rejects U+FFFE during normalization. Like the original noncharacter, a space
        // separates combining marks and contextual case mappings, then drops out of the index.
        var normalized = LegacyPathCase.Lower(valid.Replace('\ufffe', ' ').Normalize(NormalizationForm.FormKC));
        return LettersAndNumbers(normalized);
    }
    internal static string LettersAndNumbers(string value) => Filter(value, static rune => Rune.IsLetter(rune) || Rune.IsNumber(rune));
    private static string Filter(string value, Func<Rune, bool> keep)
    {
        StringBuilder? result = null;
        int start = 0, offset = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (!keep(rune))
            {
                (result ??= new(value.Length)).Append(value.AsSpan(start, offset - start));
                start = offset + rune.Utf16SequenceLength;
            }
            offset += rune.Utf16SequenceLength;
        }
        return result is null ? value : result.Append(value.AsSpan(start)).ToString();
    }
    public ImmutableArray<string> QueryTerms(string value) => [.. value.Split(LegacyLibraryCodec.Whitespace, StringSplitOptions.RemoveEmptyEntries).Select(NormalizeSearch).Where(s => s.Length > 0)];
    public ImmutableArray<string> SplitLabels(string value) => [.. value.Split([',', '，', '\n']).Select(s => s.Trim(LegacyLibraryCodec.Whitespace)).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal)];
    public int CompareNames(string a, string b) => Names.Compare(a, b, CompareOptions.None);
    public int CompareIds(string a, string b) => Ids.Compare(a, b, CompareOptions.None);
}
