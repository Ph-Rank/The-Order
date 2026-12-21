using TheOrder.Domain;

namespace TheOrder.Presentation;

public sealed class BangumiSubjectDetailsViewModel(IBangumiSubjectDetailsReader reader)
    : MetadataDetails<BangumiRelationItem, BangumiSubjectDetailsResult,
        BangumiRelationsException>("正在读取作品资料…", "作品资料暂时无法读取，请稍后重试。")
{
    public Task OpenAsync(BangumiRelationItem item, CancellationToken cancellation = default) =>
        OpenAsync(item is not null && CatalogIds.IsNumber(item.Id) &&
            Enum.IsDefined(item.Kind)
            ? item
            : null,
            "作品身份无效，请返回关联列表重试。", cancellation);

    protected override async Task<(BangumiSubjectDetailsResult Value,
        string? Warning)> ReadAsync(BangumiRelationItem item, bool refresh, CancellationToken token)
    {
        var result = await reader.LoadAsync(item.Id, item.Kind, refresh, token);
        if (!BangumiSubjectDetailsService.Valid(item.Id, item.Kind, result.Details))
            throw new BangumiRelationsException(MetadataFailure.InvalidResponse, "返回的作品身份或资料格式不一致。");
        return (result, result.Warning ?? (result.IsStale ? "当前显示之前读取的资料。" : ""));
    }

    protected override string Cancelled => Result is null ? "已取消读取，可重试或返回关联列表。" : "已取消刷新，保留上次资料。";

    protected override string FailureMessage(string message) => Result is null ? message : message + " 已保留上次资料。";
}
