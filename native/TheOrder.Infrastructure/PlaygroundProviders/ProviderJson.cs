using System.Text.Json.Nodes;
using TheOrder.Application.Playground;

namespace TheOrder.Infrastructure.PlaygroundProviders;

// Shared parsing rules for the provider wire formats. Numeric counts are
// non-negative integers. Unknown and malformed values are never reported as zero.
internal static class ProviderJson
{
    internal static PlaygroundProviderException Invalid(string message = "服务商返回的数据不完整或格式不受支持。") =>
        new(new(PlaygroundFailureKind.InvalidResponse, message));

    internal static string ReadString(JsonNode? value, string fallback = "") => value is JsonValue v &&
        v.TryGetValue<string>(out var text)
        ? text
        : fallback;

    internal static bool ReadBoolean(JsonNode? value) => value is JsonValue v && v.TryGetValue<bool>(out bool answer)
        && answer;

    internal static long? ReadInteger(JsonNode? value) => value is JsonValue v && v.TryGetValue<long>(out long answer) &&
        answer >= 0
        ? answer
        : null;

    internal static int? ReadCount(JsonNode? value) => ReadInteger(value) is { } count && count <= int.MaxValue
        ? (int)count
        : null;

    internal static bool SafePublicUrl(string url, out string normalized)
    {
        normalized = "";
        if (!PlaygroundEndpointPolicy.SafePublicUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        normalized = uri.AbsoluteUri;
        return true;
    }
}
