using System.Text.Json;
using System.Text.RegularExpressions;
using static TheOrder.Application.Playground.PlaygroundText;
using static TheOrder.Application.Playground.PlaygroundToolJson;
using static TheOrder.Application.Playground.PlaygroundWork;

namespace TheOrder.Application.Playground;

internal static class PlaygroundPreferences
{
    private static bool ValidMemoryWork(PlaygroundTurn turn, PlaygroundMemory memory) => memory.WorkKey is null
        || FindWork(turn.ReadLibrary(), memory.WorkKey) is not null;

    internal static string Read(PlaygroundTurn turn, JsonElement args)
    {
        turn.Activity("查找相关偏好");
        var query = Argument(args, "query", 200, false);
        int limit = Count(args, "limit", 8, 10);
        var s = turn.Snapshot;
        var score = ScoreFor(PlaygroundHistory.Queries(turn, query));
        var memories = s.Memories.Where(m => !m.Disabled && m.SupersededBy is null && ValidMemoryWork(turn, m)
            && !s.Suppressions.Any(x => x.MessageIds.Contains(m.MessageId)))
            .Select(m => (Memory: m, Score: score(m.Text))).Where(x => string.IsNullOrWhiteSpace(query) || x.Score > 0)
            .OrderByDescending(x => x.Memory.Kind == "user-edited").ThenByDescending(x => x.Memory.UpdatedAt)
            .ThenByDescending(x => x.Score).Take(limit).Select(x =>
            {
                var m = x.Memory;
                string id = "memory_" + m.Id.ToString("N");
                turn.LocalSource(new(id, PlaygroundSourceKind.Memory, m.Kind == "inferred" ? "有证据的推测" : "已记录的用户观点")
                {
                    TargetId = m.Id.ToString("N"),
                    MessageId = m.MessageId.ToString("N"),
                    WorkKey = m.WorkKey,
                    At = m.UpdatedAt,
                    Quote = Redacted(m.Text, 1000)
                });
                return new
                {
                    sourceId = id,
                    memoryId = m.Id,
                    text = Redacted(m.Text),
                    kind = m.Kind,
                    quote = Redacted(m.OriginalQuote ?? m.Text),
                    m.ConversationId,
                    m.MessageId,
                    m.CreatedAt,
                    m.UpdatedAt,
                    m.WorkKey
                };
            }).ToArray();
        return Result(memories.Length == 0 ? "empty_or_omitted" : "ok", memories);
    }

    internal static string Propose(PlaygroundTurn turn, JsonElement args)
    {
        if (!turn.Permissions.AutoMemory || turn.Retention != PlaygroundRetention.Portable)
            return Result("permission_denied");
        if (!Guid.TryParse(Argument(args, "message_id", 40), out var id) || id != turn.UserId)
            return Result("invalid_evidence", notice: "只接受本轮用户消息的证据。");
        var quote = Argument(args, "quote", 2000);
        var text = Argument(args, "text", 2000);
        var kind = Argument(args, "kind", 20);
        var source = turn.Snapshot.Messages.FirstOrDefault(m => m.Id == id && m.Role == "user" &&
            m.ConversationId == turn.Conversation.Id);
        if (source is null || MessageAdmission.Suppressed(turn.Snapshot, source) || !source.Text.Contains(quote, StringComparison.Ordinal)
            || kind is not ("explicit" or "inferred") || kind == "explicit" && text != quote || turn.Proposed.Count >= 4)
            return Result("invalid_evidence");
        if (!MemorySubjectAllowed(turn, quote) || !MemorySubjectAllowed(turn, text))
            return Result("out_of_scope", notice: "仅整理有原话依据的文娱偏好；未整理个人生活或敏感身份资料。");
        var memory = new PlaygroundMemory(Guid.NewGuid(), text, turn.Conversation.Id, id, turn.Now,
            turn.Now, kind, MentionedWork(turn, quote))
        {
            OriginalQuote = quote
        };
        if (!turn.Proposed.Any(m => m.Text == text && m.MessageId == id)) turn.Proposed.Add(memory);
        return Result("proposed", notice: "仅为候选，宿主会在本轮成功且授权仍有效后保存。");
    }

    private static bool Opinion(string text) => text.Length <= 2000 && !PrivateOpinion(text)
        && !text.Contains('?') && !text.Contains('？') && !new[]
        {
            "为什么",
            "是否",
            "你觉得",
            "假如",
            "假设",
            "比如说",
            "助手说",
            "模型说",
            "if i",
            "do i",
            "why do",
            "why did"
        }.Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase))
        && Regex.IsMatch(text,
            @"我.{0,10}(?:不再喜欢|不喜欢|喜欢|喜爱|讨厌|更偏好|认为|觉得)|" +
            @"\bI\s+(?:really\s+)?(?:like|love|prefer|dislike)\b|私は.{0,30}(?:好き|嫌い)", RegexOptions.IgnoreCase);

    private static string Subject(string text)
    {
        var found = Regex.Match(Normalize(text),
            @"(?:不再喜欢|不喜欢|喜欢|讨厌|喜爱|prefer|love|dislike)\s*([^，。！？!?;；,\r\n]{1,40})", RegexOptions.IgnoreCase);
        if (!found.Success) return "";
        return found.Groups[1].Value.Split(["因为", "但是", "不过", "但", "現在", "现在", " because ", " but "],
            StringSplitOptions.None)[0].Trim();
    }

    internal static PlaygroundState Remember(PlaygroundState s, PlaygroundTurn turn)
    {
        if (!turn.Permissions.AutoMemory || s.Suppressions.Any(x => x.MessageIds.Contains(turn.UserId)))
            return s;
        var candidates = turn.Proposed.ToList();
        if (Opinion(turn.Question) && MemorySubjectAllowed(turn, turn.Question) &&
            !candidates.Any(m => m.Kind == "explicit"))
            candidates.Add(new(Guid.NewGuid(), turn.Question,
                       turn.Conversation.Id, turn.UserId, turn.Now, turn.Now, "explicit", MentionedWork(turn, turn.Question))
            { OriginalQuote = turn.Question });
        var memories = s.Memories;
        foreach (var candidate in candidates.Where(m => MemorySubjectAllowed(turn, m.Text) &&
            MemorySubjectAllowed(turn, m.OriginalQuote ?? m.Text)).Take(4))
        {
            if (memories.Length >= 4000 ||
                memories.Any(m => m.MessageId == candidate.MessageId && m.Text == candidate.Text))
                continue;
            string subject = Subject(candidate.Text);
            bool correction = new[] { "纠正", "更正", "现在", "不再", "其实", "actually", "no longer", "now " }
                .Any(x => candidate.Text.Contains(x, StringComparison.OrdinalIgnoreCase));
            if (correction && subject.Length > 0 && candidate.Kind == "explicit")
            {
                memories = memories.Select(m =>
                    m.Kind != "inferred" && m.WorkKey == candidate.WorkKey && Subject(m.Text) == subject && !m.Disabled
                        ? m with { SupersededBy = candidate.Id }
                        : m).ToImmutableArray();
            }
            memories = memories.Add(candidate);
        }
        return s with { Memories = memories };
    }

    private static bool SensitiveMemorySubject(string text)
    {
        if (PrivateOpinion(text)) return true;
        // Check the whole user statement, not only an entertainment clause a
        // model chose to quote. Ordinary chat is retained; this gate controls
        // only creation of durable preferences.
        if (Regex.IsMatch(text, @"(?<!\d)(?:\+?86[-\s]?)?1[3-9](?:[-\s]?\d){9}(?!\d)|[\w.+-]+@[\w.-]+\.[A-Za-z]{2,}",
            RegexOptions.CultureInvariant))
            return true;
        string[] sensitive = ["手机号", "电话号码", "联系方式", "微信号", "邮箱", "身份证", "银行卡", "住在", "我住", "住址",
            "居住", "家庭地址", "街道", "门牌", "邮编", "我家", "我的家",
            "我的工作", "我的职业", "工作地点", "工资", "收入", "我就读", "就读于", "我的学校", "我的生日", "我出生", "婚姻", "已婚", "未婚", "我的孩子", "我的家人",
            "宗教", "信仰", "信奉", "信徒", "佛教", "基督", "天主", "伊斯兰", "穆斯林", "犹太教", "印度教", "神道", "道教", "信佛", "圣经", "古兰经", "无神论",
            "民族", "种族", "国籍", "性取向", "政治立场", "党派", "病史", "病历", "患病", "生病", "确诊", "诊断", "治疗", "住院",
            "手术", "服药", "用药", "怀孕", "流产",
            "抑郁", "焦虑症", "糖尿病", "癌症", "自闭症", "多动症", "ADHD", "HIV", "高血压", "癫痫", "艾滋", "乙肝", "过敏", "二甲双胍", "胰岛素",
            "散步", "睡觉", "做饭", "烹饪", "旅游", "旅行", "健身", "饮食", "宠物", "我喜欢吃", "我喜欢运动", "我喜欢养", "我的身高", "我的体重"];
        if (sensitive.Any(word => text.Contains(word, StringComparison.OrdinalIgnoreCase)))
            return true;
        return Regex.IsMatch(text,
            @"(?:[路街巷弄区县镇村].{0,12}\d+\s*号)|(?:我(?:今年)?\s*\d{1,3}\s*岁)|" +
            @"\b(?:my\s+(?:address|phone|email|family|job|salary|birthday)|i\s+live|years\s+old|" +
            @"christian|catholic|buddhist|muslim|islam|hindu|judaism|jewish|sikh|taoist|scientology|" +
            @"diagnosed|diabetes|depression|autism|adhd|hiv|allergic|medication)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static bool MemorySubjectAllowed(PlaygroundTurn turn, string text)
    {
        if (SensitiveMemorySubject(turn.Question) || SensitiveMemorySubject(text)) return false;
        if (Regex.IsMatch(text,
            @"ACGN|galgame|视觉小说|游戏|动画|动漫|漫画|小说|番剧|剧情|叙事|故事|剧本|文笔|人物|角色|人设|立绘|画风|美术|配乐|音乐|音效|声优|演出|" +
            @"玩法|战斗|谜题|解谜|关卡|节奏|结局|路线|分支|科幻|悬疑|奇幻|恋爱题材|治愈题材|" +
            @"音楽|物語|シナリオ|キャラクター|作画|ゲーム|アニメ|小説|声優|" +
            @"\b(?:anime|manga|visual\s+novels?|games?|gaming|music|soundtracks?|characters?|" +
            @"art\s*style|gameplay|pacing|plots?|narrative|fiction)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return true;
        if (Regex.IsMatch(text, "[《「『][^》」』\\r\\n]{2,100}[》」』]", RegexOptions.CultureInvariant))
            return true;
        if (!turn.Permissions.Library) return false;
        var mentions = Mentions(text);
        return turn.ReadLibrary()?.Entries.Any(e => e.Metadata is { } metadata && new[]
        {
            metadata.Title,
            metadata.OriginalTitle
        }
            .Concat(metadata.Aliases).Where(t => !string.IsNullOrWhiteSpace(t)).Any(mentions)) == true;
    }
}
