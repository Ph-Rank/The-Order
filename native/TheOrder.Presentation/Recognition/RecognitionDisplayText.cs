using TheOrder.Domain;

namespace TheOrder.Presentation;

public sealed record RecognitionCandidateCard(string Id, string Title, string Summary, string Evidence,
    string Conflicts, bool CanApply);

// Saved reasons remain canonical evidence. Translate only the displayed explanation,
// including older pending results, without changing their ranking or stored bytes.
public static class RecognitionDisplayText
{
    public static string Message(string text)
    {
        var translated = UiText.Get(text);
        if (translated != text || !text.Contains('；')) return translated;
        return string.Join(UiText.Language == "en" ? "; " : "；", text.Split('；').Select(UiText.Get));
    }

    public static string Reason(string text, bool highConfidence) => Message(highConfidence ? text
        : text.Replace("完整官方标题唯一对应", "完整官方标题与本地名称一致", StringComparison.Ordinal));

    internal static string Progress(RecognitionProgress p) =>
        UiText.Format($"{p.Processed} / {p.Total} 已处理 · 排队 {p.Queued} · 处理中 {p.Processing} · 待核对 {p.NeedsReview} · 完成 {p.Completed} · 失败 {p.Failed} · 取消 {p.Cancelled} · 失效 {p.Stale}");

    internal static string LocalFacts(RecognitionResult result)
    {
        var entry = result.Input.Entry;
        var identity = result.Identity;
        var evidence = identity.Evidence;
        var relation = entry.Metadata is { } work ? work.Title + " · " + work.Id : UiText.Get("尚未关联");
        var clues = evidence.Titles.Take(12).Select(t => t.Value + "（" + SourceName(t.Source) + "）");
        var facts = UiText.Get("识别时本地名称：") + entry.Name
            + UiText.Get("\n识别时关联：") + relation
            + UiText.Get("\n安装：") + string.Join("\n", entry.Installations.Take(4).Select(i => i.Folder))
            + UiText.Get("\n线索：") + string.Join("；", clues)
            + UiText.Get("\n来源编号：") + string.Join("、", identity.References)
            + "\n" + string.Join("；", evidence.Warnings.Select(Message));
        if (identity.LocalCandidates.IsEmpty) return facts;

        var records = identity.LocalCandidates.Take(6).Select(c => c.Record);
        var index = records.Select(record =>
            string.Join(" / ", record.Names.Take(2)) + " · " + string.Join(", ", record.References.Take(3)));
        return facts + UiText.Get("\n本地索引：") + string.Join("；", index);
    }

    internal static RecognitionCandidateCard Card(RankedRecognitionCandidate candidate, CollectionBindings? bindings,
        RecognitionReviewStatus status)
    {
        var manualConflict = AutomaticRecognitionPolicy.ConflictsWithManualBinding(bindings, candidate.Work);
        var high = candidate.HighConfidence && !manualConflict;
        var reason = manualConflict
            ? UiText.Get("候选与手动绑定的网站编号冲突，请核对后选择作品。")
            : Reason(candidate.Reason, high);
        var assessment = candidate.VersionNeedsConfirmation ? UiText.Get("版本信息不足，需要确认")
            : candidate.Vetoed ? UiText.Get("身份冲突")
            : high ? UiText.Get("高置信建议") : UiText.Get("需要核对");
        var evidence = string.Join("\n", candidate.Evidence.Take(6).Select(Explain))
            + UiText.Get("\n一致来源：") + string.Join("、", candidate.MatchedReferences);
        return new(candidate.Work.Id, candidate.Work.Title + " · " + candidate.Work.Id,
            UiText.Format($"排序分 {candidate.Confidence:0.000} · {assessment} · {reason}"),
            evidence, string.Join("；", candidate.Conflicts.Select(Message)),
            status == RecognitionReviewStatus.NeedsReview && !candidate.Vetoed);
    }

    private static string Explain(CandidateExplanation e) =>
        UiText.Format($"{SourceName(e.Source)}：{e.ObservedTitle} → {e.MatchedTitle} · 相似度 {e.Similarity:0.000}");

    internal static string RemoteFacts(WorkMetadata work)
    {
        var aliases = string.Join(" / ", work.Aliases);
        var developers = string.Join("、", work.Developers);
        var references = string.Join("、", work.References.Select(r => r.Source + ":" + r.Id));
        return UiText.Format($"{work.Title}\n原名：{work.OriginalTitle}\n别名：{aliases}\n发行：{work.ReleaseDate}\n开发商：{developers}\n编号：{work.Id}\n来源：{references}\n{work.Description}");
    }

    private static string SourceName(string source) => source switch
    {
        "folder" => UiText.Get("目录名"),
        "custom-name" => UiText.Get("书架名称"),
        "sidecar" => UiText.Get("旧版侧车资料"),
        "title-index" => UiText.Get("独立标题索引"),
        "executable-name" => UiText.Get("程序名"),
        "archive-name" => UiText.Get("资源文件名"),
        "product-name" => UiText.Get("程序产品名"),
        "file-description" => UiText.Get("程序说明"),
        "manual-title" or "readme-title" => UiText.Get("说明标题"),
        "config-title" => UiText.Get("配置标题"),
        "steam-config" or "steam-file" => UiText.Get("Steam 配置"),
        _ => source
    };
}
