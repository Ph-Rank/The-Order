using System.Text.Json.Nodes;
using TheOrder.Application.Playground;
using static TheOrder.Infrastructure.PlaygroundProviders.ProviderJson;

namespace TheOrder.Infrastructure.PlaygroundProviders;

// One round trip. Only the tool definitions actually offered to this model
// can become calls. Public search has no local tools, regardless of model.
internal sealed class ToolExchange(PlaygroundProviderKind kind, ImmutableArray<PlaygroundToolDefinition> allowed)
{
    private readonly (string CallId, string Call, string Result) protocol = kind switch
    {
        PlaygroundProviderKind.Gemini => ("id", "function_call", "function_result"),
        PlaygroundProviderKind.Claude => ("id", "tool_use", "tool_result"),
        _ => ("call_id", "function_call", "function_call_output")
    };

    public JsonArray Definitions()
    {
        var tools = new JsonArray();
        foreach (var tool in allowed)
        {
            if (tool.Name.Length is < 1 or > 64 ||
                tool.Name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
                || tool.Description.Length > 2000 || tool.ParametersJson.Length > 24000)
                throw Invalid("工具定义无效。");
            var schema = JsonNode.Parse(tool.ParametersJson,
                documentOptions: new() { MaxDepth = 24 }) as JsonObject ?? throw Invalid("工具参数必须为 JSON Schema 对象。");
            tools.Add(kind == PlaygroundProviderKind.Claude
                ? new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["input_schema"] = schema
                }
                : new JsonObject
                {
                    ["type"] = "function",
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["parameters"] = schema
                });
        }
        if (kind != PlaygroundProviderKind.ChatGPT || tools.Count == 0) return tools;
        return new JsonArray(new JsonObject
        {
            ["type"] = "namespace",
            ["name"] = "the_order",
            ["description"] = "The Order tools allowed for this conversation.",
            ["tools"] = tools
        });
    }

    // A single ledger for native history, host results and this response.
    // A null name is a consumed id: it cannot be answered or issued again.
    private Dictionary<string, string?>? calls;

    private IEnumerable<JsonNode?> Blocks(JsonArray items) => kind == PlaygroundProviderKind.Claude
        ? items.SelectMany(item => item?["content"] as JsonArray ?? Enumerable.Empty<JsonNode?>())
        : items;

    private string CompleteCall(string id, string? supplied)
    {
        if (calls is null || !calls.TryGetValue(id, out var name) || name is null ||
            supplied is not null && supplied != name)
            throw Invalid("工具结果与调用不匹配。");
        calls[id] = null;
        return name;
    }

    private string? Register(JsonNode? block, bool replay)
    {
        var type = ReadString(block?["type"]);
        if (type is "function_call" or "tool_use")
        {
            var id = ReadString(block?[protocol.CallId]);
            if (type != protocol.Call || id.Length is < 1 or > 200
                || !(calls ??= new(StringComparer.Ordinal)).TryAdd(id, ReadString(block?["name"])))
                throw Invalid("服务商工具调用类型或编号无效，或重复使用了工具编号。");
            return id;
        }
        if (type is "function_result" or "function_call_output" or "tool_result")
        {
            if (!replay || type != protocol.Result) throw Invalid("未接纳来自模型或其他协议的工具结果。");
            CompleteCall(ReadString(block?[type == "tool_result" ? "tool_use_id" : "call_id"]),
                type == "function_result" ? ReadString(block?["name"]) : null);
        }
        return null;
    }

    public void ApplyResults(JsonArray items, ImmutableArray<PlaygroundWireMessage> results)
    {
        if (results.Sum(m => (long)m.Text.Length) > 128000)
            throw Invalid("工具结果超过本轮容量限制。");
        foreach (var item in Blocks(items)) Register(item, replay: true);
        JsonArray? claudeResults = kind == PlaygroundProviderKind.Claude ? new() : null;
        foreach (var result in results)
        {
            if (result.Role != "tool" || result.ToolCallId is not { } call) throw Invalid();
            var name = CompleteCall(call, result.ToolName);
            if (kind == PlaygroundProviderKind.Claude)
                claudeResults!.Add(new JsonObject
                {
                    ["type"] = "tool_result",
                    ["tool_use_id"] = call,
                    ["content"] = result.Text
                });
            else if (kind == PlaygroundProviderKind.Gemini)
                items.Add(new JsonObject
                {
                    ["type"] = "function_result",
                    ["call_id"] = call,
                    ["name"] = name,
                    ["result"] = result.Text
                });
            else
                items.Add(new JsonObject
                {
                    ["type"] = "function_call_output",
                    ["call_id"] = call,
                    ["output"] = result.Text
                });
        }
        if (calls is not null && calls.Values.Any(name => name is not null))
            throw Invalid("工具结果不完整；未继续发送请求。");
        // Claude expects all results from a parallel tool round together in the
        // immediately following user message, rather than one message per tool.
        if (claudeResults is { Count: > 0 })
            items.Add(new JsonObject { ["role"] = "user", ["content"] = claudeResults });
    }

    public ImmutableArray<PlaygroundToolCall> ReadCalls(ProviderRound round)
    {
        if (round.HasUnclosedTool)
            throw Invalid("服务商工具步骤未完整结束，未执行半截工具调用。");
        var result = ImmutableArray.CreateBuilder<PlaygroundToolCall>();
        foreach (var call in Blocks(round.Output))
        {
            if (Register(call, replay: false) is not { } id) continue;
            var name = ReadString(call?["name"]);
            if (kind == PlaygroundProviderKind.ChatGPT && call?["namespace"] is not null &&
                ReadString(call["namespace"]) != "the_order")
                throw Invalid("ChatGPT 请求了本会话未授权的工具命名空间。");
            if (!allowed.Any(t => t.Name == name))
                throw Invalid("服务商请求了未授权或重复的工具调用。");
            string args = kind switch
            {
                PlaygroundProviderKind.Claude => call?["input"]?.ToJsonString() ?? "{}",
                PlaygroundProviderKind.Gemini => call?["arguments"]?.ToJsonString() ?? "{}",
                _ => ReadString(call?["arguments"])
            };
            if (args.Length > 32000 || JsonNode.Parse(args, documentOptions: new()
            {
                MaxDepth = 24,
                AllowDuplicateProperties = false
            }) is not JsonObject)
                throw Invalid("工具参数未完整返回或超过限制。");
            result.Add(new(id, name, args));
        }
        if (kind == PlaygroundProviderKind.Claude && (round.StopReason == "tool_use") != (result.Count > 0))
            throw Invalid("服务商的结束原因与本地工具调用不一致。");
        if (round.StopReason == "tool_calls" && result.Count == 0) throw Invalid("服务商要求续接，但没有返回完整工具调用。");
        return result.ToImmutable();
    }
}
