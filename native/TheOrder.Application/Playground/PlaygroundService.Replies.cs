namespace TheOrder.Application.Playground;

public sealed partial class PlaygroundService
{
    internal void SetContinuation(PlaygroundTurn turn, PlaygroundContinuation continuation)
    {
        lock (gate)
        {
            EnsureCurrent(turn);
            turn.Continuation = continuation;
        }
    }

    internal Task CheckpointDraftAsync(PlaygroundTurn turn) =>
        Mutate(s =>
        {
            EnsureCurrent(turn);
            return s;
        }, turn.Token, finalAdmission: turn);

    internal void ClearPortablePreview(PlaygroundTurn turn)
    {
        // Erase a portable draft before displaying any restricted content.
        lock (gate)
        {
            EnsureCurrent(turn);
            state = state.UpdateMessage(turn.AssistantId, m => m with
            {
                Text = "",
                Sources = [],
                Retention = turn.Retention,
                SearchSuggestionsHtml = null
            });
        }
    }

    internal void Preview(PlaygroundTurn turn, bool text = true)
    {
        lock (gate)
        {
            EnsureCurrent(turn);
            state = state.UpdateMessage(turn.AssistantId, m => m with
            {
                Text = text ? turn.Text.ToString() : m.Text,
                Activities = turn.Activities.ToImmutableArray(),
                Retention = turn.Retention
            });
        }
        Notify(turn.Conversation.Id, turn.Id, text ? "delta" : "activity");
    }

    private async Task Finish(PlaygroundTurn turn, PlaygroundMessageStatus status, string? error)
    {
        if (!turn.Submission.Accepted)
        {
            // Admission failed. There is no placeholder to finalize or revision to advance.
            Notify(turn.Conversation.Id, turn.Id, "finished");
            return;
        }
        bool valid;
        lock (gate) valid = OwnsTurn(turn);
        if (status == PlaygroundMessageStatus.Complete && !valid)
        {
            status = PlaygroundMessageStatus.Cancelled;
            error = "本轮授权或状态已变化，迟到回复未被接纳。";
        }
        if (status == PlaygroundMessageStatus.Complete
            && (turn.Options.Provider == PlaygroundProviderKind.Gemini
            || turn.PlaytimeRankingStamp is not null) && !turn.LibraryCurrent())
        {
            status = PlaygroundMessageStatus.Interrupted;
            error = "书架资料已变化，本轮未作为完整证据接纳；可手动重新提问。";
            turn.PendingTape = null;
        }
        string text = PlaygroundSources.CheckCitations(turn);
        if (status == PlaygroundMessageStatus.Complete && string.IsNullOrWhiteSpace(text))
        {
            status = PlaygroundMessageStatus.Failed;
            error = "服务商没有返回可显示的正文。";
        }
        var sources = PlaygroundSources.FinalSources(turn, text);
        try
        {
            await Mutate(s =>
            {
                // A deletion is final even if an HTTP implementation ignored cancellation.
                bool allowed;
                lock (gate) allowed = OwnsTurn(turn);
                var accepted = status == PlaygroundMessageStatus.Complete && allowed;
                var next = s.UpdateMessage(turn.AssistantId, m => m with
                {
                    Text = accepted || status != PlaygroundMessageStatus.Complete ? text : "",
                    Status = status == PlaygroundMessageStatus.Complete && !allowed
                        ? PlaygroundMessageStatus.Cancelled
                        : status,
                    Error = accepted ? error : error ?? "本轮已停止。",
                    Sources = accepted ? sources : [],
                    Usage = turn.Usage,
                    Cost = turn.Cost,
                    ContextMessageIds = accepted ? turn.ContextMessageIds.ToImmutableArray() : [],
                    Activities = turn.Activities.ToImmutableArray(),
                    Retention = turn.Retention,
                    SearchSuggestionsHtml = accepted ? turn.Suggestions : null
                });
                return next != s && accepted && !turn.Conversation.Temporary &&
                    turn.Retention == PlaygroundRetention.Portable
                    ? PlaygroundPreferences.Remember(next, turn)
                    : next;
            }, status == PlaygroundMessageStatus.Complete
                ? turn.Token
                : CancellationToken.None, !turn.Conversation.Temporary, true,
                status == PlaygroundMessageStatus.Complete ? turn : null).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (status == PlaygroundMessageStatus.Complete)
        {
            await Finish(turn, PlaygroundMessageStatus.Cancelled, "状态或授权已变化，迟到内容未接纳。").ConfigureAwait(false);
            return;
        }
        catch (Exception)
        {
            lock (gate)
                state = state.UpdateMessage(turn.AssistantId, m => m with
                {
                    Status = PlaygroundMessageStatus.Interrupted,
                    Error = "回复状态未能安全保存，原始资料已保留；请重启后核对。",
                    Sources = []
                });
        }
        if (status == PlaygroundMessageStatus.Complete) SaveConversationTape(turn);
        turn.Continuation = null;
        turn.ConversationTape = null;
        turn.PendingTape = null;
        Notify(turn.Conversation.Id, turn.Id, "finished");
    }
}
