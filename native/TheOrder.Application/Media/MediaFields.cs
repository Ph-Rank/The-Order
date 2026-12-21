namespace TheOrder.Application;

// These bounds apply to display metadata. A provider still owns identity, schema and URL allowlists.
public static class MediaFields
{
    // Budgets are UTF-16 code units. Never emit half of a surrogate pair at the cut.
    public static ReadOnlySpan<char> Prefix(ReadOnlySpan<char> value, int limit)
    {
        if (value.Length <= limit) return value;
        if (limit > 0 && char.IsHighSurrogate(value[limit - 1])) limit--;
        return value[..limit];
    }

    public static string Prefix(string value, int limit) =>
        value.Length <= limit ? value : Prefix(value.AsSpan(), limit).ToString();

    private static bool Valid(string? value, int limit, bool empty, bool multiline)
    {
        if (value is null || value.Length > limit || !empty && string.IsNullOrWhiteSpace(value))
            return false;
        foreach (var c in value)
            if (char.IsControl(c) && !(multiline && c is '\n' or '\r' or '\t')) return false;
        return true;
    }

    public static bool Line(string? value, int max, bool empty = true) => Valid(value, max, empty, false);

    public static bool Text(string? value, int max, bool empty = true) => Valid(value, max, empty, true);

    public static bool OptionalText(string? value, int max) => value is null || Text(value, max);

    public static bool Lines(ImmutableArray<string> values, int count, int max) =>
        !values.IsDefault && values.Length <= count && values.All(x => Line(x, max, false));

    public static bool Texts(ImmutableArray<string> values, int max, int length) =>
        !values.IsDefault && values.Length <= max && values.All(x => Text(x, length, false));
}
