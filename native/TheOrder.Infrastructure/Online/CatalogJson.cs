namespace TheOrder.Infrastructure.Online;

// Optional catalog fields only. Missing and malformed required values are provider errors.
internal static class CatalogJson
{
    public static JsonElement Field(JsonElement row, string key)
        => row.ValueKind == JsonValueKind.Object && row.TryGetProperty(key, out var value) ? value : default;

    public static JsonElement Node(JsonElement row, string key)
        => Field(row, key) is { ValueKind: JsonValueKind.Object } obj ? obj : default;

    public static string Str(JsonElement row, string key)
        => Field(row, key) is { ValueKind: JsonValueKind.String } value ? value.GetString()! : "";

    public static string Text(JsonElement row, string? key = null) =>
        (key is null ? row : Field(row, key)) is { ValueKind: JsonValueKind.String } value
            ? value.GetString()!.Trim()
            : "";

    public static int? IntField(JsonElement row, string key)
        => Field(row, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var n) ? n : null;

    public static bool Flag(JsonElement row, string key) => Field(row, key).ValueKind == JsonValueKind.True;

    public static IEnumerable<JsonElement> Rows(JsonElement row, string key)
        => Field(row, key) is { ValueKind: JsonValueKind.Array } value ? value.EnumerateArray() : [];
}
