using static TheOrder.Application.Playground.PlaygroundText;
using static TheOrder.Application.Playground.PlaygroundWork;

namespace TheOrder.Application.Playground;

// This checks the full host-recorded ancestry each time a saved answer is
// admitted. Revoking a tool does not make its earlier output public data.
internal sealed class MessageAdmission(PlaygroundTurn turn, PlaygroundState state)
{
    private readonly HashSet<Guid> temporary = state.Conversations.Where(c => c.Temporary)
        .Select(c => c.Id).ToHashSet();
    private Dictionary<Guid, PlaygroundMessage>? messages;
    private IReadOnlyDictionary<Guid, PlaygroundMessage> Messages => messages ??= state.Messages.ToDictionary(m => m.Id);
    private Dictionary<Guid, PlaygroundMemory>? memories;
    private IReadOnlyDictionary<Guid, PlaygroundMemory> Memories => memories ??= state.Memories.ToDictionary(m => m.Id);
    private readonly HashSet<Guid> suppressed = SuppressedMessageIds(state);
    private readonly Dictionary<Guid, bool> decided = [];
    private readonly Dictionary<string, bool> workKeys = new(StringComparer.Ordinal);

    private bool WorkIsCurrent(string? key)
    {
        if (key is null) return true;
        if (!turn.Permissions.Library) return false;
        if (!workKeys.TryGetValue(key, out var valid))
            workKeys[key] = valid = FindWork(turn.ReadLibrary(), key) is not null;
        return valid;
    }

    public bool AllowsHistory(PlaygroundMessage message) =>
        message.Id != turn.UserId && !temporary.Contains(message.ConversationId) && Allows(message);

    public bool Allows(PlaygroundMessage message)
    {
        turn.EnsureCurrent();
        if (decided.TryGetValue(message.Id, out var value)) return value;
        if (message.ContextMessageIds.IsEmpty && message.Sources.IsEmpty)
            return decided[message.Id] = Check(message);
        var visiting = new HashSet<Guid>();
        var pending = new Stack<(PlaygroundMessage Message, Guid[]? Dependencies)>();
        pending.Push((message, null));
        while (pending.TryPop(out var frame))
        {
            var current = frame.Message;
            if (decided.ContainsKey(current.Id))
            {
                if (frame.Dependencies is not null) visiting.Remove(current.Id);
                continue;
            }
            if (frame.Dependencies is { } checkedDependencies)
            {
                decided[current.Id] = checkedDependencies.All(id => decided.GetValueOrDefault(id));
                visiting.Remove(current.Id);
                continue;
            }
            var dependencies = Dependencies(current).ToArray();
            if (!Check(current) || dependencies.Any(id => !Messages.ContainsKey(id) || visiting.Contains(id)))
            {
                decided[current.Id] = false;
                continue;
            }
            visiting.Add(current.Id);
            pending.Push((current, dependencies));
            foreach (var id in dependencies)
                if (!decided.ContainsKey(id)) pending.Push((Messages[id], null));
        }
        return decided.GetValueOrDefault(message.Id);
    }

    private bool Check(PlaygroundMessage message)
    {
        if (message.Status != PlaygroundMessageStatus.Complete ||
            message.Retention != PlaygroundRetention.Portable || suppressed.Contains(message.Id))
            return false;
        // Older replies to empty library queries have a host activity but no per-work source.
        if (message.Role == "assistant" && !turn.Permissions.Library && message.Activities.Any(a => a is
            "查找作品记录" or "读取作品记录" or "读取最近游玩" or "核对全书架时长排名" or "读取游玩历史"))
            return false;
        if (turn.Options.Search == PlaygroundSearchMode.Off
            && (message.Sources.Any(source => source.Kind == PlaygroundSourceKind.Web)
            || message.Usage?.Searches is > 0 || message.Usage?.Fetches is > 0))
            return false;
        if (message.ConversationId != turn.Conversation.Id && (!turn.Permissions.History
            || temporary.Contains(message.ConversationId)))
            return false;
        foreach (var source in message.Sources)
        {
            if (!WorkIsCurrent(source.WorkKey)) return false;
            switch (source.Kind)
            {
                case PlaygroundSourceKind.LocalRecord:
                    if (!turn.Permissions.Library) return false;
                    break;
                case PlaygroundSourceKind.Memory:
                    if (!turn.Permissions.Memory || !Guid.TryParse(source.TargetId, out var memoryId)
                        || !Memories.TryGetValue(memoryId, out var memory) || memory.Disabled ||
                        memory.SupersededBy is not null
                        || source.At != memory.UpdatedAt || source.Quote != Redacted(memory.Text, 1000)
                        || source.MessageId != memory.MessageId.ToString("N") || !WorkIsCurrent(memory.WorkKey))
                        return false;
                    break;
                case PlaygroundSourceKind.ChatMessage:
                    if (!Guid.TryParse(source.MessageId, out var id) || !Messages.TryGetValue(id, out var original))
                        return false;
                    // The current conversation's user Messages are ordinary
                    // conversation context; cross-conversation excerpts need History.
                    if (original.ConversationId != turn.Conversation.Id && !turn.Permissions.History)
                        return false;
                    break;
                case PlaygroundSourceKind.Attachment:
                    if (!PlaygroundAttachments.AttachmentOrigin(Messages, source, out var attachmentMessage)
                        || attachmentMessage.ConversationId != turn.Conversation.Id && !turn.Permissions.History)
                        return false;
                    break;
                case PlaygroundSourceKind.Web:
                    if (turn.Options.Search == PlaygroundSearchMode.Off ||
                        source.Retention != PlaygroundRetention.Portable || !PlaygroundEndpointPolicy.SafePublicUrl(source.Url))
                        return false;
                    break;
                default: return false;
            }
        }
        return true;
    }

    private static IEnumerable<Guid> Dependencies(PlaygroundMessage message) => message.ContextMessageIds.IsEmpty &&
        message.Sources.IsEmpty
        ? [] : message.ContextMessageIds
        .Concat(message.Sources.Select(source => Guid.TryParse(source.MessageId, out var id) ? id : Guid.Empty))
        .Where(id => id != Guid.Empty).Distinct();

    internal static HashSet<Guid> SuppressedMessageIds(PlaygroundState state, IEnumerable<Guid>? roots = null)
    {
        var blocked = state.Suppressions.SelectMany(x => x.MessageIds).ToHashSet();
        if (roots is not null) blocked.UnionWith(roots);
        if (blocked.Count == 0) return blocked;
        // Use a reverse dependency graph, rather than a citation printed by the
        // model. A paraphrase of a paraphrase remains derived from the original.
        var dependents = new Dictionary<Guid, List<Guid>>();
        foreach (var m in state.Messages)
        {
            foreach (var id in Dependencies(m))
            {
                if (!dependents.TryGetValue(id, out var rows)) dependents[id] = rows = [];
                rows.Add(m.Id);
            }
        }
        var pending = new Queue<Guid>(blocked);
        while (pending.TryDequeue(out var id))
            if (dependents.TryGetValue(id, out var rows))
                foreach (var child in rows)
                    if (blocked.Add(child)) pending.Enqueue(child);
        return blocked;
    }

    internal static bool Suppressed(PlaygroundState state, PlaygroundMessage message) =>
        SuppressedMessageIds(state).Contains(message.Id);
}
