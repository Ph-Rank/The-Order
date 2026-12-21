using System.Text.Json;
using static TheOrder.Application.Playground.PlaygroundText;
using static TheOrder.Application.Playground.PlaygroundToolJson;
using static TheOrder.Application.Playground.PlaygroundWork;

namespace TheOrder.Application.Playground;

internal static class PlaygroundHistory
{
    internal static IEnumerable<string> Queries(PlaygroundTurn turn, string query)
    {
        yield return query;
        if (!turn.Permissions.Library) yield break;
        foreach (var e in MentionedEntries(turn.ReadLibrary(), query))
            foreach (var alias in Aliases(e).Take(12)) yield return alias;
    }

    internal static string ChatSearch(PlaygroundTurn turn, JsonElement args)
    {
        turn.Activity("查找历史讨论");
        var query = Argument(args, "query", 200);
        int limit = Count(args, "limit", 6, 10);
        var s = turn.Snapshot;
        var score = ScoreFor(Queries(turn, query));
        var admission = turn.AdmissionFor(s);
        var hits = s.Messages.Where(m => m.Role == "user" && admission.AllowsHistory(m))
            .Select(m => (Message: m, Score: score(m.Text)))
            .Where(x => x.Score > 0).OrderByDescending(x => x.Score).ThenByDescending(x => x.Message.CreatedAt)
            .Take(limit).Select(x => ChatRecord(turn, x.Message)).ToArray();
        return Result(hits.Length == 0 ? "empty_or_omitted" : "ok", hits, "依据历史资料授权及当前会话的可用范围检索已保存的 Playground 原话。");
    }

    private static object ChatRecord(PlaygroundTurn turn, PlaygroundMessage message)
    {
        string source = "chat_" + message.Id.ToString("N");
        turn.LocalSource(new(source, PlaygroundSourceKind.ChatMessage,
            "历史讨论 · " + message.CreatedAt.ToString("yyyy-MM-dd"))
        {
            TargetId = message.ConversationId.ToString("N"),
            MessageId = message.Id.ToString("N"),
            At = message.CreatedAt,
            Quote = Redacted(message.Text, 1000)
        });
        return new
        {
            sourceId = source,
            messageId = message.Id,
            conversationId = message.ConversationId,
            role = message.Role,
            at = message.CreatedAt,
            quote = Redacted(message.Text, 1800),
            notice = message.Role == "user" ? "用户原话" : "助手当时的回答，不是用户观点或独立事实。"
        };
    }

    internal static string ChatExcerpt(PlaygroundTurn turn, JsonElement args)
    {
        turn.Activity("读取历史讨论片段");
        if (!Guid.TryParse(Argument(args, "message_id", 40), out var id))
            return Result("invalid_arguments");
        var s = turn.Snapshot;
        var target = s.Messages.FirstOrDefault(m => m.Id == id);
        var admission = turn.AdmissionFor(s);
        if (target is null || !admission.AllowsHistory(target))
            return Result("not_available", notice: "片段在当前对话设置下无法读取。");
        var conversation = s.Messages.Where(m => m.ConversationId == target.ConversationId).ToArray();
        int at = Array.FindIndex(conversation, m => m.Id == id);
        return Result("ok", conversation.Skip(Math.Max(0, at - 1)).Take(3).Where(admission.AllowsHistory)
            .Select(m => ChatRecord(turn, m)).ToArray());
    }
}
