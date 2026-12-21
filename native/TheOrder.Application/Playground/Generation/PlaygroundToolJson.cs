using System.Text.Encodings.Web;
using System.Text.Json;

namespace TheOrder.Application.Playground;

internal static class PlaygroundToolJson
{
    // This is JSON carried as model text, never HTML. Preserve CJK characters
    // rather than expanding each into a second layer of literal \u escapes.
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    internal static string Result(string status, object? data = null, string? notice = null)
        => JsonSerializer.Serialize(new { status, data, notice }, Options);

    internal static int Count(JsonElement args, string key, int fallback, int maximum)
    {
        if (!args.TryGetProperty(key, out var value)) return fallback;
        if (!value.TryGetInt32(out int result) || result is < 1 || result > maximum)
            throw new ArgumentException("数量超出允许范围。");
        return result;
    }

    internal static string Argument(JsonElement args, string key, int maximum, bool required = true)
    {
        if (!args.TryGetProperty(key, out var item))
            return required ? throw new ArgumentException("缺少参数。") : "";
        if (item.ValueKind != JsonValueKind.String) throw new ArgumentException("参数应为文字。");
        string text = item.GetString() ?? "";
        if (text.Length > maximum || required && string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("参数长度无效。");
        return text;
    }
}
