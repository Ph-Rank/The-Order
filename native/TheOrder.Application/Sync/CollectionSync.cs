using System.Globalization;

namespace TheOrder.Application;

public enum CollectionSite { Vndb, Bangumi, NextMoe }

[Flags]
public enum CollectionFields { None = 0, Status = 1, Rating = 2, All = Status | Rating }

public sealed record CollectionEdit(LibraryEntry Entry, CollectionFields Fields)
{
    internal static CollectionEdit From(LibraryEntry entry, string previousStatus, double? previousRating,
        RatingAspects? previousAspects)
    {
        var fields = CollectionFields.None;
        if (entry.Status != previousStatus) fields |= CollectionFields.Status;
        if (entry.PersonalRating != previousRating || entry.RatingAspects != previousAspects)
            fields |= CollectionFields.Rating;
        return new(entry, fields);
    }
}

// The pending write stores a numeric status. NextMoe uses the Bangumi type as
// its pending code only; its wire format is the named state in the last column.
public sealed record CollectionProgress(string Local, int Vndb, int Bangumi, string NextMoe)
{
    private static readonly CollectionProgress[] Values =
    [
        new("wish",      5, 1, "wish"),
        new("completed", 2, 2, "done"),
        new("playing",   1, 3, "doing"),
        new("paused",    3, 4, "on_hold"),
        new("dropped",   4, 5, "dropped")
    ];

    public static CollectionProgress? ForLocal(string local) => Values.FirstOrDefault(row => row.Local == local);

    public static CollectionProgress? ForNextMoe(string state) => Values.FirstOrDefault(row => row.NextMoe == state);

    public int Code(CollectionSite site) => site == CollectionSite.Vndb ? Vndb : Bangumi;

    public static CollectionProgress? ForCode(CollectionSite site, int? code) =>
        Values.FirstOrDefault(row => row.Code(site) == code);
}

public sealed record CollectionUpdate(CollectionSite Site, string WorkId, int? Status, int? Rating)
{
    public RatingAspects? AspectScores { get; init; }

    public static CollectionUpdate? From(LibraryEntry entry, CollectionSite site,
        CollectionFields fields = CollectionFields.All)
    {
        var status = fields.HasFlag(CollectionFields.Status)
            ? CollectionProgress.ForLocal(entry.Status)?.Code(site)
            : null;
        var rating = fields.HasFlag(CollectionFields.Rating) ? SiteRating(entry, site) : null;
        if (status is null && rating is null) return null;
        var id = CollectionIdentity.Resolve(entry, site);
        return id is null ? null : new(site, id, status, rating)
        {
            AspectScores = site == CollectionSite.NextMoe && rating.HasValue ? entry.RatingAspects : null
        };
    }

    // An eight-aspect score is rounded once for all sites. A legacy single
    // score keeps its fraction when the destination has a finer scale.
    internal static int? SiteRating(LibraryEntry entry, CollectionSite site)
    {
        double? overall = entry.RatingAspects is { } aspects ? aspects.Rounded : entry.PersonalRating;
        if (overall is not (> 0 and <= 10)) return null;
        var scale = UnitsPerPoint(site);
        return Math.Max(scale, (int)Math.Round(overall.Value * scale, MidpointRounding.AwayFromZero));
    }

    private static int UnitsPerPoint(CollectionSite site) => site == CollectionSite.Vndb ? 10 : 1;

    public static double OutOfTen(CollectionSite site, int rating) => (double)rating / UnitsPerPoint(site);

    public CollectionUpdate? RetainCurrentFields(LibraryEntry current)
    {
        var latest = From(current, Site);
        if (latest?.WorkId != WorkId) return null;
        var status = Status == latest.Status ? Status : null;
        var rating = Rating == latest.Rating && AspectScores == latest.AspectScores ? Rating : null;
        return status is null && rating is null ? null : this with
        {
            Status = status,
            Rating = rating,
            AspectScores = rating.HasValue ? AspectScores : null
        };
    }

    public string Summary(string localStatus, double? localRating)
    {
        var site = SiteName(Site);
        var status = Status.HasValue ? GameProgress.Label(localStatus) : "沿用网站状态";
        var score = Rating is { } value
            ? $"{OutOfTen(Site, value).ToString("0.#", CultureInfo.InvariantCulture)} / 10"
            : localRating == 0 ? "网站不支持 0 分，沿用网站评分" : "沿用网站评分";
        if (AspectScores is not null) score = UiText.Format($"八维评分 · 总分 {score}");
        return $"{site}（{WorkId}） · {status} · {score}";
    }

    public static string SiteName(CollectionSite site) => site switch
    {
        CollectionSite.Vndb => "VNDB",
        CollectionSite.Bangumi => "番组计划",
        _ => "NextMoe"
    };
}

public interface IBangumiCollectionWriter
{
    Task WriteAsync(CollectionUpdate update, BangumiAccessSnapshot access, CancellationToken cancellation);
}

public sealed record NextMoeCollectionResult(bool StateSynced, bool RatingSynced, string? Error,
    string? MergedInto = null);

public interface INextMoeCollectionWriter
{
    Task<NextMoeCollectionResult> WriteAsync(CollectionUpdate update, OnlineAuthSnapshot expected,
        CancellationToken cancellation);
}

public enum CollectionSyncFailure
{
    InvalidToken,
    MissingPermission,
    Unauthorized,
    Offline,
    Timeout,
    RateLimited,
    Rejected,
    InvalidResponse,
    Storage,
    Changed,
    UnsupportedMediaType,
    CollectionUnavailable,
    MissingReadPermission,
    LibraryChanged
}

public sealed class CollectionSyncException(CollectionSyncFailure failure, int? httpStatus = null)
    : Exception(failure switch
    {
        CollectionSyncFailure.InvalidToken => "请输入 VNDB 生成的访问令牌。",
        CollectionSyncFailure.MissingReadPermission => "当前授权无法读取完整个人库。VNDB 令牌需要 listread 权限。",
        CollectionSyncFailure.LibraryChanged => "分页记录不一致，无法确认完整个人库。请重新读取。",
        CollectionSyncFailure.MissingPermission => "授权缺少列表写入权限，请在网站检查令牌权限。",
        CollectionSyncFailure.Unauthorized => "授权无效或已过期，请重新连接。",
        CollectionSyncFailure.Offline => "网络连接中断，请在网站核对同步结果。",
        CollectionSyncFailure.Timeout => "请求超时，请在网站核对同步结果。",
        CollectionSyncFailure.RateLimited => "网站请求过于频繁，请稍后重试。",
        CollectionSyncFailure.Rejected => "网站拒绝了请求，请检查作品关联和账号权限。",
        CollectionSyncFailure.CollectionUnavailable => "番组计划未找到可更新的收藏。请核对账号和作品，首次收藏时一并同步状态。",
        CollectionSyncFailure.UnsupportedMediaType => "网站拒绝了提交格式（HTTP 415）。",
        CollectionSyncFailure.Storage => "无法读取或保存本机的 VNDB 授权。",
        CollectionSyncFailure.Changed => "授权已变化，请重新确认同步目标。",
        CollectionSyncFailure.InvalidResponse when httpStatus.HasValue => $"网站返回了无法确认的结果（HTTP {httpStatus}）。",
        _ => "网站返回了无法确认的结果，请稍后重试。"
    })
{
    public CollectionSyncFailure Failure { get; } = failure;
    public int? HttpStatus { get; } = httpStatus;
}
