using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheOrder.Infrastructure.Legacy;

// Legacy JavaScript strings are UTF-16 code units, including unpaired surrogates.
// Keep this exception to normal JSON string handling inside the read-only legacy boundary.
internal static class LegacyJson
{
    public static string String(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            try { return value.GetString()!; }
            catch (InvalidOperationException) { /* Escaped lone surrogates are valid JS code units. */ }
        }
        var raw = value.GetRawText();
        return Decode(raw.AsSpan(1, raw.Length - 2));
    }

    internal static string String(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            try { return reader.GetString()!; }
            catch (InvalidOperationException) { /* Decode the original escape spelling below. */ }
        }
        using var value = JsonDocument.ParseValue(ref reader);
        return String(value.RootElement);
    }

    private static string Decode(ReadOnlySpan<char> raw)
    {
        var result = new StringBuilder(raw.Length);
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] != '\\') { result.Append(raw[i]); continue; }
            var escape = raw[++i]; // JsonDocument/Utf8JsonReader already checked escape syntax.
            if (escape == 'u')
            {
                result.Append((char)ushort.Parse(raw.Slice(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
                i += 4;
            }
            else result.Append(escape switch
            {
                '"' => '"', '\\' => '\\', '/' => '/', 'b' => '\b', 'f' => '\f',
                'n' => '\n', 'r' => '\r', 't' => '\t', _ => throw new JsonException("Invalid legacy string escape.")
            });
        }
        return result.ToString();
    }

    internal static readonly JsonConverter<string> Utf16 = new StringConverter();

    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { Utf16, new IntegerConverter<int>(), new IntegerConverter<long>() }
    };

    private sealed class StringConverter : JsonConverter<string>
    {
        public override string Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            => String(ref reader);
        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        {
            // Match JSON.stringify: retain valid pairs as UTF-8; escape only lone surrogates.
            // Common short titles, field values and timestamps need only surrounding quotes.
            var text = value.AsSpan();
            if (text.Length <= 256 && !text.ContainsAnyExceptInRange(' ', '\ud7ff') && !text.ContainsAny('"', '\\'))
            {
                Span<char> quoted = stackalloc char[text.Length + 2];
                quoted[0] = quoted[^1] = '"';
                text.CopyTo(quoted[1..]);
                writer.WriteRawValue(quoted, skipInputValidation: true);
                return;
            }
            var b = new StringBuilder("\"");
            for (var i = 0; i < value.Length; i++)
            {
                var c = value[i];
                if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1])) { b.Append(c).Append(value[++i]); continue; }
                var escape = c switch { '\n' => "\\n", '\r' => "\\r", '\t' => "\\t", '\b' => "\\b", '\f' => "\\f", '"' => "\\\"", '\\' => "\\\\", _ => null };
                if (escape is not null) b.Append(escape);
                else if (c < 32 || char.IsSurrogate(c)) b.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                else b.Append(c);
            }
            writer.WriteRawValue(b.Append('"').ToString(), skipInputValidation: true);
        }
    }

    // JavaScript parses all JSON numbers as doubles before checking integer constraints.
    // Do not accept numeric strings or truncate fractional values. Bounds are validated first.
    private sealed class IntegerConverter<T> : JsonConverter<T> where T : System.Numerics.IBinaryInteger<T>
    {
        public override T Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            var value = reader.GetDouble();
            if (!double.IsFinite(value) || Math.Truncate(value) != value) throw new JsonException("Expected an integral legacy number.");
            try { return T.CreateChecked(value); }
            catch (OverflowException ex) { throw new JsonException("Legacy integer is out of range.", ex); }
        }
        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
            => throw new NotSupportedException("Legacy compatibility converters are read-only.");
    }
}
