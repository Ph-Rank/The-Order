using System.Text.Json.Nodes;
using TheOrder.Application.Playground;
using static TheOrder.Infrastructure.PlaygroundProviders.ProviderJson;

namespace TheOrder.Infrastructure.PlaygroundProviders;

internal sealed partial class NativePlaygroundProvider
{
    private (string Wire, string Path) Protocol => Kind switch
    {
        PlaygroundProviderKind.Gemini => ("gemini-interactions", "interactions"),
        PlaygroundProviderKind.Claude => ("claude-messages", "messages"),
        _ => ("responses", "responses")
    };

    private (JsonObject Body, ProviderHistory History) BuildRequest(PlaygroundProviderRequest request)
    {
        string endpoint = OfficialEndpoint(request.Endpoint);
        string model = string.IsNullOrWhiteSpace(request.Model) ? "" : CleanModel(request.Model);
        if (request.Provider != Kind) throw Invalid("请求的服务商与连接不一致。");
        if (model.Length == 0) throw InvalidModel();
        var capabilities = ModelCapabilities(model);
        var history = new ProviderHistory(request, Protocol.Wire, endpoint, model, capabilities);
        var wireItems = history.WireItems();
        bool research = request.Phase == PlaygroundPhase.PublicResearch;
        var body = new JsonObject
        {
            ["model"] = model,
            ["stream"] = Kind == PlaygroundProviderKind.ChatGPT || !research
        };
        int maximum = Math.Clamp(request.MaximumOutputTokens, 64, 65536);
        if (capabilities.MaximumOutputTokens is { } modelMaximum)
            maximum = Math.Min(maximum, modelMaximum);
        var tools = research ? HostedSearch(capabilities) : history.Exchange.Definitions();
        if (Kind == PlaygroundProviderKind.Gemini)
        {
            body["input"] = wireItems;
            body["system_instruction"] = request.Instructions;
            body["store"] = false;
            body["generation_config"] = new JsonObject { ["max_output_tokens"] = maximum };
        }
        else if (Kind == PlaygroundProviderKind.Claude)
        {
            body["messages"] = wireItems;
            body["system"] = request.Instructions;
            body["max_tokens"] = maximum;
        }
        else
        {
            body["input"] = wireItems;
            body["instructions"] = request.Instructions;
            if (Kind != PlaygroundProviderKind.ChatGPT) body["max_output_tokens"] = maximum;
            if (Kind != PlaygroundProviderKind.DeepSeek) body["store"] = false;
            if (Kind is PlaygroundProviderKind.OpenAI or PlaygroundProviderKind.ChatGPT)
            {
                if (research)
                    body["include"] = new JsonArray("web_search_call.action.sources");
                else if (capabilities.Tools && tools.Count > 0)
                    body["include"] = new JsonArray("reasoning.encrypted_content");
            }
        }
        if (tools.Count > 0)
            body["tools"] = tools;
        // Advanced parameters are only sent after model-specific verification.
        // Unknown/model-enumeration-only IDs remain usable for basic chat.
        string? effort = request.ReasoningEffort ?? capabilities.PreferredEffort();
        if (capabilities.SupportsEffort(effort))
        {
            if (Kind == PlaygroundProviderKind.Gemini)
                body["generation_config"]!["thinking_level"] = effort;
            else if (Kind == PlaygroundProviderKind.Claude)
            {
                body["thinking"] = new JsonObject { ["type"] = "adaptive" };
                body["output_config"] = new JsonObject { ["effort"] = effort };
            }
            else if (Kind is PlaygroundProviderKind.OpenAI or PlaygroundProviderKind.ChatGPT or
                PlaygroundProviderKind.DeepSeek or PlaygroundProviderKind.Grok)
                body["reasoning"] = new JsonObject { ["effort"] = effort };
        }
        return (body, history);
    }

    private JsonArray HostedSearch(PlaygroundCapabilities capabilities)
    {
        if (!capabilities.Search)
            throw new PlaygroundProviderException(new(PlaygroundFailureKind.Unsupported,
                "此模型的联网能力尚未核实，可更换已支持模型。"));
        return new JsonArray(Kind switch
        {
            PlaygroundProviderKind.Gemini => new JsonObject { ["type"] = "google_search" },
            PlaygroundProviderKind.Claude => new JsonObject { ["type"] = "web_search_20250305", ["name"] = "web_search" },
            PlaygroundProviderKind.Grok => new JsonObject { ["type"] = "web_search", ["enable_image_search"] = false },
            _ => new JsonObject { ["type"] = "web_search" }
        });
    }
}
