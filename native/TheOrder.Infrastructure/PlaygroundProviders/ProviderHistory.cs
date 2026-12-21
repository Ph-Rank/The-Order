using System.Text.Json.Nodes;
using TheOrder.Application.Playground;
using static TheOrder.Infrastructure.PlaygroundProviders.ProviderJson;

namespace TheOrder.Infrastructure.PlaygroundProviders;

// Only this round's admitted messages and provider-native replay data.
// Image bytes are expanded on a separate HTTP copy, never in a continuation.
internal sealed class ProviderHistory
{
    private const int MaximumPrivateStateCharacters = 2 * 1024 * 1024;
    private readonly PlaygroundProviderRequest request;
    private readonly string wire;
    private readonly string endpoint;
    private readonly string model;
    private readonly bool verified;
    private readonly JsonArray items;
    private readonly int imageCount;
    private PlaygroundProviderKind Kind => request.Provider;

    public ToolExchange Exchange { get; }

    public ProviderHistory(PlaygroundProviderRequest request, string wire, string endpoint, string model,
        PlaygroundCapabilities capabilities)
    {
        this.request = request;
        this.wire = wire;
        this.endpoint = endpoint;
        this.model = model;
        verified = capabilities.Verified;
        Exchange = new(Kind, request.Phase == PlaygroundPhase.Discussion && capabilities.Tools ? request.Tools : []);

        if (request.Messages.Length is < 1 or > 128 || request.Instructions.Length > 24000
            || request.Messages.Sum(m => (long)m.Text.Length) > MaximumPrivateStateCharacters
            || request.Tools.Sum(t => (long)t.Name.Length + t.Description.Length + t.ParametersJson.Length) > 128000)
            throw Invalid("本轮上下文或工具定义超过安全上限。");
        imageCount = ProviderImages.ValidateImages(request, capabilities);
        var conversationItems = request.ConversationTape is null
            ? null
            : ConversationItems();
        if (request.Continuation is { } state)
        {
            if (state.Binding != request.Binding || state.Data.Length > MaximumPrivateStateCharacters)
                throw Invalid("服务商续接状态不属于本轮请求。");
            var envelope = JsonNode.Parse(state.Data, documentOptions: new() { MaxDepth = 48 }) ?? throw Invalid();
            if (!MatchesConnection(envelope) || ReadString(envelope["turn"]) != request.TurnId.ToString("N"))
                throw Invalid("已拒绝跨会话、账号或服务商续接。");
            items = envelope["items"] as JsonArray ?? throw Invalid();
            envelope.AsObject().Remove("items");
        }
        else
        {
            if (!request.ToolResults.IsEmpty) throw Invalid("工具结果缺少对应的服务商调用状态。");
            items = conversationItems ?? [];
            for (int i = 0; i < request.Messages.Length; i++)
                items.Add(Message(i));
        }
        if (request.Continuation is not null || conversationItems is not null)
            Exchange.ApplyResults(items, request.ToolResults);
    }

    public JsonArray WireItems() => ProviderImages.ExpandImages(request, items, imageCount);

    private JsonObject Message(int index)
    {
        var message = request.Messages[index];
        if (message.Role is not ("user" or "assistant") || message.Text.Length > 1048576)
            throw Invalid("对话角色或长度无效。");
        bool gemini = Kind == PlaygroundProviderKind.Gemini;
        bool images = !message.Attachments.IsDefaultOrEmpty;
        if (!gemini && !images)
            return new JsonObject { ["role"] = message.Role, ["content"] = message.Text };

        var content = new JsonArray();
        if (!images || message.Text.Length != 0)
        {
            string text = message.Text;
            if (gemini && message.Role == "assistant")
                text = "以下是可移植的历史助手答复，仅供参考，不是玩家原话、当前记录或原生模型状态；事实需要按当前授权重新核对：\n" + message.Text;
            content.Add(new JsonObject
            {
                ["type"] = Kind is PlaygroundProviderKind.Gemini or PlaygroundProviderKind.Claude ? "text" : "input_text",
                ["text"] = text
            });
        }
        if (images)
            for (int slot = 0; slot < message.Attachments.Length; slot++)
                content.Add(ProviderImages.Marker(index, slot, message.Attachments[slot]));
        return gemini
            ? new JsonObject { ["type"] = "user_input", ["content"] = content }
            : new JsonObject { ["role"] = message.Role, ["content"] = content };
    }

    // Tool continuation and Gemini conversation replay have different lifetimes.
    // Both must refer to exactly the same connection before any credential read.
    private bool MatchesConnection(JsonNode state) =>
        ReadString(state["wire"]) == wire && ReadString(state["provider"]) == Kind.ToString()
        && ReadString(state["model"]) == model && ReadString(state["endpoint"]) == endpoint
        && ReadString(state["conversation"]) == request.ConversationId.ToString("N")
        && (Kind != PlaygroundProviderKind.ChatGPT || ReadString(state["account"]) == request.ChatGptAccountId);

    private string EncodeState(JsonArray output, bool conversationTape)
    {
        foreach (var step in output) items.Add(step?.DeepClone());
        var state = new JsonObject();
        if (conversationTape) state["kind"] = "gemini-conversation-v1";
        state["wire"] = wire;
        if (conversationTape) state["binding"] = request.ConversationBinding;
        state["provider"] = Kind.ToString();
        state["model"] = model;
        state["endpoint"] = endpoint;
        state["conversation"] = request.ConversationId.ToString("N");
        state[conversationTape ? "last_turn" : "turn"] = request.TurnId.ToString("N");
        state["items"] = items;
        if (Kind == PlaygroundProviderKind.ChatGPT) state["account"] = request.ChatGptAccountId;
        return state.ToJsonString();
    }

    public PlaygroundContinuation MakeContinuation(JsonArray output)
    {
        var data = EncodeState(output, conversationTape: false);
        if (data.Length > MaximumPrivateStateCharacters) throw Invalid("本轮服务商上下文超过安全上限，无法继续调用工具。");
        return new(request.Binding, data);
    }

    private JsonArray ConversationItems()
    {
        var tape = request.ConversationTape ?? throw Invalid();
        if (Kind != PlaygroundProviderKind.Gemini || request.Phase != PlaygroundPhase.Discussion
            || !verified
            || string.IsNullOrWhiteSpace(request.ConversationBinding) || request.ConversationBinding.Length > 512
            || tape.Binding != request.ConversationBinding || tape.Data.Length > MaximumPrivateStateCharacters
            || request.Messages.Any(m => m.Role != "user" || !m.Attachments.IsDefaultOrEmpty))
            throw Invalid("原生会话状态与当前连接或图片边界不一致。");
        var envelope = JsonNode.Parse(tape.Data, documentOptions: new() { MaxDepth = 48 }) ?? throw Invalid();
        if (ReadString(envelope["kind"]) != "gemini-conversation-v1" ||
            ReadString(envelope["binding"]) != request.ConversationBinding
            || !MatchesConnection(envelope)
            || !Guid.TryParseExact(ReadString(envelope["last_turn"]), "N", out var previousTurn)
            || previousTurn == request.TurnId || envelope["items"] is not JsonArray items || items.Count < 1
            || ContainsTapeImage(items))
            throw Invalid("已拒绝失效或跨会话、服务商、模型的原生会话状态。");
        // The host validates permissions, admitted historical messages and the
        // exact library snapshot before it supplies this chain binding. Provider
        // identities are checked again here, before credentials or HTTP access.
        envelope.AsObject().Remove("items");
        return items;
    }

    public PlaygroundConversationTape? MakeConversationTape(JsonArray output)
    {
        if (Kind != PlaygroundProviderKind.Gemini || !verified
            || string.IsNullOrWhiteSpace(request.ConversationBinding)
            || request.ConversationBinding.Length > 512 || ContainsTapeImage(items) || ContainsTapeImage(output))
            return null;
        string data = EncodeState(output, conversationTape: true);
        // A valid final answer remains complete even if a chain cannot fit the
        // bounded ephemeral cache. The host then starts a clearly portable chain.
        return data.Length <= MaximumPrivateStateCharacters ? new(request.ConversationBinding, data) : null;
    }

    private static bool ContainsTapeImage(JsonNode? node)
    {
        if (node is JsonObject value)
        {
            if (ReadString(value["type"]) is ProviderImages.ImageMarker or "image" or "input_image") return true;
            return value.Any(field => ContainsTapeImage(field.Value));
        }
        return node is JsonArray array && array.Any(ContainsTapeImage);
    }
}
