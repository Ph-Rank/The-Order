using System.Text.Json;
using System.Text.Json.Nodes;

namespace TheOrder.Application.Playground;

internal static class PlaygroundNativeBudget
{
    internal const int MaximumTapeCharacters = 2 * 1024 * 1024;

    internal static long ToolDefinitionCharacters(ImmutableArray<PlaygroundToolDefinition> tools)
        => tools.Sum(t => (long)t.Name.Length + t.Description.Length + t.ParametersJson.Length);

    internal static void CheckRequestBudget(PlaygroundTurn turn, PlaygroundProviderRequest request)
    {
        // Images are native input blocks with a separate byte/count budget;
        // base64 is neither prose nor an estimate of visual-token usage.
        PlaygroundAttachmentRules.Validate(request.Messages.SelectMany(m => m.Attachments).ToImmutableArray());
        // This is readable character capacity, not tokens. The bounded native
        // envelope replaces its already-contained messages; JSON escapes and
        // typed opaque signatures do not masquerade as readable prose.
        long characters = request.Instructions.Length
            + (request.Continuation is { } continuation
                ? NativeEnvelopeCharacters(continuation.Data)
                : (request.ConversationTape is { } tape
                    ? NativeEnvelopeCharacters(tape.Data)
                    : 0L) + request.Messages.Sum(m => (long)m.Text.Length))
            + request.ToolResults.Sum(m => (long)m.Text.Length)
            + ToolDefinitionCharacters(request.Tools);
        if (characters > turn.Settings.MaximumContextCharacters)
            throw new PlaygroundProviderException(new(PlaygroundFailureKind.Unsupported,
                "本轮上下文超过设定的字符预算，已停止，未继续发送模型请求。请缩小问题或提高上下文预算。"));
    }

    // A private envelope has its own raw capacity limit. Its escaped JSON and
    // opaque protocol signatures are not readable conversation text or tokens.
    // Never parse a message/result/arguments STRING as a second JSON document:
    // a document containing {"signature":"..."} is still fully counted text.
    internal static long NativeEnvelopeCharacters(string data)
    {
        if (data.Length > MaximumTapeCharacters)
            throw new PlaygroundProviderException(new(PlaygroundFailureKind.Unsupported,
                "原生续接状态超过内存容量，已停止且未自动重发。"));
        try
        {
            using var document = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 48 });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return LiteralCharacters(document.RootElement);
            long count = 0;
            foreach (var property in document.RootElement.EnumerateObject())
                count += property.Name.Length + (property.Name == "items" &&
                    property.Value.ValueKind == JsonValueKind.Array
                    ? ProtocolCharacters(property.Value) : LiteralCharacters(property.Value));
            return count;
        }
        catch (JsonException)
        {
            return data.Length;
        }
    }

    private static long LiteralCharacters(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!.Length,
        JsonValueKind.Array => value.EnumerateArray().Sum(LiteralCharacters),
        JsonValueKind.Object => value.EnumerateObject().Sum(p => (long)p.Name.Length + LiteralCharacters(p.Value)),
        JsonValueKind.Null or JsonValueKind.Undefined => 0,
        _ => value.GetRawText().Length
    };

    private static long ProtocolCharacters(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
            return value.EnumerateArray().Sum(ProtocolCharacters);
        if (value.ValueKind != JsonValueKind.Object) return LiteralCharacters(value);
        string type = value.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
            ? t.GetString()!
            : "";
        string role = value.TryGetProperty("role", out var r) && r.ValueKind == JsonValueKind.String
            ? r.GetString()!
            : "";
        bool reasoning = type is "thought" or "thinking" or "redacted_thinking" or "reasoning";
        bool signed = reasoning || type is "function_call" or "model_output" or "text" or "output_text";
        bool contents = reasoning || type is "message" or "model_output" or "user_input" ||
            role is "assistant" or "model" or "user";
        long count = 0;
        foreach (var property in value.EnumerateObject())
        {
            count += property.Name.Length;
            if (property.Value.ValueKind == JsonValueKind.String
                && (signed && (property.Name is "signature" or "thought_signature")
                    || reasoning && property.Name == "encrypted_content"))
                continue;
            count += contents && (property.Name is "content" or "summary") &&
                property.Value.ValueKind == JsonValueKind.Array
                ? ProtocolCharacters(property.Value) : LiteralCharacters(property.Value);
        }
        return count;
    }

    internal static bool NativeWebState(string data)
    {
        try
        {
            return HasWeb(JsonNode.Parse(data, documentOptions: new() { MaxDepth = 48 }));
        }
        // The continuation contract is opaque for test/custom providers. Known
        // native adapters validate their own JSON envelope before any request.
        catch (JsonException)
        {
            return false;
        }
        static bool HasWeb(JsonNode? value)
        {
            if (value is JsonArray array) return array.Any(HasWeb);
            if (value is not JsonObject item) return false;
            string type = item["type"]?.GetValueKind() == JsonValueKind.String ? item["type"]!.GetValue<string>() : "";
            string name = item["name"]?.GetValueKind() == JsonValueKind.String ? item["name"]!.GetValue<string>() : "";
            if (type is "web_search_call" or "google_search_call" or "google_search_result" or "web_search_tool_result"
                || (type is "function_call" or "tool_use" or "server_tool_use")
                    && (name is "public_search" or "public_fetch" or "web_search"))
                return true;
            return item.Any(field => HasWeb(field.Value));
        }
    }
}
