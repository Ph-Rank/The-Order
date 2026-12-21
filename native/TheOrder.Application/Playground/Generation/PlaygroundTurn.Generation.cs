using System.Diagnostics;
using static TheOrder.Application.Playground.PlaygroundNativeBudget;
using static TheOrder.Application.Playground.PlaygroundPublicResearch;

namespace TheOrder.Application.Playground;

internal sealed partial class PlaygroundTurn
{
    private long lastTextPreview;
    private int nextDraftLength;

    internal async Task<(PlaygroundMessageStatus Status, string? Error)> GenerateAsync()
    {
        var provider = Provider;
        var capability = Capabilities;
        if (Attachments.Any(PlaygroundAttachmentRules.IsImage) && !capability.ImageInput)
            throw new PlaygroundProviderException(new(PlaygroundFailureKind.Unsupported,
                "此模型的图片输入尚未核实或不受支持，未发送图片或模型请求。请改用支持图片的模型。"));

        GameTitle = ResolveGameTitle(this);
        PreparePublicQuestion(this);
        // A model without tool calls can still use authorized host-prepared context.
        var authorized = PlaygroundTools.Definitions(this);
        await PlaygroundContext.PrepareContext(this, authorized).ConfigureAwait(false);
        var tools = capability.Tools ? authorized : [];
        var messages = PlaygroundContext.DiscussionMessages(this, capability.ImageInput,
            PlaygroundInstructions.Build(this).Length + ToolDefinitionCharacters(tools));
        PlaygroundSources.RegisterAdmittedWebSources(this);

        // A later public tool can make the entire turn display-only.
        nextDraftLength = Conversation.Temporary || tools.Any(t => t.Name is PublicSearchTool or GameQuoteTool or PublicFetchTool)
            ? int.MaxValue : 8192;
        var results = ImmutableArray<PlaygroundWireMessage>.Empty;
        while (true)
        {
            EnsureCurrent();
            var request = Request(capability, messages, tools, results);
            owner.EnsureConversationScope(this);
            CheckRequestBudget(this, request);
            var (calls, stopReason) = await ReadRoundAsync(provider, request).ConfigureAwait(false);
            if (stopReason == "model_context_window_exceeded")
                return (PlaygroundMessageStatus.Interrupted, "模型上下文已满，仅保留收到的部分回复。可减少上下文后重试。");
            if (stopReason is "max_tokens" or "length")
                return (PlaygroundMessageStatus.Interrupted, "回复达到模型输出上限，未视为完整证据；可缩小问题后手动重试。");
            if (stopReason == "refusal")
                throw new PlaygroundProviderException(new(PlaygroundFailureKind.Refused, "模型拒绝了本轮请求，未自动重试。"));
            if (calls.Count == 0) return (PlaygroundMessageStatus.Complete, null);

            if (!capability.Tools)
                throw new PlaygroundProviderException(new(PlaygroundFailureKind.Unsupported, "当前模型未核实支持本地工具。"));
            if (Continuation is null)
                throw new PlaygroundProviderException(new(PlaygroundFailureKind.InvalidResponse, "工具回合缺少可验证的续接状态。"));
            results = await InvokeToolsAsync(calls, tools).ConfigureAwait(false);
            if (SearchCompletion is { } status)
                return (status, status == PlaygroundMessageStatus.Interrupted
                    ? "公开检索答复超过本轮输出容量，仅显示部分内容；未标为完整答复，未自动重试。"
                    : Sources.Count == 0 ? "本次搜索未提供可核验的来源。" : null);
        }
    }

    private PlaygroundProviderRequest Request(PlaygroundCapabilities capability,
        ImmutableArray<PlaygroundWireMessage> messages, ImmutableArray<PlaygroundToolDefinition> tools,
        ImmutableArray<PlaygroundWireMessage> results) =>
        new(Conversation.Id, Id, Options.Provider, PlaygroundEndpointPolicy.Normalize(Options.Provider, Options.Endpoint),
            Options.Model, PlaygroundInstructions.Build(this), messages)
        {
            Phase = PlaygroundPhase.Discussion,
            Tools = tools,
            ToolResults = results,
            Binding = Binding,
            Continuation = Continuation,
            ConversationBinding = ConversationBinding,
            ConversationTape = ConversationTape,
            ChatGptAccountId = Options.ChatGptAccountId,
            ReasoningEffort = capability.SupportsEffort(Options.ReasoningEffort) ? Options.ReasoningEffort : null,
            MaximumOutputTokens = Settings.MaximumOutputTokens,
            MaximumToolCalls = 0
        };

    private async Task<ImmutableArray<PlaygroundWireMessage>> InvokeToolsAsync(
        List<PlaygroundToolCall> calls, ImmutableArray<PlaygroundToolDefinition> tools)
    {
        var results = ImmutableArray.CreateBuilder<PlaygroundWireMessage>(calls.Count);
        long characters = 0;
        foreach (var call in calls)
        {
            EnsureCurrent();
            var data = await PlaygroundTools.InvokeAsync(this, call, tools).ConfigureAwait(false);
            if (SearchCompletion is not null) return [];
            characters += data.Length;
            if (characters > Settings.MaximumContextCharacters)
                throw new PlaygroundProviderException(new(PlaygroundFailureKind.Unsupported,
                    "工具资料超过本轮上下文字符预算，已停止且未自动重发。"));
            results.Add(new("tool", data, call.Id, call.Name));
        }
        return results.MoveToImmutable();
    }

    private async Task<(List<PlaygroundToolCall> Calls, string? Stop)> ReadRoundAsync(
        IPlaygroundProvider provider, PlaygroundProviderRequest request)
    {
        var calls = new List<PlaygroundToolCall>();
        var callIds = new HashSet<string>(StringComparer.Ordinal);
        long callCharacters = 0;
        bool completed = false;
        string? stopReason = null;
        PlaygroundUsage? roundUsage = null;
        var chargedAt = Now;
        try
        {
            await foreach (var item in provider.SendAsync(request, Token)
                .WithCancellation(Token).ConfigureAwait(false))
            {
                // Billing remains attached to this immutable attempt even if a
                // late terminal usage arrives after Stop. No text/source/tool
                // from that cancelled generation is admitted below.
                if (item.Kind == PlaygroundProviderEventKind.Usage) roundUsage = item.Usage;
                EnsureCurrent();
                switch (item.Kind)
                {
                    case PlaygroundProviderEventKind.Text:
                        if (item.Text is { Length: > 0 } delta) await AppendAsync(delta).ConfigureAwait(false);
                        break;
                    case PlaygroundProviderEventKind.ToolCall:
                        if (item.ToolCall is not { } call || call.ArgumentsJson.Length > 16000 ||
                            call.Id.Length is < 1 or > 160)
                            throw new PlaygroundProviderException(new(PlaygroundFailureKind.InvalidResponse,
                                "工具请求无效或超出本轮上限。"));
                        if (!callIds.Add(call.Id))
                            throw new PlaygroundProviderException(new(PlaygroundFailureKind.InvalidResponse,
                                "工具调用身份重复。"));
                        callCharacters += (long)call.Id.Length + call.Name.Length + call.ArgumentsJson.Length;
                        if (callCharacters > Settings.MaximumContextCharacters)
                            throw new PlaygroundProviderException(new(PlaygroundFailureKind.Unsupported,
                                "本次工具请求资料超过上下文容量，已停止且未自动重发。"));
                        calls.Add(call);
                        break;
                    case PlaygroundProviderEventKind.Source:
                        if (item.Source is { } source) RegisterWeb(source);
                        break;
                    case PlaygroundProviderEventKind.ConversationTape:
                        if (item.ConversationTape is not { } tape || tape.Binding != ConversationBinding)
                            throw new PlaygroundProviderException(new(PlaygroundFailureKind.InvalidResponse,
                                "服务商会话状态不属于当前讨论。"));
                        if (tape.Data.Length is > 0 and <= MaximumTapeCharacters) PendingTape = tape;
                        break;
                    case PlaygroundProviderEventKind.Continuation:
                        if (item.Continuation?.Binding != Binding)
                            throw new PlaygroundProviderException(new(PlaygroundFailureKind.InvalidResponse,
                                "服务商续接状态不属于本轮。"));
                        if (Options.Search == PlaygroundSearchMode.Off && NativeWebState(item.Continuation.Data))
                            throw new PlaygroundProviderException(new(PlaygroundFailureKind.AccessDenied,
                                "联网已关闭，未接纳含网页或搜索内容的续接状态。"));
                        owner.SetContinuation(this, item.Continuation);
                        break;
                    case PlaygroundProviderEventKind.Completed:
                        completed = true;
                        stopReason = item.StopReason;
                        break;
                    case PlaygroundProviderEventKind.Refusal:
                        throw new PlaygroundProviderException(new(PlaygroundFailureKind.Refused,
                            "模型拒绝了本轮请求；未自动重试。"));
                    case PlaygroundProviderEventKind.Error:
                        throw new PlaygroundProviderException(item.Failure ??
                            new(PlaygroundFailureKind.InvalidResponse, "服务商返回异常。"));
                    // Usage was recorded above. Reasoning and provider activity never enter the UI.
                }
            }
        }
        finally
        {
            RecordCharge(roundUsage, chargedAt, PlaygroundChargeKind.Discussion);
        }
        EnsureCurrent();
        if (!completed)
            throw new PlaygroundProviderException(new(PlaygroundFailureKind.InvalidResponse, "回复连接异常结束，未当成完整回复。"));
        return (calls, stopReason);
    }

    private async ValueTask AppendAsync(string delta)
    {
        if (Text.Length + delta.Length > MaximumReplyCharacters)
            throw new PlaygroundProviderException(new(PlaygroundFailureKind.Unsupported,
                "回复超出本轮输出上限，已停止，未自动重试。"));
        Text.Append(delta);
        long now = Stopwatch.GetTimestamp();
        bool saveDraft = Text.Length >= nextDraftLength && Retention == PlaygroundRetention.Portable;
        if (!saveDraft && lastTextPreview != 0 && Stopwatch.GetElapsedTime(lastTextPreview, now).TotalMilliseconds < 80)
            return;
        lastTextPreview = now;
        owner.Preview(this);
        if (!saveDraft) return;

        // Recovery must never promote a partial draft to a complete answer.
        nextDraftLength = checked(Text.Length * 2);
        try
        {
            await owner.CheckpointDraftAsync(this).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or
            System.Security.Cryptography.CryptographicException)
        {
            nextDraftLength = int.MaxValue;
            Activity("本轮草稿暂时无法保存，结束时会再次保存。");
        }
    }
}
