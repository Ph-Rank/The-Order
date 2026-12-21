using static TheOrder.Application.Playground.PlaygroundText;
using static TheOrder.Application.Playground.PlaygroundValidation;

namespace TheOrder.Application.Playground;

public sealed partial class PlaygroundService
{
    public Task SendAsync(Guid conversationId, string text, CancellationToken cancellation = default)
        => Send(conversationId, text, [], null, cancellation);

    public Task SendAsync(Guid conversationId, string text, ImmutableArray<PlaygroundAttachment> attachments,
        CancellationToken cancellation = default, PlaygroundSubmission? submission = null)
        => Send(conversationId, text, attachments, null, cancellation, submission: submission);

    public Task SendGameAsync(PlaygroundConversation draft, string text,
        ImmutableArray<PlaygroundAttachment> attachments,
        CancellationToken cancellation = default, PlaygroundSubmission? submission = null)
    {
        if (draft.Id == Guid.Empty || draft.Temporary || string.IsNullOrEmpty(draft.Options.GameOverlayKey)
            || draft.Title.Length is < 1 or > 120 || draft.Title.Any(char.IsControl))
            throw new ArgumentException("游戏会话无效。", nameof(draft));
        Validate(draft.Options);
        return Send(draft.Id, text, attachments, null, cancellation, draft, submission);
    }

    public Task RetryAsync(Guid conversationId, CancellationToken cancellation = default,
        PlaygroundSubmission? submission = null)
    {
        var messages = Snapshot.NewestFirst(conversationId);
        var reply = messages.FirstOrDefault(m => m.Role == "assistant");
        if (reply is null || reply.Status is not (PlaygroundMessageStatus.Failed or
            PlaygroundMessageStatus.Cancelled or PlaygroundMessageStatus.Interrupted))
            throw new InvalidOperationException("当前没有可重试的中断或失败回复。");
        var question = messages.SkipWhile(m => m.Id != reply.Id).FirstOrDefault(m => m.Role == "user")
            ?? throw new InvalidOperationException("原始问题已不存在。");
        if (question.Attachments.Any(a => a.IsGameFrame))
            throw new InvalidOperationException("游戏画面未保存；请在游戏内重新发送，以读取当前画面。");
        return Send(conversationId, question.Text, question.Attachments, question, cancellation,
            submission: submission);
    }

    private void ValidateRetry(PlaygroundState snapshot, PlaygroundMessage question)
    {
        if (MessageAdmission.Suppressed(snapshot, question))
            throw new InvalidOperationException("原问题包含已遗忘的内容，请重新表达后再发送。");
        var bound = question.Sources.Where(x => x.WorkKey is not null).Select(x => x.WorkKey).ToArray();
        if (bound.Length != 0 && (!snapshot.Settings.Permissions.Library ||
            bound.Any(key => PlaygroundWork.FindWork(ReadCurrentLibrary(), key!) is null)))
            throw new InvalidOperationException("原问题引用的作品关联已变化或无法核对，请重新核对后发送。");
        if (snapshot.NewestFirst(question.ConversationId).FirstOrDefault(m => m.Role == "user")?.Id != question.Id)
            throw new InvalidOperationException("原始问题已变化，请重新核对后发送。");
    }

    private async Task Send(Guid conversationId, string text, ImmutableArray<PlaygroundAttachment> attachments,
        PlaygroundMessage? retry,
        CancellationToken cancellation, PlaygroundConversation? draft = null, PlaygroundSubmission? submission = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        PlaygroundAttachmentRules.Validate(attachments);
        text = text.Trim();
        if (text.Length > 16000 || text.Length == 0 && attachments.IsEmpty)
            throw new ArgumentException("请填写消息或添加文件资料；消息最多 16000 个字符。");
        long epoch;
        lock (gate) epoch = generation;
        // Wait for queued saves (notably Forget) before authorizing the selected question.
        await InitializeAsync(cancellation).ConfigureAwait(false);
        PlaygroundState captured;
        lock (gate)
        {
            ThrowClosed();
            if (epoch != generation) throw new OperationCanceledException("设置已变化，尚未发送请求。");
            if (configurationUncertain) throw new InvalidOperationException("授权设置尚未安全保存，请先重新保存设置。");
            captured = state;
        }
        if (retry is not null) ValidateRetry(captured, retry);
        var existing = captured.Conversations.FirstOrDefault(c => c.Id == conversationId);
        if (draft is not null && existing is not null &&
            existing.Options.GameOverlayKey != draft.Options.GameOverlayKey)
            throw new ArgumentException("会话已变化。");
        var conversation = existing ?? draft ?? throw new ArgumentException("会话已不存在。");
        bool creating = existing is null;
        await AuthorizeAsync(captured.Settings, conversation.Options, cancellation).ConfigureAwait(false);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(captured.Settings.TimeoutSeconds));
        using var turn = new PlaygroundTurn(this, captured.Identity, conversation, captured.Settings, epoch,
            Guid.NewGuid(), retry?.Id, text, attachments, cancellation, timeout.Token, submission ?? new());
        lock (gate)
        {
            if (epoch != generation || closing || disposed)
                throw new OperationCanceledException("设置已变化，尚未发送请求。");
            if (active is not null) throw new InvalidOperationException("当前已有一轮回复正在进行或停止中，请稍候。");
            active = turn;
        }
        try
        {
            if (!creating) PrepareConversationTape(turn, captured, retry is not null);
            await Mutate(s => AddTurn(s, captured, turn, creating, retry is not null),
                turn.Token, !conversation.Temporary).ConfigureAwait(false);
            turn.Submission.Accept();
            Notify(conversationId, turn.Id, "started");
            if (creating) PrepareConversationTape(turn, Snapshot, retry: false);
            var (status, error) = await turn.GenerateAsync().ConfigureAwait(false);
            await Finish(turn, status, error).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            bool timedOut = timeout.IsCancellationRequested;
            await Finish(turn, timedOut ? PlaygroundMessageStatus.Failed : PlaygroundMessageStatus.Cancelled,
                timedOut ? "本轮已超时，未自动重试；可以手动重试。" : "本轮已停止，未自动重新发送。").ConfigureAwait(false);
        }
        catch (PlaygroundProviderException error)
        {
            await Finish(turn, PlaygroundMessageStatus.Failed, Bounded(error.Failure.Message, 400)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await Finish(turn, PlaygroundMessageStatus.Failed, "本轮未完成，未自动重发；检查设置后可手动重试。").ConfigureAwait(false);
        }
        finally
        {
            lock (gate)
            {
                if (turn.Attachments.Any(a => a.IsGameFrame))
                    state = state.UpdateMessage(turn.UserId, m => m.WithoutGameFrame());
                if (active == turn) active = null;
            }
            turn.Finished.TrySetResult();
            Notify(conversationId, turn.Id, "idle");
        }
    }

    private async Task AuthorizeAsync(PlaygroundSettings settings, PlaygroundConversationOptions options,
        CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(options.Model))
            throw new InvalidOperationException("请先选择或填写模型 ID。");
        var endpoint = PlaygroundEndpointPolicy.Normalize(options.Provider, options.Endpoint);
        if (!PlaygroundAuthorizationPolicy.CanSend(settings))
            throw new InvalidOperationException("尚未获得全局讨论授权，请先在设置中确认数据去向。");
        if (options.Provider == PlaygroundProviderKind.ChatGPT &&
            !ChatGptSignInPolicy.ValidClient(options.ChatGptAccountId))
            throw new PlaygroundProviderException(new(PlaygroundFailureKind.Authentication,
                "请在「连接与授权」中选择 ChatGPT 账号。"));
        if (!await credentials.HasForAccountAsync(options.Provider, endpoint,
            options.ChatGptAccountId, cancellation).ConfigureAwait(false))
            throw new PlaygroundProviderException(new(PlaygroundFailureKind.Authentication,
                options.Provider == PlaygroundProviderKind.ChatGPT
                ? "请在「连接与授权」中登录此 ChatGPT 账号并授权使用额度。" : "尚未配置此连接的 API Key，请在 Playground 设置中填写。"));
    }

    private PlaygroundState AddTurn(PlaygroundState s, PlaygroundState captured, PlaygroundTurn turn,
        bool creating, bool retry)
    {
        var conversation = turn.Conversation;
        var conversationId = conversation.Id;
        var text = turn.Question;
        var attachments = turn.Attachments;
        EnsureCurrent(turn);
        if (s.Settings != captured.Settings || !creating &&
            s.Conversations.FirstOrDefault(c => c.Id == conversationId)?.Options != conversation.Options
            || retry && (s.Suppressions != captured.Suppressions ||
                s.Messages != captured.Messages))
            throw new InvalidOperationException("会话或授权已变化，请重新核对后发送。");
        var now = Clock();
        var conversations = s.Conversations;
        if (creating)
        {
            if (conversations.Length >= 500) throw new InvalidOperationException("会话数量已达上限，请先整理现有会话。");
            if (conversations.Any(c => c.Id == conversation.Id ||
                c.Options.GameOverlayKey == conversation.Options.GameOverlayKey))
                throw new InvalidOperationException("这部作品已有会话，请重新发送。");
            conversations = conversations.Add(conversation with { CreatedAt = now, UpdatedAt = now });
        }
        var messages = ImmutableArray.CreateBuilder<PlaygroundMessage>(s.Messages.Length + (retry ? 1 : 2));
        foreach (var message in s.Messages) messages.Add(message.WithoutGameFrame());
        if (!retry)
        {
            string? work = PlaygroundWork.MentionedWork(turn, text);
            var bindings = work is null ? ImmutableArray<PlaygroundSource>.Empty : [new(
                "binding_" + turn.UserId.ToString("N"), PlaygroundSourceKind.LocalRecord, "用户消息涉及的作品身份")
                { WorkKey = work, At = now }];
            messages.Add(new(turn.UserId, conversationId, "user", text, now,
                PlaygroundMessageStatus.Complete, turn.Id)
            {
                Sources = bindings,
                Attachments = attachments
            });
        }
        messages.Add(new(turn.AssistantId, conversationId, "assistant", "", now,
            PlaygroundMessageStatus.Generating, turn.Id)
        { Provider = conversation.Options.Provider, Model = conversation.Options.Model });
        var title = conversations.First(c => c.Id == conversationId).Title;
        if (!conversation.Temporary && title is ("新会话" or "临时会话"))
            title = Bounded(text.Length == 0 ? "资料 · " + attachments[0].Name : text, 38);
        return s with
        {
            Messages = messages.MoveToImmutable(),
            Conversations = conversations.Select(c => c.Id == conversationId
                ? c with { UpdatedAt = now, Title = title } : c).ToImmutableArray()
        };
    }

    // Read under gate, including after an indivisible store commit.
    private bool OwnsTurn(PlaygroundTurn turn) => active == turn && generation == turn.Generation &&
        !turn.Token.IsCancellationRequested && !closing && !disposed;

    internal void EnsureCurrent(PlaygroundTurn turn)
    {
        // A first game question and its conversation commit together. Before that
        // commit the writer checks draft uniqueness and validates existing options.
        lock (gate)
            if (!OwnsTurn(turn) || state.Identity != store.Identity
                       || turn.Submission.Accepted && !state.Conversations.Any(c => c.Id == turn.Conversation.Id))
                throw new OperationCanceledException(turn.Token);
    }
}
