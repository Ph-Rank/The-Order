namespace TheOrder.Application.Playground;

internal static class PlaygroundValidation
{
    internal static void Validate(PlaygroundSettings s)
    {
        if (s.Permissions is null || s.Connections.IsDefault || s.Connections.Length > 30 || s.MaximumToolRounds < 0
            || s.MaximumSearches < 0 || s.DeepMaximumSearches < 0 || s.MaximumOutputTokens is < 128 or > 65536
            || s.MaximumContextCharacters is < 2000 or > 1000000 || s.TimeoutSeconds is < 10 or > 1800)
            throw new ArgumentException("Playground 设置超出允许范围。");
        var seen = new HashSet<(PlaygroundProviderKind, string)>();
        foreach (var c in s.Connections)
        {
            if (!Enum.IsDefined(c.Provider) || c.Model.Length > 180 ||
                c.ChatGptAccountId is not null && !ChatGptSignInPolicy.ValidClient(c.ChatGptAccountId))
                throw new ArgumentException("服务商设置无效。");
            seen.Add((c.Provider, PlaygroundEndpointPolicy.Normalize(c.Provider, c.Endpoint)));
        }
        if (seen.Count != s.Connections.Length)
            throw new ArgumentException("服务商连接重复。");
    }

    internal static void Validate(PlaygroundConversationOptions o)
    {
        if (!Enum.IsDefined(o.Provider) || !Enum.IsDefined(o.Search) || !Enum.IsDefined(o.Spoiler) ||
            o.Model.Length > 180
            || o.ChatGptAccountId is not null && !ChatGptSignInPolicy.ValidClient(o.ChatGptAccountId)
            || o.Model.Any(char.IsControl) || o.ReasoningEffort?.Length > 64 || o.SystemInstructions is null ||
            o.SystemInstructions.Length > 8000
            || o.SystemInstructions.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t'))
            || o.GameOverlayKey?.Length > 300 || o.GameOverlayKey?.Any(char.IsControl) == true
            || o.WorkProgress is null || o.WorkProgress.Count > 128
            || o.WorkProgress.Any(p => p.Key.Length is < 1 or > 1024 || p.Value.Length is < 1 or > 1000)
            || o.WorkProgress.Sum(p => p.Key.Length + p.Value.Length) > 12000)
            throw new ArgumentException("会话设置无效。");
        PlaygroundEndpointPolicy.Normalize(o.Provider, o.Endpoint);
    }

    internal static void Validate(PlaygroundState s, PlaygroundIdentity identity)
    {
        var messages = s.ValidateArchive(identity);
        if (s.Memories.Length > 4000 || s.Suppressions.Length > 8000)
            throw new InvalidDataException("Playground 资料容量无法验证，原资料已保留。");
        Validate(s.Settings);
        if (s.Memories.Select(m => m.Id).Distinct().Count() != s.Memories.Length)
            throw new InvalidDataException("Playground 资料包含重复身份。");
        foreach (var c in s.Conversations)
        {
            if (c.Title.Length is < 1 or > 120) throw new InvalidDataException("会话资料无效。");
            Validate(c.Options);
        }
        foreach (var m in s.Messages)
        {
            if (m.Role is not ("user" or "assistant")
                || m.Sources.IsDefault || m.Sources.Length > 64 || m.Activities.Length > 32
                || m.Role == "user" && m.Text.Length == 0 && m.Attachments.IsEmpty)
                throw new InvalidDataException("消息资料无效。");
        }
        foreach (var m in s.Memories)
            if (!messages.TryGetValue(m.MessageId, out var original) || original.Role != "user" ||
                original.ConversationId != m.ConversationId
                       || m.Text.Length is < 1 or > 2000 || m.OriginalQuote?.Length > 2000 ||
                m.Kind is not ("explicit" or "inferred" or "user-edited"))
                throw new InvalidDataException("偏好来源无法验证。");
        foreach (var x in s.Suppressions)
            if (x.Text.Length > 128 || !x.Text.StartsWith("sha256:", StringComparison.Ordinal) ||
                x.MessageIds.IsDefault || x.MessageIds.Length > 20000)
                throw new InvalidDataException("遗忘记录无效。");
    }
}

// v1 can contain historical roles and longer titles than an editable conversation.
// Keep one file contract for Windows, synthetic stores and admission to a live session.
public sealed partial record PlaygroundState
{
    public Dictionary<Guid, PlaygroundMessage> ValidateArchive(PlaygroundIdentity expected)
    {
        if (Version != 1) throw new NotSupportedException("Playground 资料格式不受此版本支持，原文件已保留。");
        if (Identity != expected || Identity.ProfileId == Guid.Empty || Identity.StoreId == Guid.Empty
            || Revision < 0 || Revision > 9_007_199_254_740_991 || Settings?.Permissions is null
            || Conversations.IsDefault || Messages.IsDefault || Memories.IsDefault || Suppressions.IsDefault
            || Conversations.Length > 500 || Messages.Length > 20000 || Memories.Length > 5000 ||
            Suppressions.Length > 20000)
            throw new InvalidDataException("Playground 资料身份、版本或数量不符合约定。");

        var conversations = new HashSet<Guid>();
        foreach (var c in Conversations)
            if (c is null || c.Id == Guid.Empty || !conversations.Add(c.Id) || c.Title is not { Length: <= 256 } ||
                c.Options is null || c.Temporary)
                throw new InvalidDataException("Playground 对话结构无效，原文件已保留。");
        var messages = new Dictionary<Guid, PlaygroundMessage>(Messages.Length);
        foreach (var m in Messages)
        {
            if (m is null || !messages.TryAdd(m.Id, m) || !m.ValidHistory() || !conversations.Contains(m.ConversationId)
                || m.Role is not ("user" or "assistant" or "research" or "system") || m.Attachments.IsDefault
                || m.Role != "user" && !m.Attachments.IsEmpty)
                throw new InvalidDataException("Playground 消息结构无效，原文件已保留。");
            try
            {
                PlaygroundAttachmentRules.Validate(m.Attachments);
            }
            catch (ArgumentException error)
            {
                throw new InvalidDataException("文件资料快照无效，原资料已保留。", error);
            }
        }
        if (Memories.Any(m => m?.Text is not { Length: <= 8000 } || m.OriginalQuote?.Length > 8000)
            || Suppressions.Any(s => s?.Text is not { Length: <= 256 }))
            throw new InvalidDataException("Playground 记忆结构无效，原文件已保留。");
        return messages;
    }
}
