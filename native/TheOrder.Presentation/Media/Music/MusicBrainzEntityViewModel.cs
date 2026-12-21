namespace TheOrder.Presentation;

public sealed class MusicBrainzEntityViewModel(IMusicBrainzEntityReader reader)
    : MetadataDetails<MusicBrainzReference, MusicBrainzEntityResult,
        MusicBrainzException>("正在读取 MusicBrainz 专业资料…", "音乐资料暂时无法读取，请重试。")
{
    public MusicBrainzEntityDetail? Detail => Result?.Detail;

    public Task OpenAsync(MusicBrainzReference reference, CancellationToken cancellation = default) =>
        OpenAsync(MusicBrainzEntityValidation.Reference(reference) ? reference : null, "音乐实体编号或类型无效。", cancellation);

    public void Restore(MusicBrainzEntityResult result)
    {
        if (MusicBrainzEntityValidation.Detail(result.Detail))
            Restore(result.Detail.Reference, result, result.Warning ?? "");
        else Restore(null, null, "先前音乐资料无效，请重新打开。");
    }

    protected override async Task<(MusicBrainzEntityResult Value,
        string? Warning)> ReadAsync(MusicBrainzReference item, bool refresh, CancellationToken token)
    {
        var result = await reader.LoadAsync(item, refresh, token);
        if (!MusicBrainzEntityValidation.Detail(result.Detail) || result.Detail.Reference != item)
            throw new MusicBrainzException(MetadataFailure.InvalidResponse, "音乐资料与所选实体不一致。");
        return (result, result.Warning);
    }

    protected override string Cancelled => "已取消读取。";
}
