using TheOrder.Domain;

namespace TheOrder.Infrastructure.Recognition;

// No repository reference. Input is immutable and output is a suggestion, even at score 1.
public sealed class RecognitionEngine(ITitleIndex index, IRecognitionEvidenceReader evidenceReader,
    IRecognitionRanker ranker,
    IRecognitionCatalog? catalog = null, OnlineAuthContext? auth = null) : IRecognitionEngine
{
    public Task<RecognitionResult> RecognizeAsync(RecognitionEntrySnapshot input, Guid generation,
        bool online, bool includePe,
        Action<RecognitionJobState> progress, CancellationToken cancellation) => Task.Run(async () =>
    {
        cancellation.ThrowIfCancellationRequested();
        progress(RecognitionJobState.CollectingEvidence);
        var local = await evidenceReader.ReadAsync(input.EvidenceEntry, includePe, cancellation).ConfigureAwait(false);
        progress(RecognitionJobState.Matching);
        var identity = await IdentifyAsync(input.EvidenceEntry, local.Evidence, cancellation).ConfigureAwait(false);

        // An existing relation is just a candidate. It never authorizes a replacement.
        var works = new Dictionary<string, WorkMetadata>(StringComparer.Ordinal);
        var releases = new Dictionary<string, ImmutableArray<ReleaseIdentity>>(StringComparer.Ordinal);
        if (input.EvidenceEntry.Metadata is { } prior) works[prior.Id] = prior;
        string? message = "本地识别已完成，在线补充未启用。";
        OnlineAuthSnapshot? session = null;
        if (online && catalog != null)
        {
            progress(RecognitionJobState.Enriching);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            budget.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                if (auth != null) session = await auth.CaptureAsync(budget.Token).ConfigureAwait(false);
                using var epoch = CancellationTokenSource.CreateLinkedTokenSource(budget.Token,
                    session?.Changed ?? default);
                await EnrichAsync(catalog, identity, works, releases, epoch.Token).ConfigureAwait(false);
                epoch.Token.ThrowIfCancellationRequested();
                if (session is { } snapshot) auth!.Accept(snapshot, () => true);
                message = null;
            }
            catch (OnlineException error)
            {
                message = error.Message;
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                message = "在线补充已取消或凭据已变化，本地候选仍然保留。";
            }
        }

        cancellation.ThrowIfCancellationRequested();
        // On a network error keep partial results. A credential change instead
        // invalidates every online observation, including successful earlier pages.
        if (session is { } current && (current.Changed.IsCancellationRequested ||
            auth!.Generation != current.Generation))
        {
            works.Clear();
            releases.Clear();
            if (input.EvidenceEntry.Metadata is { } saved) works[saved.Id] = saved;
            message = "凭据已变化，请重新补充在线候选。";
            session = null;
        }

        var allCandidates = ranker.Rank(identity.Evidence, works.Values, releases, cancellation);
        var ranked = allCandidates.Take(RecognitionResult.MaxSuggestions).ToImmutableArray();
        if (works.Count >= RecognitionIdentity.MaxCandidates ||
            identity.LocalCandidates.Length >= RecognitionIdentity.MaxCandidates)
            ranked = [.. ranked.Select(candidate => candidate with
            {
                HighConfidence = false,
                Reason = candidate.Reason + "；候选达到上限，无法确认唯一性。"
            })];

        var result = new RecognitionResult(generation, input, local, identity, ranked, TitleMatching.AlgorithmVersion,
            RecognitionFingerprint.Identity(input.Entry), message != null, message, session?.Generation)
        {
            ReleaseContext = releases.ToImmutableDictionary(StringComparer.Ordinal)
        };
        if (allCandidates.Length > ranked.Length && AutomaticRecognitionPolicy.Select(result) != null)
            result = result with
            {
                AdditionalCompetitors = [.. allCandidates.Skip(ranked.Length).Select(c => RankingIdentity(c.Work))]
            };

        // Check again after ranking. The queue checks the same generation at publication.
        if (session is not { } finalSession) return result;
        try
        {
            return auth!.Accept(finalSession, () =>
            {
                cancellation.ThrowIfCancellationRequested();
                return result;
            });
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            return result.WithoutEnrichment();
        }
    }, cancellation);

    private async Task<RecognitionIdentity> IdentifyAsync(
        LibraryEntry entry, RecognitionEvidence evidence, CancellationToken cancellation)
    {
        try
        {
            return await RecognitionIdentityBuilder.BuildAsync(entry, evidence, index,
                cancellation).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            var fallback = evidence with
            {
                Titles = [.. evidence.Titles.Where(title => title.Source != "readme-heading")],
                Warnings = evidence.Warnings.Add("本地标题索引不可用，保留已读取的本地证据。")
            };
            var names = fallback.Titles.Where(title => title.Source != "sidecar").Select(title => title.Value);
            return new(fallback, [],
                [.. RecognitionIdentityBuilder.Names(names).Take(RecognitionIdentity.MaxQueries)],
                RecognitionIdentityBuilder.References(fallback.References.Select(id => id.Value)));
        }
    }

    private async Task EnrichAsync(
        IRecognitionCatalog online, RecognitionIdentity identity, Dictionary<string, WorkMetadata> works,
        Dictionary<string, ImmutableArray<ReleaseIdentity>> releases, CancellationToken token)
    {
        void Accept(IEnumerable<WorkMetadata> candidates)
        {
            token.ThrowIfCancellationRequested();
            foreach (var candidate in candidates.Take(RecognitionIdentity.MaxCandidates))
            {
                if (works.Count >= RecognitionIdentity.MaxCandidates && !works.ContainsKey(candidate.Id))
                    break;
                works[candidate.Id] = candidate;
            }
        }

        var references = RetrievalReferences(identity);
        if (!references.IsEmpty)
            Accept(await online.ResolveReferencesAsync(references, token).ConfigureAwait(false));
        var exactQueries = identity.Evidence.Titles.Where(title => TitleMatching.IdentitySource(title.Source))
            .Select(title => TitleMatching.IndexKey(title.Value)).ToHashSet(StringComparer.Ordinal);
        var singletonQueries = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var query in identity.Queries.Take(RecognitionIdentity.MaxQueries))
        {
            token.ThrowIfCancellationRequested();
            var page = await online.SearchAsync(query, null, token).ConfigureAwait(false);
            Accept(page.Items);
            // A longer literal query can find a sparse card before an unrelated
            // alias wins a shorter search. Use this signal for scheduling only.
            var key = TitleMatching.IndexKey(query);
            if (page.NextCursor == null && key.Length >= 8 && exactQueries.Contains(key) &&
                page.Items.DistinctBy(work => work.Id).Take(2).ToArray() is [var single])
                singletonQueries[single.Id] = Math.Max(singletonQueries.GetValueOrDefault(single.Id), key.Length);
        }

        var preliminary = ranker.Rank(identity.Evidence, works.Values, cancellation: token);
        foreach (var candidate in SelectDetails(preliminary, references, singletonQueries))
        {
            token.ThrowIfCancellationRequested();
            var detail = await online.DetailsAsync(candidate.Work.Id, false, token).ConfigureAwait(false);
            works.Remove(candidate.Work.Id);
            Accept([detail]);
            releases[detail.Id] = await online.ReleasesAsync(detail.Id, token).ConfigureAwait(false);
        }
    }

    private static ImmutableArray<string> RetrievalReferences(RecognitionIdentity identity)
    {
        // Exact homonyms cannot supply an identity proof, but their different index
        // identifiers can retrieve alternatives a literal title search never returns.
        // Give each row a first identifier before spending slots on its other sources.
        var homonymIds = identity.Evidence.Homonyms.IsDefaultOrEmpty ? [] :
            identity.Evidence.Homonyms.SelectMany(h => h.Identities).ToHashSet(StringComparer.Ordinal);
        var indexRows = identity.LocalCandidates.Where(c => !c.Exact || c.Record.References.Any(homonymIds.Contains))
            .Select(c => RecognitionIdentityBuilder.References(c.Record.References)).ToArray();
        return identity.References.Concat(indexRows.Where(r => !r.IsEmpty).Select(r => r[0]))
            .Concat(indexRows.SelectMany(r => r)).Distinct(StringComparer.Ordinal).Take(8).ToImmutableArray();
    }

    private static RankedRecognitionCandidate[] SelectDetails(
        ImmutableArray<RankedRecognitionCandidate> preliminary, ImmutableArray<string> retrievalReferences,
        Dictionary<string, int> singletonQueries)
    {
        // Resolve/search can return an index-referenced card without any official titles.
        // Its weak card score cannot rule out the work before fetching that missing detail.
        // This changes bounded retrieval only; inferred index IDs still grant no write or
        // ranking authority, and the complete candidates must pass the same final checks.
        static bool Incomplete(WorkMetadata work) => !(work.TitleEvidence ?? [])
            .Any(t => !t.IsMachine && t.Kind is "official" or "original" or "latin");
        int longestStrongSupport = preliminary.Where(c => !c.Vetoed && c.Confidence > .9).SelectMany(c => c.Evidence)
            .Where(e => e.Exact && e.Conflict is null && e.Version == "same" && TitleMatching.IdentitySource(e.Source))
            .Select(e => TitleMatching.IndexKey(e.ObservedTitle).Length).DefaultIfEmpty().Max();
        var specificIncomplete = preliminary.Where(c => !c.Vetoed && Incomplete(c.Work) &&
            singletonQueries.GetValueOrDefault(c.Work.Id) > longestStrongSupport)
            .OrderByDescending(c => singletonQueries[c.Work.Id]);
        var requestedReferences = retrievalReferences.ToHashSet(StringComparer.Ordinal);
        var incompleteReferenced = preliminary.Where(c => !c.Vetoed && Incomplete(c.Work)
            && c.Work.References.Any(r => requestedReferences.Contains(r.Source + ":" + r.Id)));
        // Only repair weak-card retrieval when there is no strong compatible title.
        // A reference returned for a parent/related edition must not displace the
        // already strongest edition candidates. The two-detail budget is unchanged.
        var retrievalOrder = preliminary.Any(c => !c.Vetoed && c.Confidence > .9)
            ? preliminary : incompleteReferenced.Concat(preliminary);
        return specificIncomplete.Concat(retrievalOrder).DistinctBy(c => c.Work.Id).Take(2).ToArray();
    }

    private static WorkMetadata RankingIdentity(WorkMetadata work) =>
        new(work.Id, work.Title, work.OriginalTitle, work.Aliases,
        work.TitleEvidence, null, null, null, "", null, null, work.Developers, [], [], [],
        [.. work.References.Select(r => r with { Url = null })], null, null, work.FetchedAt)
        { CatalogIdentity = work.CatalogIdentity };
}
