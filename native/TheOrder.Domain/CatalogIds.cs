using System.Diagnostics.CodeAnalysis;

namespace TheOrder.Domain;

// Syntax only. An ID does not prove identity, ownership or permission to sync.
public static class CatalogIds
{
    // Positive 1–10 digit numbers used for Bangumi subjects and other short IDs.
    public static bool IsNumber([NotNullWhen(true)] string? id) => ShortNumber(id);

    // Remote references may carry 12 digits and distinguish work (v), release (r)
    // and account (u). A manual binding accepts only a work with up to 10 digits.
    public static bool IsVndb([NotNullWhen(true)] string? id, char prefix = 'v') =>
        id is { Length: >= 2 and <= 13 } && id[0] == prefix && id[1] is >= '1' and <= '9'
        && !id.AsSpan(1).ContainsAnyExceptInRange('0', '9');

    public static bool IsVndbBinding(string? id) => IsVndb(id) && id.Length <= 11;

    // Wire IDs may have leading zeros. Manual bindings and merge targets may not.
    public static bool IsNextMoe([NotNullWhen(true)] string? id) =>
        id is { Length: > 0 and <= 20 } && !id.AsSpan().ContainsAnyExceptInRange('0', '9');

    public static bool IsCanonicalNextMoe([NotNullWhen(true)] string? id) => IsNextMoe(id) && id[0] != '0';

    // The original $-anchored checks on Steam, imports and metadata layers also
    // accepted one final LF. Keep these readers compatible without relaxing sync.
    public static bool IsStoredNumber([NotNullWhen(true)] string? id) =>
        id is not null && ShortNumber(StoredId(id));

    public static bool IsStoredVndb(string? id) =>
        id is { Length: > 0 } && id[0] == 'v' && ShortNumber(StoredId(id)[1..]);

    private static ReadOnlySpan<char> StoredId(string id) =>
        id.EndsWith('\n') ? id.AsSpan(..^1) : id.AsSpan();

    private static bool ShortNumber(ReadOnlySpan<char> digits) => digits.Length is > 0 and <= 10 &&
        digits[0] is >= '1' and <= '9' && !digits.ContainsAnyExceptInRange('0', '9');
}
