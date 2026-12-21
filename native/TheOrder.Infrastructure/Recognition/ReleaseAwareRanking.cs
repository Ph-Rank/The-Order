using TheOrder.Domain;

namespace TheOrder.Infrastructure.Recognition;

// Keeps the Electron oracle scores and its hard conflicts, then resolves edition identity
// explicitly instead of vetoing every "unspecified" version:
// - A local edition marker is resolved when the candidate's own titles or one of its release
//   titles carry it. If only another candidate carries it, that candidate is the more specific
//   identity and this one needs confirmation. Otherwise it stays unresolved.
// - A marker that only the candidate carries is resolved when other local identity evidence carries
//   it; it is not resolved by absence. An exact plain-title competitor always blocks it.
// - Build versions and display resolutions are packaging, never a different work.
// Executable/archive names and sidecars do not create version uncertainty; their explicit chapter
// or edition contradictions remain hard conflicts in the oracle.
public sealed class ReleaseAwareRanking : IRecognitionRanker
{
    public ImmutableArray<RankedRecognitionCandidate> Rank(RecognitionEvidence evidence,
        IEnumerable<WorkMetadata> works,
        IReadOnlyDictionary<string, ImmutableArray<ReleaseIdentity>>? releases = null,
        CancellationToken cancellation = default)
    {
        // A parsed distributor prefix is not an observed game title. Project the title for
        // ranking only when an official title and its publisher corroborate both parts.
        // Keep the original evidence in the review; a refreshed card must confirm it again.
        var batch = new TitleMatching.Batch(cancellation);
        HashSet<string>? packagedWorks = null;
        var (folder, parsed) = evidence.Titles.Where(t => t.Source == "folder")
            .Select(t => (t, LocalQueryVariants.ReleaseFolder(t.Value)))
            .FirstOrDefault(p => p.Item2.HasValue);
        if (parsed is { } package)
        {
            var candidates = works.Take(1025).ToArray();
            works = candidates;
            if (!candidates.Any(w => Names(w).All.Any(n => batch.Exact(n, folder.Value))))
            {
                var matches = candidates.Where(w => w.CatalogIdentity is { Companies.IsDefaultOrEmpty: false } info
                    && info.Companies.Any(c => TitleMatching.SameBrand(c, package.Company)) &&
                    Names(w).Official.Any(n => batch.Exact(n, package.Title)))
                    .Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
                if (matches.Count > 0)
                {
                    packagedWorks = matches;
                    evidence = evidence with
                    {
                        Titles = [.. evidence.Titles.Select(t => t.Value == folder.Value &&
                            t.Source is "folder" or "custom-name"
                        ? t with { Value = package.Title } : t)]
                    };
                }
            }
        }
        // Every downstream comparison uses this same view of the work's full releases.
        // A patch, trial, or unrelated row cannot supply an edition name.
        static bool FullRelease(string id, ReleaseIdentity r) => r.WorkId == id &&
            r.Kind is "default" or "physical" or "digital";
        if (releases is not null && releases.Any(p => !p.Value.IsDefault && p.Value.Any(r => !FullRelease(p.Key, r))))
            releases = releases.ToDictionary(p => p.Key, p => p.Value.IsDefaultOrEmpty ? [] :
                p.Value.Where(r => FullRelease(p.Key, r)).ToImmutableArray(), StringComparer.Ordinal);
        // Title-index links support same-row proofs, never independent identity vetoes.
        var ranked = EvidenceRanking.Score(evidence with
        {
            References = [.. evidence.References.Where(r => r.Source != "title-index")]
        },
            works, releases, cancellation, batch, out var doubt);
        if (ranked.IsEmpty) return ranked;
        return new ReleaseSelection(evidence, releases, ranked, batch, cancellation).Select(doubt, packagedWorks);
    }

    internal static (string[] All, string[] Official) Names(WorkMetadata work)
    {
        var evidence = work.TitleEvidence ?? [];
        var sources = new TitleProvenance(work, TitleMatching.IndexKey);
        string[] all = [.. new[] { work.Title, work.OriginalTitle }
            .Concat(evidence.Where(t => !t.IsMachine).Select(t => t.Text)).Concat(work.Aliases)
            .Where(t => t.Length is > 0 and < 500 && sources.Human(t)).Distinct(StringComparer.Ordinal).Take(200)];
        string[] official = [.. sources.Primary.Concat(sources.Official).Where(t => t.Length > 0)
            .Distinct(StringComparer.Ordinal)];
        return (all, official);
    }
}

// One comparison owns all normalized titles. Reuse them across version, homonym and tie checks.
file sealed class ReleaseSelection(RecognitionEvidence evidence, IReadOnlyDictionary<string,
    ImmutableArray<ReleaseIdentity>>? releases,
    ImmutableArray<RankedRecognitionCandidate> ranked, TitleMatching.Batch batch, CancellationToken cancellation)
{
    private readonly LocalTitleEvidence[] locals = evidence.Titles.Where(t => TitleMatching.IdentitySource(t.Source))
        .DistinctBy(t => t.Value, StringComparer.Ordinal).ToArray();
    private readonly Dictionary<string, (string[] All, string[] Official)> names =
        ranked.ToDictionary(c => c.Work.Id, c => ReleaseAwareRanking.Names(c.Work), StringComparer.Ordinal);
    private readonly Dictionary<string, LocalTitleEvidence[]> support = new(StringComparer.Ordinal);

    public ImmutableArray<RankedRecognitionCandidate> Select(EvidenceRanking.Doubt initial,
        HashSet<string>? packagedWorks)
    {
        var spellings = locals.ToDictionary(title => title.Value, title => LocalQueryVariants.Chinese(title.Value),
            StringComparer.Ordinal);
        var ordered = ranked.Select(candidate => WithReleaseEvidence(candidate, spellings))
            .OrderBy(candidate => candidate.Vetoed && !candidate.VersionNeedsConfirmation)
            .ThenByDescending(Eligible)
            .ThenByDescending(candidate => Eligible(candidate) ? candidate.EvidenceLevel : 0)
            .ThenByDescending(candidate => candidate.Confidence)
            .ToArray();

        if (Eligible(ordered[0]))
        {
            PreferSpecificTitle(ordered);
            ordered[0] = DecideWinner(ordered, initial, packagedWorks);
        }
        return [.. ordered];
    }

    private static bool Eligible(RankedRecognitionCandidate candidate) => !candidate.Vetoed &&
        candidate.Confidence > .9;

    private RankedRecognitionCandidate WithReleaseEvidence(
        RankedRecognitionCandidate candidate, Dictionary<string, string[]> spellings)
    {
        cancellation.ThrowIfCancellationRequested();
        if (candidate.Vetoed) return candidate;
        var rows = FullReleaseRows(candidate.Work.Id);
        if (Resolve(candidate, rows) is { } problem)
        {
            return candidate with
            {
                Vetoed = true,
                VersionNeedsConfirmation = true,
                HighConfidence = false,
                EvidenceLevel = 0,
                Reason = problem
            };
        }

        // Evidence can raise the score, but confidence belongs to the final winner only.
        RankedRecognitionCandidate Promote(CandidateExplanation proof, double score, int level, string reason)
            => candidate with
            {
                Confidence = Math.Max(candidate.Confidence, score),
                EvidenceLevel = Math.Max(candidate.EvidenceLevel, level),
                Evidence = candidate.Evidence.Add(proof),
                HighConfidence = false,
                Reason = reason
            };

        if (ProgramCompanyProof(candidate.Work, rows) is { } program)
            return Promote(program, .975, 2, "程序作品名称、发行公司与索引及正式发行资料相互印证");
        if (candidate.Confidence <= .95 && ReleaseExact(candidate, locals, rows) is { } release)
            return Promote(release, .955, 1, "本地完整标题与正式发行名称一致");
        if (candidate.Confidence <= .9)
        {
            if (ChineseExact(locals, candidate.Work, spellings) is { } chinese)
                return Promote(chinese, .94, 1, "本地中文标题与非机器官方中文标题繁简一致");
            if (AliasExact(locals, names[candidate.Work.Id].All) is { } alias)
                return Promote(alias, .93, 1, "本地完整标题与作品别名一致");
        }
        return candidate.HighConfidence ? candidate with { HighConfidence = false } : candidate;
    }

    // Within one evidence level a near tie goes to a work only if its exact
    // local names dominate every other contender. Preserve the remaining order.
    private void PreferSpecificTitle(RankedRecognitionCandidate[] ordered)
    {
        var top = ordered[0];
        int count = 1;
        while (count < ordered.Length && Eligible(ordered[count]) &&
            ordered[count].EvidenceLevel == top.EvidenceLevel &&
            top.Confidence - ordered[count].Confidence < EvidenceRanking.TieMargin)
            count++;

        if (count == 1) return;
        for (int index = 0; index < count; index++)
        {
            var contender = ordered[index];
            if (!ordered.Take(count).All(other => other == contender || Dominates(contender, other)))
                continue;
            Array.Copy(ordered, 0, ordered, 1, index);
            ordered[0] = contender;
            return;
        }
    }

    private RankedRecognitionCandidate DecideWinner(
        RankedRecognitionCandidate[] ordered, EvidenceRanking.Doubt initial, HashSet<string>? packagedWorks)
    {
        var previous = ranked[0];
        var top = ordered[0];
        string? doubt = Uniqueness(top, ordered);
        if (packagedWorks is not null && !packagedWorks.Contains(top.Work.Id))
            doubt ??= "目录中的发行方与当前候选缺少对应关系，请核对。";

        // Release evidence can resolve a close score. A split between independently
        // identified works survives if the same work still leads.
        if (doubt == null && initial == EvidenceRanking.Doubt.IdentifierSplit && previous.Work.Id == top.Work.Id &&
            ranked.Any(other => !other.MatchedReferences.IsEmpty && other.Work.Id != top.Work.Id &&
                !SameCatalogIdentity(top.Work, other.Work)))
            doubt = EvidenceRanking.SplitReason;

        // Only an unchanged preliminary result still carries its provisional warning.
        string reason = ReferenceEquals(previous, top) && initial != EvidenceRanking.Doubt.None
            ? "名称与资料一致"
            : top.Reason;
        if (packagedWorks?.Contains(top.Work.Id) == true) reason += "；目录中的发行方和作品名称均与正式资料一致";
        if (doubt != null) return top with { Reason = reason + "；" + doubt };
        if (ordered.Skip(1).Any(other => !other.Vetoed && SameCatalogIdentity(top.Work, other.Work)))
            reason += "；同版本目录记录经标题及来源资料复核，优先采用身份资料更完整的记录";
        return top with { HighConfidence = true, Reason = reason };
    }

    private ImmutableArray<ReleaseIdentity> FullReleaseRows(string workId)
        => releases is not null && releases.TryGetValue(workId, out var rows) && !rows.IsDefaultOrEmpty
            ? rows : [];

    // Local identity titles that exactly name this candidate or one of its full releases.
    private LocalTitleEvidence[] Supporting(RankedRecognitionCandidate candidate)
    {
        string id = candidate.Work.Id;
        if (support.TryGetValue(id, out var result)) return result;
        var releaseTitles = FullReleaseRows(id).SelectMany(r => new[]
        {
            r.Title,
            r.OriginalTitle
        }).Select(LocalTitleCleaner.Clean);
        var all = names[id].All.Concat(releaseTitles).ToArray();
        return support[id] = [.. locals.Where(t => all.Any(n => batch.Exact(t.Value, n, requireDistinctive: false))
            || ChineseExact([t], candidate.Work) is not null)];
    }

    // A candidate whose only exact local titles are truncations of a longer local title that names
    // the other candidate exactly ("Escalation" vs "Escalation ~Kyouai no Fugue~") does not tie
    // with it: the more specific local evidence decides.
    private bool Dominates(RankedRecognitionCandidate a, RankedRecognitionCandidate b)
    {
        var mine = Supporting(a);
        var theirs = Supporting(b);
        // Same-row title evidence can distinguish records only after independent catalog metadata
        // confirms the same edition. An unidentified homonym remains a competing identity.
        if (mine.Length > 0 && theirs.All(mine.Contains) && SameCatalogIdentity(a.Work, b.Work))
        {
            if (!a.MatchedReferences.IsEmpty && b.MatchedReferences.IsEmpty) return true;
            if (theirs.Length > 0 && CatalogCoverage(a.Work).CompareTo(CatalogCoverage(b.Work)) > 0)
                return true;
        }

        return theirs.Length > 0 && mine.Any(title => !theirs.Contains(title)) &&
            theirs.All(shortTitle => mine.Any(title => MoreSpecific(title.Value, shortTitle.Value)));
    }

    private static bool MoreSpecific(string title, string other)
    {
        string longer = TitleMatching.IndexKey(title);
        string shorter = TitleMatching.IndexKey(other);
        return longer.Length > shorter.Length && longer.Contains(shorter, StringComparison.Ordinal);
    }

    private string? Uniqueness(RankedRecognitionCandidate top, RankedRecognitionCandidate[] ordered)
    {
        var supporting = Supporting(top);
        bool directIdentifier = top.MatchedReferences
            .Any(m => evidence.References.Any(e => e.Value == m && e.Source is not ("title-index" or "sidecar")));
        var rows = FullReleaseRows(top.Work.Id);
        var programProof = ProgramCompanyProof(top.Work, rows);
        bool CompanyDistinguishes(WorkMetadata other) => programProof is not null
            && other.CatalogIdentity is { Companies.IsDefaultOrEmpty: false } info
            && info.Companies.Any(c => TitleMatching.Brand(c).Length >= 3)
            && !info.Companies.Any(c => evidence.Companies.Any(local => TitleMatching.SameBrand(local, c)));
        // An inferred index row plus a release can raise the evidence level, but it cannot
        // distinguish two unrelated works with the same full local title. A lower-level exact
        // competitor still matters. Keep independently read identifiers and corroborated binary
        // publisher facts separate from repetitions of the same title.
        if (!directIdentifier && supporting.Length > 0 && ordered.Skip(1).Any(o => !o.Vetoed
            && !SameCatalogIdentity(top.Work, o.Work) && !Dominates(top, o)
            && supporting.All(Supporting(o).Contains)
            && !CompanyDistinguishes(o.Work)))
            return "完整本地标题同时对应不同作品，索引与同名发行资料不能区分，需要补充独立线索";
        // As in the oracle, only candidates with at least the same evidence level contend: a title
        // match does not tie with a matching physical identifier.
        var contender = ordered.Skip(1).Where(o => !o.Vetoed && o.EvidenceLevel >= top.EvidenceLevel
            && (o.Confidence >= .85 || o.MatchedReferences.Length > 0) && !Dominates(top, o))
            .Select(o => o.Confidence).DefaultIfEmpty(double.NegativeInfinity).Max();
        if (top.Confidence - contender < EvidenceRanking.TieMargin)
            return EvidenceRanking.TieReason;
        // If every exact supporting title is shared with another identity in the local index, only
        // an independent physical identifier can make the candidate unique.
        var refs = top.Work.References.Select(x => x.Source + ":" + x.Id).ToHashSet(StringComparer.Ordinal);
        bool Shared(LocalTitleEvidence t) => !evidence.Homonyms.IsDefault &&
            evidence.Homonyms.Any(h => TitleMatching.IndexKey(h.ObservedTitle) == TitleMatching.IndexKey(t.Value) &&
                h.Identities.Any(id => !refs.Contains(id)));
        bool physical = top.MatchedReferences
            .Any(m => evidence.References.Any(e => e.Value == m && e.Source is "steam-config" or "steam-file"));
        if (supporting.Length > 0 && supporting.All(Shared) && !physical)
        {
            // Only known competitors with affirmative company information can eliminate a
            // recorded homonym. A missing card or an omitted company is still unresolved.
            var sharedTitles = evidence.Homonyms.Where(h => supporting
                .Any(s => TitleMatching.IndexKey(s.Value) == TitleMatching.IndexKey(h.ObservedTitle))).ToArray();
            var rivals = sharedTitles.SelectMany(h => h.Identities).Where(id => !refs.Contains(id))
                .Distinct(StringComparer.Ordinal);
            if (programProof is null || sharedTitles.Any(h => h.Identities.Length >= 8) ||
                !rivals.All(id => ordered.Skip(1).Any(o => o.Work.References.Any(r => id == r.Source + ":" + r.Id)
                && CompanyDistinguishes(o.Work))))
                return "本地标题与其他作品同名，需要补充线索";
        }
        // A short Latin word can name unrelated works, including one missing from both the
        // catalog result and our finite index. Repeating that word in an index/release is not
        // independent identity evidence. This is a narrow weak-input guard, not an index blacklist.
        var localKeys = locals.Select(t => TitleMatching.IndexKey(t.Value)).Where(k => k.Length > 0)
            .Distinct(StringComparer.Ordinal).ToArray();
        if (!directIdentifier && programProof is null && localKeys.Length == 1 && localKeys[0].Length <= 6 &&
            localKeys[0].All(char.IsAsciiLetter))
            return "本地只有短拉丁名称，索引和同名发行资料不能区分同名作品，请补充独立编号或手动核对";
        return null;
    }

    private CandidateExplanation? ProgramCompanyProof(WorkMetadata work, ImmutableArray<ReleaseIdentity> rows)
    {
        if (work.CatalogIdentity is not { } catalog || catalog.Companies.IsDefault || evidence.IndexProofs.IsDefault)
            return null;
        bool Same(string a, string b) => batch.Exact(a, b, requireDistinctive: false);
        bool Company(string value) => catalog.Companies.Take(32).Any(c => TitleMatching.SameBrand(value, c));
        if (!evidence.Companies.Any(Company)) return null;
        var own = names[work.Id].Official;
        var refs = work.References.Select(r => r.Source + ":" + r.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var program in evidence.Titles.Where(t => t.Source is "product-name" or "file-description"))
        {
            if (!own.Any(n => Same(program.Value, n)) ||
                !evidence.Titles.Any(t => t.Source == "folder" && Same(t.Value, program.Value)))
                continue;
            var indexed = evidence.IndexProofs.Any(p => p.Source is "folder" or "product-name" or "file-description" &&
                Same(p.ObservedTitle, program.Value)
                && p.RecordNames.Any(n => Same(n, program.Value)) && p.References.Any(refs.Contains)
                && !CandidateScoring.HasConflictingIds(p.References));
            if (!indexed && (evidence.Homonyms.IsDefaultOrEmpty || !evidence.Homonyms.Any(h =>
                Same(h.ObservedTitle, program.Value) && h.Identities.Any(refs.Contains))))
                continue;
            if (!rows.Any(row => Same(row.Title, program.Value) || Same(row.OriginalTitle, program.Value)))
                continue;
            return new(program.Source, program.Value, own.First(n => Same(program.Value, n)), 1, true, "same", null);
        }
        return null;
    }

    private CandidateExplanation? AliasExact(LocalTitleEvidence[] locals, string[] own)
    {
        foreach (var local in locals)
        {
            var key = TitleMatching.IndexKey(local.Value);
            bool specific = key.All(char.IsAscii) ? key.Length >= 8 : key.EnumerateRunes().Count() >= 4;
            if (!specific) continue;
            foreach (var name in own)
                if (batch.Exact(local.Value, name))
                    return new(local.Source, local.Value, name, 1, true, "same", null);
        }
        return null;
    }

    private static CandidateExplanation? ChineseExact(LocalTitleEvidence[] locals, WorkMetadata work,
        Dictionary<string, string[]>? spellings = null)
    {
        var titles = (work.TitleEvidence ?? []).Where(t => !t.IsMachine && t.Kind is "official" or "original")
            .Take(200).ToArray();
        foreach (var local in locals)
        {
            var scripts = spellings?.GetValueOrDefault(local.Value) ?? LocalQueryVariants.Chinese(local.Value);
            if (scripts.Length == 0) continue;
            foreach (var official in titles)
                if (LocalQueryVariants.ChineseExact(local.Value, official.Text, official.Language, scripts))
                    return new(local.Source, local.Value, official.Text, 1, true, "same", null);
        }
        return null;
    }

    private CandidateExplanation? ReleaseExact(RankedRecognitionCandidate candidate, LocalTitleEvidence[] locals,
        ImmutableArray<ReleaseIdentity> releases)
    {
        foreach (var release in releases.Where(r => r.WorkId == candidate.Work.Id))
            foreach (var title in new[] { release.Title, release.OriginalTitle }.Where(t => t.Length is > 0 and < 500)
                .Distinct(StringComparer.Ordinal).Select(LocalTitleCleaner.Clean))
                foreach (var local in locals)
                    if (batch.Exact(local.Value, title))
                        return new(local.Source, local.Value, title, 1, true, "same", null);
        return null;
    }

    private bool About(string local, string name)
    {
        var match = batch.Compare(local, name);
        return match.Version != "conflict" && (match.Score >= .5 ||
            batch.BaseKey(local) is { Length: >= 2 } b && b == batch.BaseKey(name));
    }

    private bool SameCatalogIdentity(WorkMetadata a, WorkMetadata b)
    {
        static bool WorkReference(WorkReference r) => r.Source == "vndb" ? TitleMatching.Rx(@"^v[1-9]\d*$")
            .IsMatch(r.Id)
            : r.Source is "bangumi" or "erogamescape" && TitleMatching.Rx(@"^[1-9]\d*$").IsMatch(r.Id);
        var left = a.References.Where(WorkReference).ToArray();
        var right = b.References.Where(WorkReference).ToArray();
        // Contradictory identifiers anywhere, including within one work, veto a match.
        if (left.Concat(right).GroupBy(r => r.Source, StringComparer.Ordinal)
            .Any(g => g.Select(r => r.Id).Distinct().Skip(1).Any()))
            return false;
        var mine = names[a.Id].Official;
        var theirs = names[b.Id].Official;
        if (!mine.SelectMany(batch.Identity).ToHashSet(StringComparer.Ordinal)
                .SetEquals(theirs.SelectMany(batch.Identity))
            || !mine.Any(x => theirs.Any(y => batch.Exact(x, y, requireDistinctive: false))))
            return false;
        // From here, a shared source necessarily has one identical id.
        if (left.Any(x => right.Any(y => x.Source == y.Source))) return true;
        if (left.Length == 0 || right.Length == 0) return false;
        var sitesA = ProductSites(a);
        var sitesB = ProductSites(b);
        if (sitesA.Intersect(sitesB, StringComparer.Ordinal).Any()) return true;
        // Some sources catalog a named reboot separately, without a cross-reference or site.
        // This is a narrow catalog-level inference, not an independently read local identifier:
        // both primary original titles must exactly name a long, explicitly marked edition,
        // and each record must be backed by a different, non-contradictory known source.
        string originalA = a.OriginalTitle, originalB = b.OriginalTitle;
        var key = TitleMatching.IndexKey(originalA);
        return key.Length >= 16 && !batch.Identity(originalA).IsEmpty
            && mine.Contains(originalA, StringComparer.Ordinal) && theirs.Contains(originalB, StringComparer.Ordinal)
            && batch.Exact(originalA, originalB, requireDistinctive: false)
            && batch.Identity(a.Title).SetEquals(batch.Identity(originalA))
            && batch.Identity(b.Title).SetEquals(batch.Identity(originalB));
    }

    private static string[] ProductSites(WorkMetadata work) =>
        work.CatalogIdentity is not { OfficialSites.IsDefault: false } info ? []
        : [.. info.OfficialSites.Take(32).Select(raw =>
        {
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                uri.UserInfo.Length != 0 || !uri.IsDefaultPort || uri.Query.Length != 0)
                return "";
            var path = uri.AbsolutePath.TrimEnd('/');
            if (path.EndsWith("/index.html", StringComparison.OrdinalIgnoreCase)) path = path[..^11];
            return path.Length < 3 ? "" : uri.IdnHost.ToLowerInvariant() + path;
        }).Where(s => s.Length > 0).Distinct(StringComparer.Ordinal)];

    private (int Sites, int Titles, int Sources, int Companies) CatalogCoverage(WorkMetadata work) =>
        (ProductSites(work).Length, names[work.Id].Official.Length,
            work.References.Select(r => r.Source).Distinct(StringComparer.Ordinal).Count(),
            work.CatalogIdentity is { Companies.IsDefault: false } info ? info.Companies.Length : 0);

    private string? Resolve(RankedRecognitionCandidate candidate, ImmutableArray<ReleaseIdentity> rows)
    {
        var own = names[candidate.Work.Id].All;
        var canonical = names[candidate.Work.Id].Official.ToHashSet(StringComparer.Ordinal);
        foreach (var title in locals)
        {
            var local = title.Value;
            cancellation.ThrowIfCancellationRequested();
            // Only this work's names that the local title is about, and that do not contradict it.
            var relevant = own.Where(n => About(local, n)).ToArray();
            if (relevant.Length == 0) continue;
            var mine = batch.Identity(local);
            bool Names(string title) => batch.Identity(title).IsSupersetOf(mine)
                && About(local, title);
            // An inconsistent parent record may carry the edition in OriginalTitle while its
            // displayed official title still names the base work. Prefer a separate record whose
            // primary title names that exact edition in the same title language.
            if (!mine.IsEmpty && !batch.Identity(candidate.Work.Title).IsSupersetOf(mine)
                && ranked.Any(o => o.Work.Id != candidate.Work.Id && !o.Vetoed && Names(o.Work.Title)
                    && batch.BaseKey(o.Work.Title) == batch.BaseKey(candidate.Work.Title)))
                return "另一候选的主标题明确对应本地版本；当前记录的主标题与版本资料不一致，请核对后选择。";
            // An official title of another work naming the edition outranks this work listing it only
            // as an alias (a catalog can hold both).
            if (!mine.IsEmpty && !relevant.Any(n => canonical.Contains(n) && Names(n))
                && ranked.Any(o => o.Work.Id != candidate.Work.Id && !o.Vetoed && names[o.Work.Id].Official.Any(Names)))
                return "另一候选的正式标题包含本地标题中的版本标识；请核对后选择。";
            if (relevant.Any(n => batch.Exact(local, n, requireDistinctive: false))) continue;
            if (!mine.IsEmpty && !relevant.Any(n => batch.Identity(n).IsSupersetOf(mine)))
            {
                // A catalog that represents the edition as its own work names it more specifically than
                // a release of this work does (some catalogs list both).
                if (ranked.Any(o => o.Work.Id != candidate.Work.Id && !o.Vetoed && names[o.Work.Id].All.Any(Names)))
                    return "另一候选包含本地标题中的版本标识；请核对后选择。";
                if (!rows.Any(r => r.WorkId == candidate.Work.Id && (Names(r.Title) || Names(r.OriginalTitle))))
                    return "本地标题含有资料中未确认的版本标识；请核对后选择。";
            }
            // A plain title is not proof of a remake/FD that every relevant official title names.
            // Another local identity source must say so. Descriptive aliases do not count here.
            var official = relevant.Where(canonical.Contains).Select(batch.Identity).ToArray();
            if (official.Length > 0 && official.All(m => !m.IsSubsetOf(mine)))
            {
                var remoteExtra = official.OrderBy(m => m.Count).First().Except(mine);
                bool carried = locals.Any(other => other.Value != local &&
                    batch.Identity(other.Value).IsSupersetOf(remoteExtra)
                    && own.Any(n => About(other.Value, n)));
                if (!carried) return "作品资料含有本地标题未体现的版本标识；请核对后选择。";
            }
        }
        return null;
    }
}
