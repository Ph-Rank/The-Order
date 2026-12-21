using System.Collections.Immutable;
using System.Globalization;

namespace TheOrder.Domain;

public sealed record ManualPlaytime(string Id, string Date, long Seconds, string Note, string CreatedAt,
    bool Undone = false)
{
    public static long SumActive(ImmutableArray<ManualPlaytime> records)
    {
        long sum = 0;
        foreach (var record in records)
            if (!record.Undone) sum = checked(sum + record.Seconds);
        return sum;
    }

    public const long MaxAdjustmentSeconds = 366L * 86400;

    internal static void Validate(ImmutableArray<ManualPlaytime> records)
    {
        if (records.IsDefault || records.Length > 10000 || records.Any(record => record == null) ||
            records.Select(record => record.Id).Distinct(StringComparer.Ordinal).Count() != records.Length)
            throw new InvalidDataException("人工记录数量或编号无效。");

        foreach (var record in records)
        {
            if (!Guid.TryParseExact(record.Id, "D", out _) ||
                !DateOnly.TryParseExact(record.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out _) ||
                Math.Abs((decimal)record.Seconds) > MaxAdjustmentSeconds ||
                record.Note == null || record.Note.Length > 2000 || record.Note.Contains('\0') ||
                !DateTimeOffset.TryParse(record.CreatedAt, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out _))
                throw new InvalidDataException("人工记录日期、时长或说明无效。");
        }
    }
}
