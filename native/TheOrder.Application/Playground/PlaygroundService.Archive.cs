namespace TheOrder.Application.Playground;

public sealed partial class PlaygroundService
{
    public async Task InitializeAsync(CancellationToken cancellation = default, bool restoreLastGood = false)
    {
        using (await SemaphoreLease.EnterAsync(writer, cancellation).ConfigureAwait(false))
        {
            lock (gate)
            {
                ThrowClosed();
                if (initialized) return;
            }
            // Another entry (including game chat) may already have opened the profile while
            // the recovery prompt was visible. Never replace a live session's backing file.
            if (restoreLastGood) await store.RestoreLastGoodAsync(cancellation).ConfigureAwait(false);
            var loaded = await store.LoadAsync(cancellation).ConfigureAwait(false) ?? new()
            {
                Identity = store.Identity
            };
            PlaygroundValidation.Validate(loaded, store.Identity);
            var usedConversations = loaded.Messages.Select(m => m.ConversationId)
                .Concat(loaded.Memories.Select(m => m.ConversationId)).ToHashSet();
            var conversations = loaded.Conversations
                .Where(c => string.IsNullOrEmpty(c.Options.GameOverlayKey) || usedConversations.Contains(c.Id)
                    || c.Title != "新会话" && !c.Title.StartsWith("游戏中 · ", StringComparison.Ordinal))
                .Select(c => c.Options.Search == PlaygroundSearchMode.Deep
                    ? c with
                    {
                        Options = c.Options with { Search = PlaygroundSearchMode.Smart }
                    } : c).ToImmutableArray();
            var recovered = loaded with
            {
                Conversations = conversations,
                Messages = loaded.Messages.Select(m => m.Status == PlaygroundMessageStatus.Generating
                ? m with
                {
                    Status = PlaygroundMessageStatus.Interrupted,
                    Error = "上次回复已中断；可手动重试，程序不会自动重新发送。"
                } : m).ToImmutableArray()
            };
            if (!recovered.Messages.SequenceEqual(loaded.Messages) ||
                !recovered.Conversations.SequenceEqual(loaded.Conversations))
            {
                recovered = recovered with { Revision = checked(loaded.Revision + 1) };
                await store.SaveAsync(recovered, loaded.Revision, cancellation).ConfigureAwait(false);
            }
            lock (gate)
            {
                state = recovered;
                initialized = true;
            }
        }
        Notify(null, null, "initialized");
    }

    private async Task Mutate(Func<PlaygroundState, PlaygroundState> change, CancellationToken cancellation,
        bool persist = true, bool allowClosing = false, PlaygroundTurn? finalAdmission = null)
    {
        if (!initialized) await InitializeAsync(cancellation).ConfigureAwait(false);
        using var writerLease = await SemaphoreLease.EnterAsync(writer, cancellation).ConfigureAwait(false);
        PlaygroundState before;
        lock (gate)
        {
            if (disposed || closing && !allowClosing)
                throw new ObjectDisposedException(nameof(PlaygroundService));
            before = state;
        }
        cancellation.ThrowIfCancellationRequested();
        var next = change(before);
        if (persist)
        {
            next = next with { Revision = checked(before.Revision + 1) };
            var durable = Durable(next);
            PlaygroundValidation.Validate(durable, store.Identity);
            await store.SaveAsync(durable, before.Revision, cancellation).ConfigureAwait(false);
        }
        if (finalAdmission is { } turn)
        {
            bool libraryCurrent = turn.PlaytimeRankingStamp is null || turn.LibraryCurrent();
            bool current;
            lock (gate) current = libraryCurrent && OwnsTurn(turn);
            if (!current)
            {
                // A store may already have entered its indivisible publication
                // when revocation arrives. Preserve the acknowledged revision,
                // then atomically remove late output/derived preferences before
                // exposing any new snapshot or admitting a subsequent request.
                var cancelled = next.UpdateMessage(turn.AssistantId, m => m with
                {
                    Text = "",
                    Status = PlaygroundMessageStatus.Cancelled,
                    Error = "状态或授权已变化，迟到内容未接纳。",
                    Sources = [],
                    SearchSuggestionsHtml = null
                })
                    with
                { Memories = before.Memories };
                if (persist)
                {
                    cancelled = cancelled with { Revision = checked(next.Revision + 1) };
                    await store.SaveAsync(Durable(cancelled), next.Revision,
                        CancellationToken.None).ConfigureAwait(false);
                }
                next = cancelled;
            }
        }
        // Do not turn a completed atomic save into a memory/disk mismatch
        // by throwing cancellation after the store has acknowledged it.
        lock (gate)
        {
            // A concurrent preview owns its text AND disclosure policy. Do not
            // resurrect a removed reply or undo a suppression's source removal.
            if (active is { } running && finalAdmission is null && before.Messages != state.Messages &&
                state.Messages.LastOrDefault(m =>
                    m.Id == running.AssistantId) is { Status: PlaygroundMessageStatus.Generating } preview)
                next = next.UpdateMessage(preview.Id, m => m.Status != PlaygroundMessageStatus.Generating ? m
                    : m with { Text = preview.Text, Activities = preview.Activities, Retention = preview.Retention });
            state = next;
        }
    }

    private static PlaygroundState Durable(PlaygroundState s)
    {
        var clean = s.WithoutTransientContent("本条公开检索答复仅保留在本次会话中，未写入长期上下文。");
        if (clean.Memories.IsEmpty && clean.Suppressions.IsEmpty) return clean;
        var ids = clean.Messages.Select(m => m.Id).ToHashSet();
        return clean with
        {
            Memories = clean.Memories.Where(m => ids.Contains(m.MessageId)).ToImmutableArray(),
            Suppressions = clean.Suppressions.Select(x => x with
            {
                MessageIds = x.MessageIds.Where(ids.Contains).ToImmutableArray()
            }).ToImmutableArray()
        };
    }
}
