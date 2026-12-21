using System.Diagnostics.CodeAnalysis;

namespace TheOrder.Application;

// The library and incoming changes share the original ECMAScript whitespace set.
// Validate limits before trimming: neither padding nor duplicate labels buy space.
public static class LibraryText
{
    private static readonly char[] Whitespace = ['\t', '\n', '\v', '\f', '\r', ' ', '\u00a0', '\u1680',
        '\u2000', '\u2001', '\u2002', '\u2003', '\u2004', '\u2005', '\u2006', '\u2007', '\u2008',
            '\u2009', '\u200a', '\u2028', '\u2029', '\u202f', '\u205f', '\u3000', '\ufeff'];
    public const int LabelCount = 200;
    public const int LabelLength = 200;

    public static string Trim(string value) => value.Trim(Whitespace);

    public static string[] Words(string value) => value.Split(Whitespace, StringSplitOptions.RemoveEmptyEntries);

    public static ImmutableArray<string> SplitLabels(string value) =>
        [.. value.Split([',', '，', '\n']).Select(Trim).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal)];

    [DoesNotReturn]
    public static void Fail(string field) => throw new InvalidDataException($"旧版书架字段 {field} 缺失或无效。原文件未修改。");

    public static string Validate(string? value, string field, int max, bool empty, bool canonical)
    {
        if (value is null || value.Length > max || value.Contains('\0') || !empty && string.IsNullOrWhiteSpace(value))
            Fail(field);
        if (!canonical) return value;
        var trimmed = Trim(value);
        if (!empty && string.IsNullOrWhiteSpace(trimmed)) Fail(field);
        return trimmed;
    }

    internal static ImmutableArray<string> Labels(ImmutableArray<string> values, string field)
    {
        if (values.IsDefault || values.Length > LabelCount) Fail(field);
        if (values.IsEmpty) return [];
        return [.. values.Select(s => Validate(s, field, LabelLength, empty: false, canonical: true))
            .Distinct(StringComparer.Ordinal)];
    }
}
