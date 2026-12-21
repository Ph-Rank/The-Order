using System.Text;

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
        (1, "wish") => "想读",
        (1, "playing") => "在读",
        (1, "completed") => "读过",
        (2 or 6, "wish") => "想看",
        (2 or 6, "playing") => "在看",
        (2 or 6, "completed") => "看过",
        (3, "wish") => "想听",
        (3, "playing") => "在听",
        (3, "completed") => "听过",
        _ => GameProgress.Label(Status ?? GameProgress.Default)
    };
}

public sealed record SiteLibraryRecords(ImmutableArray<SiteLibraryRecord> Items, int Unavailable);

public interface ISiteLibraryReader
{
    Task<SiteLibraryRecords> ReadBangumiAsync(BangumiAccount account, BangumiAccessSnapshot access,
        CancellationToken cancellation);

    Task<SiteLibraryRecords> ReadVndbAsync(VndbAccount account, string token, CancellationToken cancellation);
}

public enum SiteLibraryMatch { Both, LocalOnly, RemoteOnly, Candidate, Conflict, Unknown }

public sealed record SiteLibraryRow(SiteLibraryMatch Match, SiteLibraryRecord? Remote,
    ImmutableArray<LibraryEntry> Local,
    string Reason, bool RatingDiffers = false, bool StatusDiffers = false)
{
    public string Summary => $"{Remote?.Title ?? Local[0].Name}  ·  {Reason}"
        + (RatingDiffers ? " · 评分不同" : "") + (Remote?.ConflictingStatus == true
            ? " · 远程状态冲突"
            : StatusDiffers ? " · 收藏状态不同" : "");
}

public sealed record SiteLibraryPreview(string Account, int RemoteCount, int Unavailable,
    ImmutableArray<SiteLibraryRow> Rows,
    CancellationToken AuthorizationChanged, DateTimeOffset? Expires);

public sealed class SiteLibraryReadback(BangumiAuthorization bangumi, VndbAuthorization vndb,
    ISiteLibraryReader reader, Func<CancellationToken, LibrarySnapshot> readSnapshot)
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
            try
            {
                records = await reader.ReadBangumiAsync(verified.Account, verified.Access,
                    scope.Token).ConfigureAwait(false);
            }
            catch (CollectionSyncException error) when (error.Failure == CollectionSyncFailure.Unauthorized)
            {
                bangumi.Access.Reject(verified.Access);
                throw;
            }
            if (!verified.Access.Authorized)
                throw new CollectionSyncException(CollectionSyncFailure.Unauthorized);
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
        var rows = Compare(site, readSnapshot(active.Token).Entries, records, active.Token);
        active.Token.ThrowIfCancellationRequested();
        return new(account, records.Items.Length, records.Unavailable, rows, changed, expires);
    }

    public static ImmutableArray<SiteLibraryRow> Compare(CollectionSite site, ImmutableArray<LibraryEntry> local,
        SiteLibraryRecords remote, CancellationToken cancellation = default)
    {
        var index = new LocalIndex(site, local, cancellation);
        var rows = ImmutableArray.CreateBuilder<SiteLibraryRow>();
        var repeated = index.FindRepeatedTitles(remote.Items, cancellation);
        foreach (var item in remote.Items)
        {
            cancellation.ThrowIfCancellationRequested();
            index.Match(item, repeated, rows);
        }
        index.AppendUnmatched(local, remote.Unavailable, rows, cancellation);
        return rows.ToImmutable();
    }

    // One comparison, one immutable set of inputs. A row may appear under
    // several remote candidates but must not also be reported as local-only.
    private sealed class LocalIndex
    {
        private readonly CollectionSite site;
        private readonly Dictionary<string, List<LibraryEntry>> confirmed = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<LibraryEntry>> hints = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<LibraryEntry>> titles = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string?> unmatched;

        public LocalIndex(CollectionSite site, ImmutableArray<LibraryEntry> entries, CancellationToken token)
        {
            this.site = site;
            unmatched = new(entries.Length, StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                var id = CollectionIdentity.Resolve(entry, site);
                unmatched.Add(entry.Id, id);
                if (id is not null)
                {
                    Add(confirmed, id, entry);
                    continue;
                }

                foreach (var hint in CollectionIdentity.CandidateWorkIds(entry, site).Distinct())
                    Add(hints, hint, entry);
                var work = entry.Metadata;
                var names = (work?.Aliases ?? []).Append(work?.Title).Append(work?.OriginalTitle).Append(entry.Name);
                foreach (var name in names.Where(n => !string.IsNullOrWhiteSpace(n))
                    .Select(n => Key(n!)).Distinct(StringComparer.OrdinalIgnoreCase))
                    Add(titles, name, entry);
            }
        }

        private static void Add(Dictionary<string, List<LibraryEntry>> index, string key, LibraryEntry entry)
        {
            if (!index.TryGetValue(key, out var entries)) index[key] = entries = [];
            entries.Add(entry);
        }

        private static string Key(string title) => title.Trim().Normalize(NormalizationForm.FormKC);

        private static IEnumerable<string> Names(SiteLibraryRecord item)
        {
            if (item.SubjectType != 4) yield break;
            var primary = string.IsNullOrWhiteSpace(item.Title) ? null : Key(item.Title);
            if (primary is not null) yield return primary;
            if (string.IsNullOrWhiteSpace(item.AlternativeTitle)) yield break;
            var other = Key(item.AlternativeTitle);
            if (!StringComparer.OrdinalIgnoreCase.Equals(primary, other)) yield return other;
        }

        public HashSet<string> FindRepeatedTitles(ImmutableArray<SiteLibraryRecord> records, CancellationToken token)
        {
            var repeated = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (titles.Count == 0) return repeated;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in records)
            {
                token.ThrowIfCancellationRequested();
                foreach (var name in Names(item))
                    if (!seen.Add(name)) repeated.Add(name);
            }
            return repeated;
        }

        public void Match(SiteLibraryRecord item, HashSet<string> repeated,
            ImmutableArray<SiteLibraryRow>.Builder rows)
        {
            confirmed.TryGetValue(item.WorkId, out var known);
            var (winner, manual) = ResolveOwner(item, known);
            if (winner is not null)
            {
                var zero = (winner.RatingAspects?.Average ?? winner.PersonalRating) == 0;
                rows.Add(new(SiteLibraryMatch.Both, item, [winner],
                    manual ? "两边都有 · 人工绑定" : "两边都有 · 站点编号一致",
                    CollectionUpdate.SiteRating(winner, site) != item.Rating || zero,
                    !item.ConflictingStatus && (item.Status ?? GameProgress.Default) != winner.Status));
                unmatched.Remove(winner.Id);
            }

            // A confirmed owner does not hide another entry's conflicting ID
            // or alias. Emit those separately and never auto-bind by title.
            var possible = hints.GetValueOrDefault(item.WorkId);
            var others = Alternatives(item, winner, known, possible);
            if (others.IsEmpty)
            {
                if (winner is null) rows.Add(new(SiteLibraryMatch.RemoteOnly, item, [], "仅远程有记录"));
                return;
            }

            var conflict = known is not null || possible is not null || others.Length > 1 ||
                Names(item).Any(repeated.Contains);
            var reason = item.SubjectType != 4 ? "关联冲突 · 远程条目不是游戏"
                : conflict ? "关联冲突 · 待核对" : "标题候选 · 待确认";
            rows.Add(new(conflict ? SiteLibraryMatch.Conflict : SiteLibraryMatch.Candidate, item, others, reason));
            foreach (var entry in others) unmatched.Remove(entry.Id);
        }

        private (LibraryEntry? Entry, bool Manual) ResolveOwner(SiteLibraryRecord item, List<LibraryEntry>? owners)
        {
            if (item.SubjectType != 4 || owners is null) return (null, false);
            LibraryEntry? bound = null;
            foreach (var entry in owners)
            {
                if (CollectionIdentity.Manual(entry, site) != item.WorkId) continue;
                if (bound is not null) return (null, false);
                bound = entry;
            }
            if (bound is not null) return (bound, true);
            return owners.Count == 1 ? (owners[0], false) : (null, false);
        }

        private ImmutableArray<LibraryEntry> Alternatives(SiteLibraryRecord item, LibraryEntry? winner,
            List<LibraryEntry>? known, List<LibraryEntry>? possible)
        {
            if (titles.Count == 0 && possible is null && (known is null || winner is not null && known.Count == 1))
                return [];
            IEnumerable<LibraryEntry> matches = known ?? [];
            if (winner is not null) matches = matches.Where(entry => entry.Id != winner.Id);
            if (possible is not null) matches = matches.Concat(possible);
            if (titles.Count != 0)
                foreach (var name in Names(item))
                    if (titles.TryGetValue(name, out var candidates)) matches = matches.Concat(candidates);
            return matches.DistinctBy(entry => entry.Id).ToImmutableArray();
        }

        public void AppendUnmatched(ImmutableArray<LibraryEntry> local, int unavailable,
            ImmutableArray<SiteLibraryRow>.Builder rows, CancellationToken token)
        {
            foreach (var entry in local)
            {
                token.ThrowIfCancellationRequested();
                if (!unmatched.TryGetValue(entry.Id, out var id)) continue;
                if (id is not null && confirmed[id].Count > 1)
                {
                    var duplicates = confirmed[id].ToImmutableArray();
                    rows.Add(new(SiteLibraryMatch.Conflict, null, duplicates, $"关联冲突 · 多部本地作品使用编号 {id}"));
                    foreach (var duplicate in duplicates) unmatched.Remove(duplicate.Id);
                    continue;
                }

                if (id is not null && unavailable == 0)
                    rows.Add(new(SiteLibraryMatch.LocalOnly, null, [entry], "仅本地有记录"));
                else
                    rows.Add(new(SiteLibraryMatch.Unknown, null, [entry],
                        id is null ? "待核对 · 缺少可靠站点编号" : "待核对 · 有远程记录不可见"));
            }
        }
    }
}
