using TheOrder.Domain;

namespace TheOrder.Infrastructure.Recognition;

public static class RecognitionIdentityBuilder
{
    public static ImmutableArray<string> Names(IEnumerable<string> values)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return [.. values.Select(TitleMatching.Prepared)
            .Where(v => TitleMatching.IndexKey(v) is { Length: > 0 } key && seen.Add(key)).Take(8)];
    }

    // Keep up to two identifiers per preferred source before filling any remaining slots in input order.
    private static readonly string[] ReferencePriority = ["vndb:", "bangumi:", "steam:"];

    public static ImmutableArray<string> References(IEnumerable<string> values)
    {
        var unique = values.Select(LocalEvidenceParser.NormalizeReference).OfType<string>()
            .Distinct(StringComparer.Ordinal).Take(128).ToArray();
        if (unique.Length <= 1) return [.. unique];

        var result = ImmutableArray.CreateBuilder<string>(8);
        foreach (var prefix in ReferencePriority)
        {
            int count = 0;
            foreach (var id in unique)
            {
                if (!id.StartsWith(prefix, StringComparison.Ordinal)) continue;
                result.Add(id);
                if (++count == 2) break;
            }
        }
        foreach (var id in unique)
        {
            if (result.Count == 8) break;
            if (!result.Contains(id)) result.Add(id);
        }
        return result.ToImmutable();
    }

    public static async Task<RecognitionIdentity> BuildAsync(LibraryEntry entry, RecognitionEvidence evidence,
        ITitleIndex index, CancellationToken cancellation)
    {
        var readme = await index.FindReadmeTitlesAsync([.. evidence.Titles.Where(t => t.Source == "readme-heading")
            .Select(t => t.Value)], cancellation).ConfigureAwait(false);
        var titles = new TitleMatching.Batch(cancellation);
        evidence = evidence with { Titles = CollectTitles(evidence.Titles, readme, titles) };
        var packages = evidence.Titles.Where(t => t.Source == "folder")
            .Select(t => LocalQueryVariants.ReleaseFolder(t.Value)?.Title).OfType<string>()
            .Distinct(StringComparer.Ordinal).Take(3).ToArray();

        var matches = await index.FindAsync(LookupNames(evidence.Titles, packages), cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        var (exact, trustedRows) = IndexEvidence(evidence, packages, matches, titles);
        var primary = PrimaryNames(entry.Name, evidence.Titles);
        var queries = Queries(primary, packages, trustedRows);

        // Near matches are only for recall. Never use them as observed names, exact proofs or local IDs.
        var similar = matches.Length >= RecognitionIdentity.MaxCandidates
            ? []
            : await index.FindSimilarAsync([.. primary.Take(3)], cancellation).ConfigureAwait(false);
        var candidates = matches.Concat(similar.Where(s => !matches.Any(m => m.Row == s.Row)))
            .Take(RecognitionIdentity.MaxCandidates).ToImmutableArray();
        return new(exact, candidates, queries, RetrievalIds(exact, entry));
    }

    private static ImmutableArray<LocalTitleEvidence> CollectTitles(ImmutableArray<LocalTitleEvidence> source,
        ImmutableArray<string> readme, TitleMatching.Batch titles)
    {
        // Keep the source of each local observation when expanding title spellings.
        var local = source.Where(t => t.Source != "readme-heading")
            .Select(t => t.Source == "sidecar"
                ? t
                : t with { Value = LocalTitleCleaner.Clean(t.Value, t.Source) }).ToArray();
        var namedEditions = local.Where(t => TitleMatching.IdentitySource(t.Source) &&
            t.Source is not ("custom-name" or "readme-title"))
            .Select(t => t.Value).Where(t => titles.BaseKey(t).Length >= 2 && !titles.Identity(t).IsEmpty).ToArray();
        // Readme headings are substring matches. A launcher name in the text can mention the
        // base work; a more specific physical title keeps that inferred name from taking over.
        bool LessSpecificReadme(string title) => namedEditions.Any(t => titles.BaseKey(t) == titles.BaseKey(title)
            && titles.Identity(t).IsProperSupersetOf(titles.Identity(title)));
        var inferred = readme.Select(LocalTitleCleaner.Clean).Where(t => !LessSpecificReadme(t))
            .Select(t => new LocalTitleEvidence(t, "readme-title"));
        return [.. local.Concat(inferred).Distinct().Take(RecognitionEvidence.MaxTitles)];
    }

    private static ImmutableArray<string> LookupNames(ImmutableArray<LocalTitleEvidence> titles, string[] packages)
    {
        // Script variants can find rows but cannot establish their provenance.
        var names = Names(titles.Where(t => t.Source != "sidecar").Select(t => t.Value));
        return [.. names.Concat(packages).Concat(names.SelectMany(LocalQueryVariants.Chinese))
            .DistinctBy(TitleMatching.IndexKey, StringComparer.Ordinal).Take(24)];
    }

    private static (RecognitionEvidence Evidence, ImmutableArray<IndexCandidate> Trusted) IndexEvidence(
        RecognitionEvidence evidence, string[] packages, ImmutableArray<IndexCandidate> matches, TitleMatching.Batch titles)
    {
        // Only one unambiguous, unsaturated identity can contribute index proofs.
        // An unrelated row with no reference cannot corroborate another unknown row.
        var identities = matches.Select(m => (m.ObservedTitle,
            Id: References(m.Record.References).FirstOrDefault() ?? "unknown:" + m.Row)).ToArray();
        bool ambiguous = identities.Length > 1 && identities.Any(row => row.Id != identities[0].Id);
        var saturated = matches.Length >= RecognitionIdentity.MaxCandidates;
        var trustedRows = ambiguous || saturated || matches.Any(Superseded) ? [] : matches;
        var homonyms = ambiguous ? Homonyms(evidence.Titles, packages, identities) : [];
        if (saturated)
            evidence = evidence with
            {
                Warnings = evidence.Warnings.Add("本地同名候选达到上限，无法判断唯一性，请手动核对。")
            };

        // Preserve the cap even when no row is trustworthy.
        var inferred = trustedRows.IsEmpty ? [] : NewReferences(evidence.References, trustedRows);
        var result = evidence with
        {
            References = [.. evidence.References.Concat(inferred).Take(RecognitionEvidence.MaxReferences)],
            IndexProofs = trustedRows.IsEmpty ? [] : Proofs(evidence.Titles, trustedRows),
            Homonyms = homonyms
        };
        return (result, trustedRows);

        // A base-game row must not supply identifiers for a named local edition.
        bool Superseded(IndexCandidate row) => evidence.Titles.Any(t => TitleMatching.IdentitySource(t.Source)
            && titles.BaseKey(t.Value) is { Length: >= 2 } key && key == titles.BaseKey(row.ObservedTitle)
            && !titles.Identity(t.Value).IsSubsetOf(titles.Identity(row.ObservedTitle))
            && !row.Record.Names.Any(n => titles.Exact(t.Value, n, requireDistinctive: false)));
    }

    private static IEnumerable<ReferenceEvidence> NewReferences(ImmutableArray<ReferenceEvidence> observed,
        ImmutableArray<IndexCandidate> rows)
    {
        // At most one inferred id per source. Prefer an independent local observation if available.
        static string Source(string id) => id.Split(':', 2)[0];
        var seen = observed.Where(r => r.Source != "sidecar").Select(r => Source(r.Value))
            .ToHashSet(StringComparer.Ordinal);
        foreach (var id in References(rows.SelectMany(m => m.Record.References)))
            if (seen.Add(Source(id))) yield return new(id, "title-index");
    }

    private static ImmutableArray<TitleIndexProof> Proofs(ImmutableArray<LocalTitleEvidence> titles,
        ImmutableArray<IndexCandidate> rows)
    {
        var observed = titles.Where(t => t.Source is not ("sidecar" or "readme-title"))
            .Select(t => (Title: t, Key: TitleMatching.IndexKey(t.Value))).ToArray();
        var proofs = ImmutableArray.CreateBuilder<TitleIndexProof>();
        foreach (var row in rows)
        {
            var keys = row.Record.Names.Select(TitleMatching.IndexKey).ToHashSet(StringComparer.Ordinal);
            foreach (var (title, key) in observed)
            {
                if (!keys.Contains(key)) continue;
                proofs.Add(new(title.Value, title.Source, [.. row.Record.Names.Take(30)],
                    References(row.Record.References)));
                if (proofs.Count == 20) return proofs.ToImmutable();
            }
        }
        return proofs.ToImmutable();
    }

    private static ImmutableArray<TitleHomonym> Homonyms(ImmutableArray<LocalTitleEvidence> titles, string[] packages,
        (string ObservedTitle, string Id)[] identities)
    {
        // A remote search may return only one of several works sharing a title.
        var index = identities.ToLookup(row => TitleMatching.IndexKey(row.ObservedTitle), row => row.Id,
            StringComparer.Ordinal);
        var physical = titles.Where(t => t.Source != "sidecar")
            .Concat(packages.Select(n => new LocalTitleEvidence(n, "folder")));
        var collisions = ImmutableArray.CreateBuilder<TitleHomonym>();
        foreach (var title in physical)
        {
            var candidates = LocalQueryVariants.Chinese(title.Value).Prepend(title.Value)
                .SelectMany(v => index[TitleMatching.IndexKey(v)])
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(8).ToImmutableArray();
            if (candidates.Length > 1) collisions.Add(new(title.Value, title.Source, candidates));
            if (collisions.Count >= 20) break;
        }
        return collisions.ToImmutable();
    }

    private static string[] PrimaryNames(string localName, ImmutableArray<LocalTitleEvidence> titles)
    {
        var ordered = titles.Where(t => t.Source is "manual-title" or "config-title")
            .Concat(titles.Where(t => t.Source is "product-name" or "file-description"))
            .Select(t => t.Value).Append(LocalTitleCleaner.Clean(localName))
            .Concat(titles.Where(t => t.Source is "folder" or "readme-title").Select(t => t.Value))
            .Concat(titles.Where(t => t.Source is not ("sidecar" or "custom-name")).Select(t => t.Value));
        return [.. Names(ordered).Where(v => TitleMatching.QueryKey(v) is not null)];
    }

    private static ImmutableArray<string> Queries(string[] primary, string[] packages,
        ImmutableArray<IndexCandidate> rows)
    {
        // Spend the query budget on distinct names before alternative spellings.
        var first = primary.Take(3);
        var indexed = rows.SelectMany(m => m.Record.Names);
        var ordered = first.Concat(packages)
            .Concat(first.Select(TitleMatching.BaseTitle).OfType<string>())
            .Concat(indexed.Take(2)).Concat(first.SelectMany(LocalQueryVariants.Retrieval))
            .Concat(primary.Skip(3)).Concat(primary.SelectMany(TitleMatching.Variants)).Concat(indexed);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return [.. ordered.Where(v => TitleMatching.QueryKey(v) is { } key && seen.Add(key))
            .Take(RecognitionIdentity.MaxQueries)];
    }

    private static ImmutableArray<string> RetrievalIds(RecognitionEvidence evidence, LibraryEntry entry)
    {
        var retrieval = References(evidence.References.Select(r => r.Value));
        // Imported manifests and user-edited launch settings can refer to a different app.
        // Use an agreed installation ID to find a card only. It never enters ranking evidence.
        if (!retrieval.Any(r => r.StartsWith("steam:", StringComparison.Ordinal)))
        {
            var installationIds = entry.Installations.Select(i => i.SteamAppId).OfType<string>()
                .Distinct(StringComparer.Ordinal).Take(2).ToArray();
            if (installationIds.Length == 1 &&
                LocalEvidenceParser.NormalizeReference("steam:" + installationIds[0]) is { } hint)
                retrieval = References(retrieval.Append(hint));
        }
        return retrieval;
    }
}
