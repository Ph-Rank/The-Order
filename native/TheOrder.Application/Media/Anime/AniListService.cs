namespace TheOrder.Application;

public sealed partial class AniListService(IAniListProvider provider, IMediaIdentityDecisions identityDecisions,
    IMediaMetadataCache<AniListCacheValue>? disk = null,
    Func<DateTimeOffset>? clock = null,
    IBookOutletSupplementProvider? bookSupplementProvider = null) : MediaUserLinkService(identityDecisions, clock,
        "已保存的关联身份不可验证，未自动匹配。"), IAniListDetailsReader, IBookOutletSupplementReader
{
    public static readonly TimeSpan FreshFor = TimeSpan.FromHours(24), SearchFreshFor = TimeSpan.FromHours(6),
        MaximumStaleAge = TimeSpan.FromDays(14);
    private readonly MediaMetadataMemory<AniListCacheValue, AniListException> memory = new(
        disk, clock, MaximumStaleAge, AniListValidation.Cache, static (key, now) => new(key, now, Rejected: true),
        static () => new(MetadataFailure.InvalidResponse, "AniList 资料格式不一致。"),
        static e => "暂时无法更新，显示之前读取的 AniList 资料。");

    public Task<AniListMatch> MatchAsync(AniListSource source, string? query, bool refresh,
        CancellationToken cancellation)
        => MatchCoreAsync(source, query, refresh, true, cancellation);

    public Task<AniListMatch> FindCandidatesAsync(AniListSource source, bool refresh, CancellationToken cancellation)
        => MatchCoreAsync(source, null, refresh, false, cancellation);

    private async Task<AniListMatch> MatchCoreAsync(AniListSource source, string? query, bool refresh,
        bool allowBinding, CancellationToken cancellation)
    {
        if (!source.IsValid) throw new InvalidDataException("Bangumi 作品身份无效。");
        var context = MediaIdentityContext.From(source);
        var user = await ReadDecisions(context, cancellation).ConfigureAwait(false);
        AniListMatch Selected(MediaIdentityDecisionDocument document, ImmutableArray<AniListMedia> candidates)
        {
            var d = document.Confirmed!;
            return new(candidates, new(source.Fingerprint,
                int.Parse(d.Target.Id, System.Globalization.CultureInfo.InvariantCulture), source.Kind, d.Evidence)
            {
                NeedsReview = source.HasAmbiguousExternalIdentity || MediaIdentityDecisionRules.NeedsReview(context, d),
                ConfirmedFormat = d.TargetFormat,
                IsUserDecision = true
            },
                "使用独立保存的用户关联；资料变化不会自动改绑。")
            { Decisions = document };
        }
        async Task<AniListMatch> Finish(AniListMatch result)
        {
            // Provider/cache awaits may finish after a manual decision. Always
            // re-read the user component before returning an automatic result.
            var current = await ReadDecisions(context, cancellation).ConfigureAwait(false);
            if (allowBinding && query is null && current.Confirmed is not null)
                return Selected(current, result.Candidates);
            if (result.Binding is { } b && (current.HasLegacyConflict || current.Revision != user.Revision
                || current.Rejects(new("AniList", source.Kind == AniListMediaKind.Anime
                    ? "Anime"
                    : "Manga", b.MediaId.ToString(System.Globalization.CultureInfo.InvariantCulture)))))
                result = result with { Binding = null, Notice = "已保留你的关联决定；请核对候选，不会重新自动接受已排除的条目。" };
            return result with { Decisions = current };
        }
        if (allowBinding && query is null && user.Confirmed is not null) return Selected(user, []);
        // Automatic proofs are disposable hints. Reuse the candidate/details
        // caches below with their own TTL/completeness checks, never a permanent
        // binding shortcut that could bypass a refresh or newer partial search.
        if (allowBinding && query is null && !user.HasLegacyConflict && !source.HasAmbiguousExternalIdentity &&
            source.ExternalLinks.Length > 0)
        {
            var references = source.ExternalLinks.Select(x =>
            {
                AniListReference.TryParse(x, out var r);
                return r!;
            }).Distinct().ToArray();
            var values = new List<AniListMedia>();
            foreach (var reference in references.Take(2))
                values.Add(await provider.ResolveAsync(reference, cancellation).ConfigureAwait(false));
            if (values.Select(x => x.Id).Distinct().Count() == 1 && !AniListMatching.Assess(source, values[0]).Conflict)
                return await Finish(new(values.ToImmutableArray(),
                    new(source.Fingerprint, values[0].Id, source.Kind, "Bangumi 明确外部编号"))).ConfigureAwait(false);
            return await Finish(new(values.DistinctBy(x => x.Id).ToImmutableArray(), null, "外部编号证据存在差异，请核对候选。"))
                .ConfigureAwait(false);
        }
        var queryHash = Sha256Hex.Utf8(query ?? "")[..16];
        var key = "search:" + source.Fingerprint + ":" + queryHash;
        var result = await memory.LoadAsync(key, refresh, SearchFreshFor, async token =>
        {
            var candidates = await provider.SearchCandidatesAsync(source, query, token).ConfigureAwait(false);
            return new AniListCacheValue(key, Now, Search: candidates.Items?.ToImmutableArray())
            {
                SearchComplete = candidates.Complete
            };
        }, cancellation).ConfigureAwait(false);
        var rows = result.Value.Search ?? throw new AniListException(MetadataFailure.InvalidResponse,
            "AniList 资料格式不一致。");
        if (allowBinding && query is null && !user.HasLegacyConflict && !result.Stale && result.Value.SearchComplete
            && AniListMatching.AutomaticCandidate(source, rows) is { } winner &&
            !user.Rejects(MediaIdentityDecisionRules.Target(winner)))
        {
            try
            {
                var details = await LoadAsync(winner.Id, winner.Kind, false, 1, cancellation).ConfigureAwait(false);
                if (!details.IsStale && AniListMatching.Assess(source, details.Details.Media).StrongEvidence)
                {
                    var proof = new AniListBinding(source.Fingerprint, winner.Id, source.Kind,
                        "自动关联 · 唯一候选的标题、发行形式及首播日期一致"
                        + (source.Episodes is { } eps && details.Details.Media.Episodes is { } count && eps != count
                            ? "（集数口径相差1集）"
                            : ""))
                    { AutomaticPolicyVersion = 1 };
                    var value = new AniListCacheValue("binding:" + proof.SourceFingerprint, Now, Binding: proof);
                    await memory.WriteProofAsync(value, cancellation).ConfigureAwait(false);
                    return await Finish(new(rows, proof, result.Warning)).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is AniListException or IOException or UnauthorizedAccessException)
            {
                return await Finish(new(rows, null, "暂时无法核实或保存自动关联，请核对候选；Bangumi 资料仍可浏览。")).ConfigureAwait(false);
            }
        }
        return await Finish(new(rows, null,
            user.HasLegacyConflict ? "历史关联证据不完整或冲突，原记录已独立保留，请手动核对。" : source.HasAmbiguousExternalIdentity
            ? "来源外部编号不完整或有歧义，未自动关联；请先核对来源记录。"
            : result.Warning ?? (!result.Value.SearchComplete && rows.Length > 0
                ? "候选检索可能不完整，请核对后选择。"
                : null))).ConfigureAwait(false);
    }

    public async Task<AniListResult> LoadAsync(int id, AniListMediaKind kind, bool refresh,
        int peoplePage, CancellationToken cancellation)
    {
        if (id <= 0 || !Enum.IsDefined(kind) || !AniListValidation.PeoplePage(peoplePage))
            throw new InvalidDataException("AniList 作品身份无效。");
        var key = $"media:{(int)kind}:{id}:{peoplePage}";
        var result = await memory.LoadAsync(key, refresh, FreshFor, async token => new(key, Now,
            Details: await provider.FetchAsync(id, kind, peoplePage, token).ConfigureAwait(false)),
            cancellation).ConfigureAwait(false);
        var details = result.Value.Details!;
        if (details.Media.Id != id || details.Media.Kind != kind || details.PeoplePage != peoplePage)
            throw new AniListException(MetadataFailure.InvalidResponse, "AniList 缓存身份不一致。");
        return new(details, result.Cached, result.Stale, result.Warning);
    }

    public Task<MediaIdentityDecisionDocument> ConfirmAsync(AniListSource source, AniListDetails details,
        long expectedRevision, CancellationToken cancellation)
    {
        if (!source.IsValid || !AniListValidation.Details(details) ||
            !AniListMatching.Assess(source, details.Media).ManualCompatible)
            throw new InvalidDataException("作品类型或发行证据不一致，未保存此关联。");
        return SetDecisionAsync(MediaIdentityContext.From(source), MediaIdentityDecisionRules.Target(details.Media),
            MediaIdentityDecisionKind.Confirmed,
            details.Media.Format, null, "用户核对确认 · Bangumi → AniList（手动选择，非自动匹配）", expectedRevision, cancellation);
    }

    public Task<MediaIdentityDecisionDocument> RejectAsync(AniListSource source, AniListMedia media,
        long expectedRevision, CancellationToken cancellation)
    {
        if (!source.IsValid || !AniListValidation.Media(media) || source.Kind != media.Kind)
            throw new InvalidDataException("排除条目的媒体身份无效。");
        return SetDecisionAsync(MediaIdentityContext.From(source), MediaIdentityDecisionRules.Target(media),
            MediaIdentityDecisionKind.Rejected,
            media.Format, null, "用户排除此条目 · 不再自动关联", expectedRevision, cancellation);
    }

    public Task<MediaIdentityDecisionDocument> RevokeAsync(AniListSource source, int expectedMediaId,
        long expectedRevision, CancellationToken cancellation)
    {
        if (!source.IsValid || expectedMediaId <= 0) throw new InvalidDataException("待解除的关联身份无效。");
        return RevokeDecisionAsync(MediaIdentityContext.From(source),
            expectedMediaId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "已保存的关联已经改变，请重新读取后再解除。", "用户解除已保存关联 · 不再自动接受", expectedRevision, cancellation);
    }
}
