using System.Text;
using System.Text.Json.Nodes;
using TheOrder.Application.Playground;
using static TheOrder.Infrastructure.PlaygroundProviders.ProviderFailures;
using static TheOrder.Infrastructure.PlaygroundProviders.ProviderJson;

namespace TheOrder.Infrastructure.PlaygroundProviders;

// Parse a single response. This type has no request, connection or local
// tool permissions. A completed response still has to pass ToolExchange.
internal sealed class ProviderRound(PlaygroundProviderKind provider, int maximumOutputTokens)
{
    private readonly StringBuilder text = new();

    private sealed class Step(JsonObject value)
    {
        public JsonObject Value => value;
        public StringBuilder? Arguments;
        public bool Closed;
    }

    private readonly SortedDictionary<int, Step> steps = [];
    private readonly Dictionary<(JsonObject Part, string Field), StringBuilder> fields = [];
    private bool geminiStreaming;
    private JsonNode? geminiLegacyTerminal;
    private readonly ProviderUsage usage = new(provider);

    private readonly ProviderCitations citations = new(provider);
    private readonly Dictionary<long, string> sequence = [];
    private readonly HashSet<string> suggestions = new(StringComparer.Ordinal);

    public bool Terminal { get; private set; }
    public bool HostedSearch { get; private set; }
    public bool Refused { get; private set; }
    public string StopReason { get; private set; } = provider == PlaygroundProviderKind.Claude ? "" : "end_turn";
    public bool Truncated => StopReason is "max_tokens" or "model_context_window_exceeded";
    public PlaygroundFailure? Failure { get; private set; }
    public PlaygroundUsage? Usage => usage.Total;
    public JsonArray Output { get; private set; } = [];
    public string Text => text.ToString();
    public string? SearchSuggestionsHtml { get; private set; }

    public bool HasUnclosedTool =>
        (provider == PlaygroundProviderKind.Claude || provider == PlaygroundProviderKind.Gemini && geminiStreaming)
        && steps.Values.Any(step => !step.Closed && ReadString(step.Value["type"]) is "function_call" or "tool_use");

    private PlaygroundProviderEvent TextEvent(string delta)
    {
        if (text.Length + delta.Length > Math.Clamp(maximumOutputTokens, 64, 65536) * 16L)
            throw Invalid("本轮输出超过安全上限。");
        text.Append(delta);
        return new(PlaygroundProviderEventKind.Text) { Text = delta };
    }

    public IEnumerable<PlaygroundProviderEvent> Apply(JsonNode json)
    {
        string type = ReadString(json[provider == PlaygroundProviderKind.Gemini ? "event_type" : "type"]);
        if (json["sequence_number"] is JsonValue s && s.TryGetValue<long>(out long number))
        {
            string value = json.ToJsonString();
            if (sequence.TryGetValue(number, out string? prior))
            {
                if (prior != value) throw Invalid("回复事件序号冲突。");
                return [];
            }
            if (sequence.Count >= 100000) throw Invalid();
            sequence[number] = value;
        }
        if (Terminal) return [];
        if (type == "error" || type == "response.failed")
        {
            usage.ReadEnvelope(json["response"] ?? json);
            var error = json["error"] ?? json["response"]?["error"];
            Failure = provider == PlaygroundProviderKind.ChatGPT ? ChatGptFailure(StructuredErrorCode(error))
                : new(StructuredErrorKind(error) ?? PlaygroundFailureKind.Network, "服务商在生成过程中返回错误；未自动重发请求。");
            Terminal = true;
            return [];
        }
        return provider switch
        {
            PlaygroundProviderKind.Claude => ClaudeEvent(type, json),
            PlaygroundProviderKind.Gemini => GeminiEvent(type, json),
            _ => ResponsesEvent(type, json)
        };
    }

    private IEnumerable<PlaygroundProviderEvent> ClaudeEvent(string type, JsonNode json)
    {
        if (type == "message_start")
            usage.ReadEnvelope(json["message"]);
        else if (type == "content_block_start")
        {
            var block = BeginStep(json, "content_block");
            string blockType = ReadString(block["type"]);
            if (blockType == "server_tool_use")
            {
                HostedSearch = true;
                yield return Activity();
            }
            if (blockType == "text" && ReadString(block["text"]) is { Length: > 0 } initial)
                yield return TextEvent(initial);
            SearchData(block);
        }
        else if (type == "content_block_delta")
        {
            var step = OpenStep(Index(json));
            var block = step.Value;
            var delta = json["delta"] ?? throw Invalid();
            switch (ReadString(delta["type"]))
            {
                case "text_delta":
                    if (ReadString(block["type"]) != "text") throw Invalid("服务商正文分片与内容块类型不符。");
                    string value = ReadString(delta["text"]);
                    AppendField(block, "text", value);
                    yield return TextEvent(value);
                    break;
                case "input_json_delta":
                    AppendArguments(step, ReadString(delta["partial_json"]));
                    break;
                case "citations_delta":
                    if (delta["citation"] is JsonObject citation)
                        citations.Add(citation);
                    break;
                case "signature_delta":
                    AppendField(block, "signature", ReadString(delta["signature"]));
                    break;
                case "thinking_delta":
                    AppendField(block, "thinking", ReadString(delta["thinking"]));
                    break;
            }
        }
        else if (type == "content_block_stop")
        {
            CloseStep(Index(json), "input");
        }
        else if (type == "message_delta")
        {
            StopReason = ReadString(json["delta"]?["stop_reason"], StopReason);
            usage.Merge(json["usage"]);
            if (ReadString(json["delta"]?["stop_details"]?["type"]) == "refusal" || StopReason == "refusal")
                Refused = true;
        }
        else if (type == "message_stop")
        {
            Terminal = true;
            Output = new(new JsonObject { ["role"] = "assistant", ["content"] = FinishSteps() });
            CheckClaudeStop();
            CollectOutputCitations();
        }
    }

    private static bool GeminiTerminal(string status) =>
        status is "completed" or "requires_action" or "incomplete" or "failed" or "cancelled" or
            "requires_continuation";

    private IEnumerable<PlaygroundProviderEvent> GeminiEvent(string type, JsonNode json)
    {
        geminiStreaming = true;
        if (geminiLegacyTerminal is not null && type.StartsWith("step.", StringComparison.Ordinal))
            throw Invalid("服务商在完成状态之后继续改变回复步骤。");
        if (type == "step.start")
        {
            var step = BeginStep(json, "step");
            if (ReadString(step["type"]) == "model_output")
                foreach (string initial in TextParts(step))
                    if (initial.Length > 0) yield return TextEvent(initial);
            SearchData(step);
        }
        else if (type == "step.delta")
        {
            var current = OpenStep(Index(json));
            var step = current.Value;
            var delta = json["delta"] ?? throw Invalid();
            string deltaType = ReadString(delta["type"]);
            if (deltaType == "arguments_delta")
                AppendArguments(current, ReadString(delta["arguments"]));
            else if (deltaType is "text" or "text_annotation_delta" && ReadString(step["type"]) == "model_output")
            {
                if (AppendGeminiText(step, delta, deltaType == "text") is { } appended)
                    yield return appended;
            }
            else if (deltaType == "thought_summary" && ReadString(step["type"]) == "thought")
            {
                // A summary delta adds a content item. Preserve the
                // native summary hierarchy for stateless replay.
                if (delta["content"] is { } summary) ArrayField(step, "summary").Add(summary.DeepClone());
            }
            else
            {
                foreach (var field in delta.AsObject())
                    if (field.Key != "type") step[field.Key] = field.Value?.DeepClone();
                SearchData(step);
            }
        }
        else if (type == "step.stop")
        {
            CloseStep(Index(json), "arguments");
            usage.Merge(json["usage"]);
        }
        else if (type == "interaction.created")
            usage.ReadEnvelope(json["interaction"]);
        else if (type is "interaction.status_update" or "interaction.completed")
        {
            // GA emits a typed completion carrying a partial Interaction,
            // without steps. Older servers used the status-update event.
            // Neither EOF nor the trailing [DONE] is a success signal.
            var interaction = type == "interaction.completed"
                ? json["interaction"] ?? throw Invalid("服务商终态缺少 interaction 数据。")
                : json;
            string status = ReadString(interaction["status"]);
            usage.ReadEnvelope(interaction);
            if (GeminiTerminal(status))
            {
                if (type == "interaction.completed")
                    foreach (var ev in Final(interaction)) yield return ev;
                else
                {
                    // GA can emit a status update before its typed final
                    // event. Keep reading for the final usage and steps.
                    // A normal EOF with an explicit older terminal is
                    // the sole fallback for legacy-server compatibility.
                    if (geminiLegacyTerminal is not null && ReadString(geminiLegacyTerminal["status"]) != status)
                        throw Invalid("服务商完成状态互相冲突。");
                    geminiLegacyTerminal = interaction.DeepClone();
                }
            }
            else if (type == "interaction.completed") throw Invalid("服务商终态缺少有效完成状态。");
        }
    }

    private PlaygroundProviderEvent? AppendGeminiText(JsonObject step, JsonNode delta, bool hasText)
    {
        // Both kinds annotate a text part, never the step root. A standalone
        // annotation cannot select among multiple text parts unambiguously.
        var annotations = delta["annotations"] as JsonArray;
        if (!hasText && annotations is null) return null;
        var content = ArrayField(step, "content");
        var part = content.Count > 0 ? content[^1] as JsonObject : null;
        if (part is null || ReadString(part["type"]) != "text")
        {
            part = new() { ["type"] = "text", ["text"] = "" };
            content.Add(part);
        }
        if (annotations is not null)
        {
            var existing = ArrayField(part, "annotations");
            bool ambiguous = !hasText && content.Count(p => ReadString(p?["type"]) == "text") != 1;
            foreach (var annotation in annotations)
            {
                if (ambiguous && annotation is JsonObject source)
                    citations.MarkAmbiguous(source);
                existing.Add(annotation?.DeepClone());
            }
        }
        if (!hasText) return null;
        string value = ReadString(delta["text"]);
        AppendField(part, "text", value);
        return TextEvent(value);
    }

    private IEnumerable<PlaygroundProviderEvent> ResponsesEvent(string type, JsonNode json)
    {
        // OpenAI, xAI and DeepSeek use Responses events, but request fields,
        // feature admission and model capabilities remain provider-specific.
        if (type == "response.output_item.added")
        {
            int index = Index(json, "output_index");
            var item = json["item"]?.DeepClone() as JsonObject ?? throw Invalid();
            steps[index] = new(item);
            SearchData(item);
        }
        else if (type == "response.output_text.delta")
            yield return TextEvent(ReadString(json["delta"]));
        else if (type == "response.function_call_arguments.delta")
            AppendArguments(OpenStep(Index(json, "output_index")), ReadString(json["delta"]));
        else if (type == "response.function_call_arguments.done")
            OpenStep(Index(json, "output_index")).Value["arguments"] = ReadString(json["arguments"]);
        else if (type == "response.output_item.done")
        {
            int index = Index(json, "output_index");
            if (json["item"] is JsonObject item)
            {
                steps[index] = new(item.DeepClone().AsObject());
                SearchData(item);
            }
        }
        else if (type == "response.output_text.annotation.added" && json["annotation"] is JsonObject annotation)
            citations.Add(annotation);
        else if (type == "response.refusal.delta")
            Refused = true;
        else if (type.StartsWith("response.web_search_call.", StringComparison.Ordinal))
        {
            HostedSearch = true;
            yield return Activity();
        }
        else if (type is "response.completed" or "response.incomplete")
        {
            var result = json["response"] ?? throw Invalid();
            if (provider == PlaygroundProviderKind.ChatGPT &&
                ReadString(result["status"]) != type["response.".Length..])
                throw Invalid("回复结束事件与响应状态不一致。");
            foreach (var ev in Final(result)) yield return ev;
        }
    }

    private static JsonArray ArrayField(JsonObject owner, string name)
    {
        if (owner[name] is JsonArray values) return values;
        values = [];
        owner[name] = values;
        return values;
    }

    private JsonObject BeginStep(JsonNode json, string field)
    {
        var step = json[field]?.DeepClone() as JsonObject ?? throw Invalid();
        if (!steps.TryAdd(Index(json), new(step))) throw Invalid("服务商重复开始同一内容块。");
        return step;
    }

    private Step OpenStep(int index) => steps.TryGetValue(index, out var step) && !step.Closed
        ? step
        : throw Invalid();

    private void CloseStep(int index, string field)
    {
        var step = OpenStep(index);
        step.Closed = true;
        if (step.Arguments is { Length: > 0 } input)
            step.Value[field] = JsonNode.Parse(input.ToString(),
                documentOptions: new() { MaxDepth = 24 }) as JsonObject
                ?? throw Invalid("工具参数不是完整 JSON 对象。");
        step.Arguments = null;
    }

    private void AppendArguments(Step step, string value)
    {
        string kind = ReadString(step.Value["type"]);
        if (provider == PlaygroundProviderKind.Claude
            ? kind is not ("tool_use" or "server_tool_use")
            : kind != "function_call")
            throw Invalid();
        var buffer = step.Arguments ??= new();
        if (buffer.Length + value.Length > 32000) throw Invalid("工具参数超过限制。");
        buffer.Append(value);
    }

    // Key by actual native part, not step index. One Gemini step may have
    // multiple parts. Do not copy the entire previous prefix on every delta.
    private void AppendField(JsonObject part, string name, string delta)
    {
        if (!fields.TryGetValue((part, name), out var buffer))
            fields[(part, name)] = buffer = new(ReadString(part[name]));
        buffer.Append(delta);
    }

    private JsonArray FinishSteps()
    {
        foreach (var ((part, key), buffer) in fields) part[key] = buffer.ToString();
        fields.Clear();
        return new(steps.Values.Select(s => s.Value).ToArray());
    }

    private void CheckClaudeStop()
    {
        if (StopReason == "pause_turn")
            Failure = new(PlaygroundFailureKind.InvalidResponse, "服务端检索暂停，未自动继续发送计费请求。");
        else if (StopReason is not ("end_turn" or "stop_sequence" or "tool_use" or "max_tokens" or
            "refusal" or "model_context_window_exceeded"))
            Failure = new(PlaygroundFailureKind.InvalidResponse, "服务商未确认本轮的结束原因，已保留收到的部分回复。");
    }

    public IEnumerable<PlaygroundProviderEvent> CompleteLegacyGeminiStream()
    {
        if (!Terminal && provider == PlaygroundProviderKind.Gemini && geminiLegacyTerminal is { } legacy)
            foreach (var ev in Final(legacy)) yield return ev;
    }

    public IEnumerable<PlaygroundProviderEvent> Final(JsonNode root)
    {
        if (root["error"] is not null)
        {
            usage.ReadEnvelope(root);
            Failure = provider == PlaygroundProviderKind.ChatGPT
                ? ChatGptFailure(StructuredErrorCode(root["error"]))
                : new(PlaygroundFailureKind.InvalidResponse, "服务商未完成本次回复。");
            Terminal = true;
            yield break;
        }
        switch (provider)
        {
            case PlaygroundProviderKind.Claude: FinishClaude(root); break;
            case PlaygroundProviderKind.Gemini: FinishGemini(root); break;
            default: FinishResponses(root); break;
        }
        usage.ReadEnvelope(root);
        usage.CountCompletedSearches(Output);
        CollectOutputCitations();
        string full = string.Concat(Output.SelectMany(TextParts));
        string current = text.ToString();
        if (full.Length > 0 && full != current)
        {
            if (!full.StartsWith(current, StringComparison.Ordinal)) throw Invalid("流式正文与服务商最终正文不一致。");
            yield return TextEvent(full[current.Length..]);
        }
    }

    private void FinishClaude(JsonNode root)
    {
        var content = root["content"] as JsonArray ?? throw Invalid();
        Output = new(new JsonObject { ["role"] = "assistant", ["content"] = content.DeepClone() });
        StopReason = ReadString(root["stop_reason"]);
        Terminal = true;
        if (ReadString(root["stop_details"]?["type"]) == "refusal" || StopReason == "refusal")
            Refused = true;
        CheckClaudeStop();
        foreach (var part in content) SearchData(part);
    }

    private void FinishGemini(JsonNode root)
    {
        string status = ReadString(root["status"]);
        Terminal = GeminiTerminal(status);
        StopReason = status == "incomplete"
            ? "max_tokens"
            : status == "requires_action" ? "tool_calls" : "end_turn";
        if (status is "failed" or "cancelled" or "requires_continuation")
            Failure = new(status == "cancelled"
                ? PlaygroundFailureKind.Cancelled
                : PlaygroundFailureKind.InvalidResponse, "服务商未完成本次回复；未自动续发请求。");
        Output = root["steps"] as JsonArray ?? (geminiStreaming ? FinishSteps() : throw Invalid());
        foreach (var step in Output) SearchData(step);
    }

    private void FinishResponses(JsonNode root)
    {
        string status = ReadString(root["status"]);
        Terminal = status is "completed" or "incomplete";
        StopReason = status == "incomplete" ? "max_tokens" : "end_turn";
        if (provider == PlaygroundProviderKind.ChatGPT && status == "incomplete")
            Failure = new(PlaygroundFailureKind.InvalidResponse, "ChatGPT 回复未完整完成，已保留收到的正文；未自动重发请求。");
        Output = root["output"] as JsonArray ?? (Terminal
            ? FinishSteps()
            : new JsonArray(steps.Values.Select(s => s.Value.DeepClone()).ToArray()));
        foreach (var item in Output) SearchData(item);
    }

    private void SearchData(JsonNode? value)
    {
        string type = ReadString(value?["type"]);
        if (type is "web_search_call" or "google_search_call" || type == "server_tool_use" &&
            ReadString(value?["name"]) == "web_search")
            HostedSearch = true;
        if (type == "web_search_call" && ReadString(value?["status"]) is "failed" or "cancelled" or "incomplete")
            Failure = new(PlaygroundFailureKind.Network, "服务商检索未完成；未将本次答复标记为已核实。", true);
        if (type == "web_search_tool_result")
        {
            if (value?["content"] is JsonObject error && ReadString(error["type"]) == "web_search_tool_result_error")
                Failure = new(PlaygroundFailureKind.Network, "服务商检索失败；未将本次答复标记为已核实。", true);
        }
        if (type == "google_search_result")
        {
            HostedSearch = true;
            if (ReadBoolean(value?["is_error"]))
                Failure = new(PlaygroundFailureKind.Network, "Google 检索未完成；未将本次答复标记为已核实。", true);
            // Current Interactions schema carries search_suggestions on the
            // result step itself. Keep the optional result-level form too.
            AddSearchSuggestions(ReadString(value?["search_suggestions"]));
            if (value?["result"] is JsonArray results)
                foreach (var result in results)
                {
                    AddSearchSuggestions(ReadString(result?["search_suggestions"]));
                    if (result is JsonObject source) citations.Add(source);
                }
        }
        if (type == "web_search_call" && value?["action"]?["sources"] is JsonArray searched)
            foreach (var source in searched.OfType<JsonObject>())
                citations.Add(source);
    }

    private void AddSearchSuggestions(string html)
    {
        if (html.Length > 128000) throw Invalid();
        if (html.Length > 0 && suggestions.Add(html))
        {
            SearchSuggestionsHtml = SearchSuggestionsHtml is null ? html : SearchSuggestionsHtml + "\n" + html;
            if (SearchSuggestionsHtml.Length > 128000) throw Invalid();
        }
    }

    private void CollectOutputCitations()
    {
        int offset = 0;
        foreach (var item in Output)
        {
            if (item?["content"] is not JsonArray content) continue;
            foreach (var part in content)
            {
                string type = ReadString(part?["type"]);
                if (type == "refusal") Refused = true;
                if (type is not ("text" or "output_text")) continue;
                string value = ReadString(part!["text"]);
                citations.AddPart(part.AsObject(), value, offset);
                offset += value.Length;
            }
        }
    }

    public ImmutableArray<PlaygroundSource> Sources() => citations.Build(text);

    private static int Index(JsonNode json, string field = "index") => ReadCount(json[field]) is { } index && index >= 0
        ? index
        : throw Invalid();

    private static IEnumerable<string> TextParts(JsonNode? item)
    {
        if (item?["content"] is JsonArray parts)
            foreach (var part in parts)
                if (ReadString(part?["type"]) is "text" or "output_text") yield return ReadString(part?["text"]);
    }

    private static PlaygroundProviderEvent Activity() =>
        new(PlaygroundProviderEventKind.Activity) { Text = "搜索公开资料" };
}
