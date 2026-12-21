using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using TheOrder.Application.Playground;
using static TheOrder.Infrastructure.PlaygroundProviders.ProviderJson;

namespace TheOrder.Infrastructure.PlaygroundProviders;

internal sealed partial class NativePlaygroundProvider
{
    public async IAsyncEnumerable<PlaygroundProviderEvent> SendAsync(PlaygroundProviderRequest request,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        await using var enumerator = SendCore(request, cancellation).GetAsyncEnumerator(cancellation);
        while (true)
        {
            bool next = false;
            PlaygroundFailure? failure = null;
            try
            {
                next = await enumerator.MoveNextAsync().ConfigureAwait(false);
            }
            catch (PlaygroundProviderException error)
            {
                failure = error.Failure;
            }
            catch (OperationCanceledException)
            {
                failure = new(PlaygroundFailureKind.Cancelled, "本次回复已停止。");
            }
            catch (Exception error) when (error is JsonException or InvalidDataException or
                DecoderFallbackException or InvalidOperationException or FormatException)
            {
                failure = new(PlaygroundFailureKind.InvalidResponse, "回复数据中断或格式异常，已保留收到的正文；未自动重发请求。");
            }
            catch (Exception error) when (error is HttpRequestException or IOException)
            {
                failure = new(PlaygroundFailureKind.Network, "连接已中断，已保留收到的正文；可手动重试。", true);
            }
            if (failure is not null)
            {
                yield return new(PlaygroundProviderEventKind.Error) { Failure = failure };
                yield break;
            }
            if (!next) yield break;
            yield return enumerator.Current;
        }
    }

    private async IAsyncEnumerable<PlaygroundProviderEvent> SendCore(PlaygroundProviderRequest request,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        if (request.Phase != PlaygroundPhase.Discussion)
            throw new PlaygroundProviderException(new(PlaygroundFailureKind.Unsupported, "公开检索必须使用独立的检索入口。"));
        var (body, history) = BuildRequest(request);
        var round = new ProviderRound(Kind, request.MaximumOutputTokens);
        using var response = await RequestAsync(request.Endpoint, Protocol.Path, HttpMethod.Post,
            body, cancellation, request.ChatGptAccountId).ConfigureAwait(false);
        // RequestAsync has serialized the body. Release its DOM ownership so the original
        // text history can move into a continuation without cloning it for every response.
        body.Remove(Kind == PlaygroundProviderKind.Claude ? "messages" : "input");
        await foreach (var ev in ReadRoundAsync(response, round, stream: Kind == PlaygroundProviderKind.ChatGPT ||
            IsEventStream(response), cancellation).ConfigureAwait(false))
            yield return ev;
        cancellation.ThrowIfCancellationRequested();
        foreach (var ev in round.CompleteLegacyGeminiStream()) yield return ev;
        if (!round.Terminal)
            throw Kind == PlaygroundProviderKind.ChatGPT ? ChatGptStreamFailure(response, "回复流提前结束")
                : Invalid("回复流在终态事件前中断，半截回复不会标为完成。");
        if (round.Failure is { } failure)
        {
            // A rejected/truncated server turn can still carry billed usage.
            // Deliver that metadata once before reporting the original error.
            if (round.Usage is { } failedUsage)
                yield return new(PlaygroundProviderEventKind.Usage) { Usage = failedUsage };
            throw new PlaygroundProviderException(failure);
        }
        // Even syntactically complete arguments are not actionable when the
        // provider declares the response truncated. The coordinator keeps the
        // partial text and marks the turn Interrupted.
        var calls = round.Truncated || round.Refused ? ImmutableArray<PlaygroundToolCall>.Empty : history.Exchange.ReadCalls(round);
        if (!calls.IsEmpty)
        {
            yield return new(PlaygroundProviderEventKind.Continuation)
            {
                Continuation = history.MakeContinuation(round.Output)
            };
            foreach (var call in calls)
                yield return new(PlaygroundProviderEventKind.ToolCall) { ToolCall = call };
        }
        else if (round.StopReason == "end_turn" && !round.Refused &&
            history.MakeConversationTape(round.Output) is { } tape)
            yield return new(PlaygroundProviderEventKind.ConversationTape) { ConversationTape = tape };
        foreach (var source in round.Sources())
            yield return new(PlaygroundProviderEventKind.Source) { Source = source };
        if (round.Usage is { } usage)
            yield return new(PlaygroundProviderEventKind.Usage) { Usage = usage };
        if (round.Refused)
            yield return new(PlaygroundProviderEventKind.Refusal) { Text = "所选模型拒绝回答本次请求。" };
        yield return new(PlaygroundProviderEventKind.Completed)
        {
            StopReason = !calls.IsEmpty ? "tool_calls" : round.Refused ? "refusal" : round.StopReason
        };
    }

    private async IAsyncEnumerable<PlaygroundProviderEvent> ReadRoundAsync(HttpResponseMessage response,
        ProviderRound round,
        bool stream, [EnumeratorCancellation] CancellationToken cancellation)
    {
        if (!stream)
        {
            var json = await ReadJsonAsync(response, cancellation).ConfigureAwait(false);
            foreach (var ev in round.Final(json)) yield return ev;
        }
        else
        {
            await foreach (var data in ReadResponseSseAsync(response, cancellation).ConfigureAwait(false))
            {
                if (data == "[DONE]") continue; // Responses/Claude/Gemini still need their typed terminal.
                JsonNode json = JsonNode.Parse(data, documentOptions: new() { MaxDepth = 48 }) ??
                    throw Invalid();
                foreach (var ev in round.Apply(json)) yield return ev;
                if (round.Terminal) break;
            }
        }
    }
}
