using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TheOrder.Application;

// Existing formats differ. File names and generated identifiers require canonical
// uppercase. Imported digests and legacy fingerprints also accept lowercase.
public static class Sha256Hex
{
    public static string Bytes(byte[] value) =>
        Bytes((value ?? throw new ArgumentNullException(nameof(value))).AsSpan());

    public static string Bytes(ReadOnlySpan<byte> value)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(value, digest);
        return Convert.ToHexString(digest);
    }

    public static string Utf8(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length > 256) return Bytes(Encoding.UTF8.GetBytes(value));
        Span<byte> utf8 = stackalloc byte[Encoding.UTF8.GetMaxByteCount(value.Length)];
        return Bytes(utf8[..Encoding.UTF8.GetBytes(value, utf8)]);
    }

    public static string Json<T>(T value, JsonSerializerOptions? options = null) =>
        Bytes(JsonSerializer.SerializeToUtf8Bytes(value, options));

    public static bool IsUpper([NotNullWhen(true)] string? value) => value is { Length: 64 } &&
        value.All(char.IsAsciiHexDigitUpper);

    public static bool IsValid([NotNullWhen(true)] string? value) => value is { Length: 64 } &&
        value.All(char.IsAsciiHexDigit);
}
