using System.Globalization;
using System.Text;

namespace TheOrder.Infrastructure.Legacy;

// String.toLowerCase uses Unicode full lowercase + contextual final sigma, not .NET
// invariant simple lowercase. The generated reference snapshot avoids machine NLS drift.
internal static class LegacyPathCase
{
    private sealed record CaseData(Dictionary<int, string> Lower, int[][] Cased, int[][] Ignorable);

    private static readonly CaseData Data = Load();

    private static CaseData Load()
    {
        using var stream = typeof(LegacyPathCase).Assembly
            .GetManifestResourceStream("TheOrder.Infrastructure.Legacy.LegacyUnicodeData.json")
            ?? throw new InvalidOperationException("Missing legacy path case data.");
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        int[][] Ranges(string name) => root.GetProperty(name).EnumerateArray()
            .Select(r => r.EnumerateArray().Select(n => n.GetInt32()).ToArray()).ToArray();
        return new(root.GetProperty("lower").EnumerateObject().ToDictionary(p => int.Parse(p.Name,
            CultureInfo.InvariantCulture), p => p.Value.GetString()!), Ranges("cased"), Ranges("ignorable"));
    }

    public static string Lower(string value)
    {
        StringBuilder? result = null;
        int copyFrom = 0;
        for (int index = 0; index < value.Length;)
        {
            int start = index;
            Rune.DecodeFromUtf16(value.AsSpan(index), out var rune, out int length);
            index += length;
            if (!Data.Lower.TryGetValue(rune.Value, out var mapping)) continue;
            if (rune.Value == 0x03a3 && AdjacentCased(value, start, before: true) &&
                !AdjacentCased(value, index, before: false))
                mapping = "\u03c2";
            (result ??= new StringBuilder(value.Length)).Append(value, copyFrom, start - copyFrom).Append(mapping);
            copyFrom = index;
        }
        // Unmapped slices retain the original UTF-16, including unpaired surrogates.
        return result is null ? value : result.Append(value, copyFrom, value.Length - copyFrom).ToString();
    }

    private static bool AdjacentCased(string value, int index, bool before)
    {
        while (before ? index > 0 : index < value.Length)
        {
            Rune rune;
            int length;
            if (before)
            {
                Rune.DecodeLastFromUtf16(value.AsSpan(0, index), out rune, out length);
                index -= length;
            }
            else
            {
                Rune.DecodeFromUtf16(value.AsSpan(index), out rune, out length);
                index += length;
            }
            if (!InRanges(Data.Ignorable, rune.Value)) return InRanges(Data.Cased, rune.Value);
        }
        return false;
    }

    private static bool InRanges(int[][] ranges, int cp)
    {
        int left = 0, right = ranges.Length - 1;
        while (left <= right)
        {
            var middle = (left + right) / 2;
            var range = ranges[middle];
            if (cp < range[0])
                right = middle - 1;
            else if (cp > range[1])
                left = middle + 1;
            else return true;
        }
        return false;
    }
}
