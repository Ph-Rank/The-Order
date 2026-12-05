using System.Text.Json;

namespace TheOrder.Infrastructure.Online;

internal static class BangumiInfobox
{
    internal static IEnumerable<(JsonElement Entry, string Text)> Values(JsonElement value, bool includeArrayStrings)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            yield return (default, value.GetString()!);
            yield break;
        }
        if (value.ValueKind != JsonValueKind.Array) yield break;
        foreach (var entry in value.EnumerateArray().Take(64))
        {
            if (includeArrayStrings && entry.ValueKind == JsonValueKind.String)
                yield return (entry, entry.GetString()!);
            else if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("v", out var field) && field.ValueKind == JsonValueKind.String)
                yield return (entry, field.GetString()!);
        }
    }
}
