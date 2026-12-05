using System.Collections.Immutable;
using System.Text;
using TheOrder.Domain;

namespace TheOrder.Application;

public sealed record SiteLibraryLabel(int? Id, string Name);
public sealed record SiteLibraryRelease(string Id, int Status);

public sealed record SiteLibraryRecord(string WorkId, string Title, string AlternativeTitle, int SubjectType,
    int? Rating, string? Status, ImmutableArray<SiteLibraryLabel> Labels)
{
    public bool ConflictingStatus { get; init; }
    public string? Notes { get; init; }
    public bool? IsPrivate { get; init; }
    public int? Episodes { get; init; }
    public int? Volumes { get; init; }
    public DateTimeOffset? Updated { get; init; }
    public DateTimeOffset? Added { get; init; }
    public DateTimeOffset? Voted { get; init; }
    public string? Started { get; init; }
    public string? Finished { get; init; }
    public ImmutableArray<SiteLibraryRelease> Releases { get; init; } = [];
    public string StatusLabel => ConflictingStatus ? "多个状态 · 待核对" : (SubjectType, Status) switch
    {
        (1, "wish") => "想读", (1, "playing") => "在读", (1, "completed") => "读过",
        (2 or 6, "wish") => "想看", (2 or 6, "playing") => "在看", (2 or 6, "completed") => "看过",
        (3, "wish") => "想听", (3, "playing") => "在听", (3, "completed") => "听过",
        _ => GameProgress.Label(Status ?? GameProgress.Default)
    };
}

public sealed record SiteLibraryRecords(ImmutableArray<SiteLibraryRecord> Items, int Unavailable);
public interface ISiteLibraryReader
{
    Task<SiteLibraryRecords> ReadBangumiAsync(BangumiAccount account, BangumiAccessSnapshot access, CancellationToken cancellation);
    Task<SiteLibraryRecords> ReadVndbAsync(VndbAccount account, string token, CancellationToken cancellation);
}

public enum SiteLibraryMatch { Both, LocalOnly, RemoteOnly, Candidate, Conflict, Unknown }
public sealed record SiteLibraryRow(SiteLibraryMatch Match, SiteLibraryRecord? Remote, ImmutableArray<LibraryEntry> Local,
    string Reason, bool RatingDiffers = false, bool StatusDiffers = false)
{
    public string Summary => $"{Remote?.Title ?? Local[0].Name}  ·  {Reason}"
        + (RatingDiffers ? " · 评分不同" : "") + (Remote?.ConflictingStatus == true ? " · 远程状态冲突" : StatusDiffers ? " · 收藏状态不同" : "");
}

public sealed record SiteLibraryPreview(string Account, int RemoteCount, int Unavailable, ImmutableArray<SiteLibraryRow> Rows,
    CancellationToken AuthorizationChanged, DateTimeOffset? Expires);

public sealed class SiteLibraryReadback(BangumiAuthorization bangumi, VndbAuthorization vndb, ISiteLibraryReader reader, IPersonalSyncLibrary library)
{
    public const int PageSize = 50; // Bangumi's maximum page size.

    public async Task<SiteLibraryPreview> ReadAsync(CollectionSite site, CancellationToken cancellation)
    {
        SiteLibraryRecords records;
        string account;
        CancellationToken changed;
        DateTimeOffset? expires = null;
        if (site == CollectionSite.Bangumi)
        {
            var verified = await bangumi.VerifyLibraryAccessAsync(cancellation).ConfigureAwait(false);
            account = verified.Account.Username;
            changed = verified.Access.Changed;
            expires = verified.Access.Expiration;
            using var scope = CancellationTokenSource.CreateLinkedTokenSource(changed, cancellation);
            try { records = await reader.ReadBangumiAsync(verified.Account, verified.Access, scope.Token).ConfigureAwait(false); }
            catch (CollectionSyncException error) when (error.Failure == CollectionSyncFailure.Unauthorized)
            { bangumi.Access.Reject(verified.Access); throw; }
            if (!verified.Access.Authorized) throw new CollectionSyncException(CollectionSyncFailure.Unauthorized);
        }
        else if (site == CollectionSite.Vndb)
        {
            var verified = await vndb.ReadLibraryAsync(reader, cancellation).ConfigureAwait(false);
            account = verified.Account.Username;
            changed = verified.Changed;
            records = verified.Records;
        }
        else throw new ArgumentOutOfRangeException(nameof(site));

        using var active = CancellationTokenSource.CreateLinkedTokenSource(changed, cancellation);
        active.Token.ThrowIfCancellationRequested();
        var entries = await library.SnapshotAsync(active.Token).ConfigureAwait(false);
        var rows = Compare(site, entries, records, active.Token);
        active.Token.ThrowIfCancellationRequested();
        return new(account, records.Items.Length, records.Unavailable, rows, changed, expires);
    }

    public static ImmutableArray<SiteLibraryRow> Compare(CollectionSite site, ImmutableArray<LibraryEntry> local,
        SiteLibraryRecords remote, CancellationToken cancellation = default)
    {
        var known = new Dictionary<string, List<LibraryEntry>>(StringComparer.Ordinal);
        var uncertainIds = new Dictionary<string, List<LibraryEntry>>(StringComparer.Ordinal);
        var names = new Dictionary<string, List<LibraryEntry>>(StringComparer.OrdinalIgnoreCase);
        var ids = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var entry in local)
        {
            cancellation.ThrowIfCancellationRequested();
            var id = CollectionUpdate.WorkIdFor(entry, site);
            ids.Add(entry.Id, id);
            if (id is not null) Add(known, id, entry);
            else
            {
                foreach (var hint in CollectionUpdate.CandidateWorkIds(entry, site).Distinct()) Add(uncertainIds, hint, entry);
                var work = entry.Metadata;
                foreach (var name in (work?.Aliases ?? []).Append(work?.Title).Append(work?.OriginalTitle).Append(entry.Name)
                    .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => Key(n!)).Distinct(StringComparer.OrdinalIgnoreCase))
                    Add(names, name, entry);
            }
        }
        var rows = ImmutableArray.CreateBuilder<SiteLibraryRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var ambiguousNames = remote.Items.Where(r => r.SubjectType == 4)
            .SelectMany(r => RemoteNames(r).Distinct(StringComparer.OrdinalIgnoreCase))
            .GroupBy(n => n, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1)
            .Select(g => g.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var item in remote.Items)
        {
            cancellation.ThrowIfCancellationRequested();
            var certain = known.GetValueOrDefault(item.WorkId) ?? [];
            var hints = uncertainIds.GetValueOrDefault(item.WorkId) ?? [];
            var titles = item.SubjectType == 4 ? RemoteNames(item).SelectMany(n => names.GetValueOrDefault(n) ?? []) : [];
            var possible = hints.Concat(titles).DistinctBy(e => e.Id).ToImmutableArray();
            var manual = certain.Where(e => (site == CollectionSite.Bangumi ? e.CollectionBindings?.Bangumi : e.CollectionBindings?.Vndb) == item.WorkId).ToArray();
            var winner = item.SubjectType != 4 ? null : manual.Length == 1 ? manual[0] : certain.Count == 1 ? certain[0] : null;
            if (winner is not null)
            {
                var projection = CollectionUpdate.From(winner, site);
                var zero = (winner.RatingAspects?.Average ?? winner.PersonalRating) == 0;
                rows.Add(new(SiteLibraryMatch.Both, item, [winner], manual.Length == 1 ? "两边都有 · 人工绑定" : "两边都有 · 站点编号一致",
                    projection?.Rating != item.Rating || zero, !item.ConflictingStatus && (item.Status ?? GameProgress.Default) != winner.Status));
                seen.Add(winner.Id);
            }
            var others = certain.Where(e => e.Id != winner?.Id).Concat(possible).DistinctBy(e => e.Id).ToImmutableArray();
            if (!others.IsEmpty)
            {
                var conflict = certain.Count > 0 || hints.Count > 0 || others.Length > 1 || RemoteNames(item).Any(ambiguousNames.Contains);
                rows.Add(new(conflict ? SiteLibraryMatch.Conflict : SiteLibraryMatch.Candidate, item, others,
                    item.SubjectType != 4 ? "关联冲突 · 远程条目不是游戏" : conflict ? "关联冲突 · 待核对" : "标题候选 · 待确认"));
                foreach (var entry in others) seen.Add(entry.Id);
            }
            else if (winner is null) rows.Add(new(SiteLibraryMatch.RemoteOnly, item, [], "仅远程有记录"));
        }
        foreach (var entry in local)
        {
            cancellation.ThrowIfCancellationRequested();
            if (seen.Contains(entry.Id)) continue;
            var id = ids[entry.Id];
            if (id is not null && known[id].Count > 1)
            {
                var duplicates = known[id].ToImmutableArray();
                rows.Add(new(SiteLibraryMatch.Conflict, null, duplicates, $"关联冲突 · 多部本地作品使用编号 {id}"));
                foreach (var duplicate in duplicates) seen.Add(duplicate.Id);
                continue;
            }
            var certain = id is not null && remote.Unavailable == 0;
            rows.Add(new(certain ? SiteLibraryMatch.LocalOnly : SiteLibraryMatch.Unknown, null, [entry],
                certain ? "仅本地有记录" : ids[entry.Id] is null ? "待核对 · 缺少可靠站点编号" : "待核对 · 有远程记录不可见"));
        }
        return rows.ToImmutable();

        static string Key(string title) => title.Trim().Normalize(NormalizationForm.FormKC);
        static IEnumerable<string> RemoteNames(SiteLibraryRecord item) => new[] { item.Title, item.AlternativeTitle }
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(Key);
        static void Add(Dictionary<string, List<LibraryEntry>> index, string key, LibraryEntry entry)
        {
            if (!index.TryGetValue(key, out var entries)) index[key] = entries = [];
            entries.Add(entry);
        }
    }
}
