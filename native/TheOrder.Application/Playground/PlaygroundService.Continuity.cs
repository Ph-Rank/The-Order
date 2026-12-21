namespace TheOrder.Application.Playground;

public sealed partial class PlaygroundService
{
    // One most-recent chain is enough for active discussion. Weak references do
    // not pin an old library or an entire abandoned message graph in memory.
    private NativeTapeCache? nativeTape;

    private sealed record NativeTapeCache(Guid ConversationId, PlaygroundConversationOptions Options,
        PlaygroundSettings Settings, WeakReference<PlaygroundState> State, WeakReference<LibrarySnapshot>? Library,
        bool LibraryWasNull, PlaygroundActiveSession? ActiveSession, ImmutableArray<Guid> MessageIds,
        PlaygroundConversationTape Tape);

    private bool TapeEligible(PlaygroundTurn turn, PlaygroundState snapshot) =>
        turn.Options.Provider == PlaygroundProviderKind.Gemini
        && turn.Options.Search != PlaygroundSearchMode.Off
        && snapshot.Messages.Where(m => m.ConversationId == turn.Conversation.Id).Take(513).Count() <= 512
        && !turn.Attachments.Any(PlaygroundAttachmentRules.IsImage)
        && !snapshot.Messages.Where(m => m.ConversationId == turn.Conversation.Id)
            .Any(m => m.Attachments.Any(PlaygroundAttachmentRules.IsImage));

    private static bool SameActivity(PlaygroundActiveSession? a, PlaygroundActiveSession? b)
        => a?.GameId == b?.GameId && a?.Status == b?.Status && a?.ConfirmedSeconds == b?.ConfirmedSeconds;

    private void PrepareConversationTape(PlaygroundTurn turn, PlaygroundState captured, bool retry)
    {
        if (turn.Options.Provider != PlaygroundProviderKind.Gemini) return;
        turn.ConversationBinding = string.Join(':', captured.Identity.ProfileId, captured.Identity.StoreId,
            turn.Conversation.Id,
            turn.Options.Provider,
            PlaygroundEndpointPolicy.Normalize(turn.Options.Provider, turn.Options.Endpoint),
            turn.Options.Model, Guid.NewGuid().ToString("N"));
        NativeTapeCache? cached;
        lock (gate)
        {
            cached = nativeTape;
            nativeTape = null;
        }
        if (turn.SavedContext && turn.Settings.Permissions.Library)
        {
            _ = turn.ReadLibrary();
            turn.TapeActivity = ReadSession();
        }
        if (retry || cached is null || !TapeEligible(turn, captured) || cached.ConversationId != turn.Conversation.Id
            || cached.Options != turn.Options || cached.Settings != turn.Settings
            || !cached.State.TryGetTarget(out var prior) || !ReferenceEquals(prior, captured) ||
            !ReferenceEquals(Snapshot, captured))
            return;
        if (turn.SavedContext && turn.Settings.Permissions.Library)
        {
            if (cached.LibraryWasNull ? turn.LibrarySnapshot is not null
                : cached.Library is null || !cached.Library.TryGetTarget(out var priorLibrary) ||
                    !ReferenceEquals(priorLibrary, turn.LibrarySnapshot))
                return;
            if (!SameActivity(cached.ActiveSession, turn.TapeActivity)) return;
        }
        turn.ConversationBinding = cached.Tape.Binding;
        turn.ConversationTape = cached.Tape;
        turn.TapeContextMessageIds = cached.MessageIds;
    }

    internal void EnsureConversationScope(PlaygroundTurn turn)
    {
        if (turn.Options.Provider != PlaygroundProviderKind.Gemini && turn.PlaytimeRankingStamp is null)
            return;
        if (!turn.LibraryCurrent())
        {
            lock (gate) nativeTape = null;
            turn.PendingTape = null;
            throw new PlaygroundProviderException(new(PlaygroundFailureKind.Unsupported,
                "书架资料已变化，本轮已停止；可重新提问以读取当前记录，程序不会自动重发。"));
        }
    }

    private void SaveConversationTape(PlaygroundTurn turn)
    {
        var snapshot = Snapshot;
        if (turn.PendingTape is not { } tape || tape.Data.Length > PlaygroundNativeBudget.MaximumTapeCharacters || !TapeEligible(turn, snapshot)
            || turn.Retention != PlaygroundRetention.Portable || !turn.LibraryCurrent())
            return;
        if (turn.SavedContext && turn.Settings.Permissions.Library && !SameActivity(turn.TapeActivity, ReadSession()))
            return;
        var covered = turn.ContextMessageIds.Append(turn.UserId).Append(turn.AssistantId).Distinct().ToImmutableArray();
        if (covered.Length > 1024) return;
        lock (gate)
        {
            if (!OwnsTurn(turn)
                || !ReferenceEquals(state, snapshot) || state.Settings != turn.Settings
                || state.Conversations.FirstOrDefault(c =>
                    c.Id == turn.Conversation.Id)?.Options != turn.Options
                || state.Messages.FirstOrDefault(m =>
                    m.Id == turn.AssistantId)?.Status != PlaygroundMessageStatus.Complete)
                return;
            nativeTape = new(turn.Conversation.Id, turn.Options, turn.Settings, new(snapshot),
                turn.LibrarySnapshot is null
                    ? null
                    : new(turn.LibrarySnapshot), turn.LibrarySnapshot is null, turn.TapeActivity, covered, tape);
        }
    }
}
