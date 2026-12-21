using TheOrder.Domain;
using TheOrder.Infrastructure.Legacy;

namespace TheOrder.Infrastructure.Recognition;

// Created once per ranking request. Evidence shared by all candidates lives here.
// Titles seen only in a previous sidecar must not corroborate that sidecar's IDs.
internal sealed class CandidateScoring
{
    private readonly RecognitionEvidence evidence;
    private readonly TitleMatching.Batch batch;
    private readonly LocalTitleEvidence[] local, folders, programs, resources;
    private readonly string[] trusted;
    private readonly bool conflictingIds;

    public CandidateScoring(RecognitionEvidence evidence, TitleMatching.Batch batch)
    {
        this.evidence = evidence;
        this.batch = batch;
        local = [.. evidence.Titles.Where(title => title.Source != "sidecar")];
        folders = [.. local.Where(title => title.Source is "folder" or "custom-name")];
        programs = [.. local.Where(title => title.Source is "product-name" or "file-description")];
        resources = [.. local.Where(title => title.Source is "executable-name" or "archive-name"
            or "readme-title" or "manual-title" or "config-title")];
        trusted = [.. evidence.References.Where(id => id.Source != "sidecar")
            .Select(id => id.Value).Distinct(StringComparer.Ordinal)];
        conflictingIds = HasConflictingIds(trusted);
    }

    public ScoredWork Assess(WorkMetadata work, ImmutableArray<ReleaseIdentity> releases)
    {
        var sources = new TitleProvenance(work, Compact);
        var primary = sources.Primary;
        var canonical = primary.Concat(sources.Official.SelectMany(SplitTitle))
            .Where(name => name.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        var aliases = canonical.Concat(work.Aliases.Where(sources.Human)).Distinct(StringComparer.Ordinal).ToArray();

        // Keep both winners. An exact alias may explain a suggestion but cannot
        // replace the official name in a rule that specifically requires it.
        var folder = Best(folders, aliases, canonical.Length);
        var program = Best(programs, aliases, canonical.Length);
        var resource = Best(resources, aliases, canonical.Length);
        var official = new Matches(folder.Official, program.Official, resource.Official);
        var any = new Matches(folder.Any, program.Any, resource.Any);
        bool full = IsFull(official.Folder) || IsFull(official.Program) || IsFull(official.Resource);

        var ids = WorkIds(work);
        var link = MatchIds(ids, sources, canonical);
        var (eligible, level, score, reason) = Confidence(work.Id, releases, canonical, aliases,
            official, any, full, link);
        if (score > 0 && evidence.Companies
            .Any(company => work.Developers.Any(dev => TitleMatching.SameBrand(company, dev))))
            score = Math.Min(.99, score + .01);

        // No amount of title similarity or publisher agreement can cancel a veto.
        var conflicts = Conflicts(primary, link.Conflict);
        if (!conflicts.IsEmpty)
        {
            eligible = false;
            level = 0;
            score = Math.Min(score, .6);
            reason = evidence.AuxiliaryDirectory ? "位于补丁或备份目录，请选择实际游戏根目录" :
                link.Conflict ? "独立本地编号存在冲突" : "本地程序或目录指向不同的作品、章节或版本";
        }

        var candidate = new RankedRecognitionCandidate(work, score, reason, false, !conflicts.IsEmpty, conflicts,
            level, link.Matched, [.. official.Explanations().Concat(any.Explanations()).Distinct()]);
        return new(candidate, eligible, full, link.Physical,
            [.. ids.Where(id => id.StartsWith("vndb:", StringComparison.Ordinal))]);
    }

    private (bool Eligible, int Level, double Score, string Reason) Confidence(
        string workId, ImmutableArray<ReleaseIdentity> releases, string[] canonical, string[] aliases,
        Matches official, Matches any, bool full, Identifiers link)
    {
        if (link.Physical && (any.Folder?.Similarity >= .65 || any.Program?.Similarity >= .65 ||
            Best(resources, aliases, 0, executablesOnly: true).Any?.Similarity >= .65))
            return (true, 3, .99, "本地 Steam 编号与可读作品名称相互印证");

        bool precise = HasExecutableCode(canonical);
        if (any.Folder?.Similarity >= .5 || any.Program?.Similarity >= .5 || precise || link.DirectoryBridge)
        {
            if ((link.Bridge || link.TitleIndex) && MatchesRelease(workId, releases, canonical))
                return (true, 2, .985, "本地完整标题、索引编号与正式发行名称一致");
            if (link.Bridge)
                return (true, full ? 1 : 2, .98, "同一索引记录连接本地名称、官方名称与作品编号");
            if (!link.Matched.IsEmpty && any.Score >= .65 && (official.Score == 1 || precise))
                return (true, 1, .97 + Math.Min(.02, link.Matched.Length * .005),
                    link.Matched.Any(id => id.StartsWith("steam:", StringComparison.Ordinal))
                        ? "本地编号与标题一致" : "本地标题索引编号与完整资料一致");
        }

        if (trusted.Length == 0 && full)
        {
            bool folder = IsFull(official.Folder), program = IsFull(official.Program);
            bool eligible = folder || (program && official.Folder?.Similarity >= .5) ||
                (official.Resource?.Source == "readme-title" && IsFull(official.Resource) &&
                    official.Folder?.Similarity >= .65);
            return (eligible, 1, eligible ? .95 : .88, program ? "程序内的完整作品名称与详情一致" :
                folder ? "完整官方标题唯一对应" : "本地资料中的完整标题一致");
        }
        if (trusted.Length == 0 && precise && any.Folder?.Similarity >= .5)
            return (true, 1, .955, "主程序名称中的作品编号与官方完整标题对应");

        var score = full ? .93 : Math.Max(official.Score * .89, any.Score * .82);
        if (any.Score >= .65 && link.Sidecar)
            return (false, 1, Math.Max(score, .87), "旧识别编号与部分名称一致，仍需独立确认");
        return (false, 1, score, any.Score > 0 ? "名称相近，继续核对作品、章节和版本" : "缺少对应的本地作品线索");
    }

    private ImmutableArray<string> Conflicts(string[] primary, bool idConflict)
    {
        static bool Ascii(string value) => TitleMatching.Rx(@"^[\x20-\x7e]+$").IsMatch(value);
        List<string> conflicts = [];
        if (local.Any(title => primary.Any(name =>
            batch.Compare(title.Value, name) is { Version: "conflict", Score: >= .12 })))
            conflicts.Add("章节或版本冲突");

        if (primary.All(Ascii) && programs.Concat(folders).Any(title => Ascii(title.Value) &&
            batch.Exact(title.Value, title.Value) && primary.All(name => batch.Compare(title.Value, name).Score < .25)))
            conflicts.Add("本地名称与主标题矛盾");

        if (idConflict) conflicts.Add("独立本地编号存在冲突");
        if (evidence.AuxiliaryDirectory) conflicts.Add("补丁或备份目录");
        return [.. conflicts];
    }

    private readonly record struct Matches(
        CandidateExplanation? Folder, CandidateExplanation? Program, CandidateExplanation? Resource)
    {
        public double Score => Math.Max(Folder?.Similarity ?? 0,
            Math.Max(Program?.Similarity ?? 0, Resource?.Similarity ?? 0));

        public IEnumerable<CandidateExplanation> Explanations()
        {
            if (Folder != null) yield return Folder;
            if (Program != null) yield return Program;
            if (Resource != null) yield return Resource;
        }
    }

    private bool IsFull(CandidateExplanation? match)
        => match is { Exact: true } && batch.Exact(match.ObservedTitle, match.MatchedTitle);

    // Official names are the leading slice. Keep first-observation tie order
    // for both lists without comparing each official title a second time.
    private (CandidateExplanation? Official, CandidateExplanation? Any) Best(
        LocalTitleEvidence[] titles, string[] names, int officialCount, bool executablesOnly = false)
    {
        CandidateExplanation? official = null, any = null;
        foreach (var title in titles)
        {
            if (executablesOnly && title.Source != "executable-name") continue;
            for (int index = 0; index < names.Length; index++)
            {
                var match = batch.Compare(title.Value, names[index]);
                bool beatsOfficial = index < officialCount && (official == null || match.Score > official.Similarity);
                bool beatsAny = any == null || match.Score > any.Similarity;
                if (!beatsOfficial && !beatsAny) continue;

                var winner = new CandidateExplanation(title.Source, title.Value, names[index],
                    match.Score, match.Exact, match.Version, match.Conflict);
                if (beatsOfficial) official = winner;
                if (beatsAny) any = winner;
            }
        }
        return (official, any);
    }

    private static string Compact(string value) => TitleMatching.Compact(TitleMatching.Normalize(value));

    private static IEnumerable<string> SplitTitle(string title)
    {
        yield return title;
        var parts = TitleMatching.Rx(@"\s*[|｜]\s*").Split(title).Where(part => part.Length > 0).ToArray();
        if (parts.Length is > 1 and <= 5)
            foreach (var part in parts) yield return part;
    }

    private bool HasExecutableCode(string[] canonical)
    {
        foreach (var title in resources)
        {
            if (title.Source != "executable-name") continue;
            var code = Compact(title.Value);
            if (TitleMatching.Rx(@"^[a-z]{4,}\d{2,}$", true).IsMatch(code) &&
                canonical.Any(name => Compact(name).StartsWith(code, StringComparison.Ordinal) &&
                    batch.Compare(title.Value, name).Version != "conflict"))
                return true;
        }
        return false;
    }

    private static bool IsAnchor(string source) => source is "folder" or "custom-name" or "product-name"
        or "file-description" or "executable-name" or "manual-title" or "config-title";

    private bool MatchesRelease(string workId, ImmutableArray<ReleaseIdentity> releases, string[] canonical)
    {
        if (releases.IsDefaultOrEmpty) return false;
        foreach (var title in local)
        {
            if (!IsAnchor(title.Source) || !canonical.Any(name => batch.Exact(title.Value, name)))
                continue;
            if (releases.Any(row => row.WorkId == workId &&
                LegacyPathCase.Lower(row.Kind) is "default" or "digital" or "physical" &&
                (batch.Exact(title.Value, row.Title) || batch.Exact(title.Value, row.OriginalTitle))))
                return true;
        }
        return false;
    }

    private static HashSet<string> WorkIds(WorkMetadata work)
    {
        HashSet<string> ids = new(StringComparer.Ordinal);
        foreach (var reference in work.References)
        {
            bool valid = reference.Source switch
            {
                "vndb" => TitleMatching.Rx(@"^v[1-9]\d*$").IsMatch(reference.Id),
                "steam" or "bangumi" => TitleMatching.Rx(@"^[1-9]\d*$").IsMatch(reference.Id),
                _ => false
            };
            if (valid) ids.Add(reference.Source + ":" + reference.Id);
        }
        return ids;
    }

    private static string Site(string id)
    {
        int separator = id.IndexOf(':');
        return separator < 0 ? id : id[..separator];
    }

    internal static bool HasConflictingIds(IEnumerable<string> ids)
        => ids.GroupBy(Site, StringComparer.Ordinal).Any(group => group.Distinct(StringComparer.Ordinal).Skip(1).Any());

    private readonly record struct Identifiers(
        ImmutableArray<string> Matched, bool Conflict, bool Physical, bool TitleIndex, bool Sidecar,
        bool Bridge, bool DirectoryBridge);

    private Identifiers MatchIds(HashSet<string> ids, TitleProvenance sources, string[] canonical)
    {
        // A different ID on the same site contradicts local evidence. Absence
        // of that site on the card is neutral. Keep direct matches first.
        bool conflict = conflictingIds ||
            trusted.Any(id => !ids.Contains(id) && ids.Any(other => Site(other) == Site(id)));
        List<string> matched = [.. trusted.Where(ids.Contains)];
        bool bridge = false, directoryBridge = false;
        foreach (var proof in evidence.IndexProofs.IsDefault ? [] : evidence.IndexProofs)
        {
            if (!ConnectsTitles(proof, sources, canonical)) continue;
            foreach (var id in proof.References)
            {
                if (!ids.Contains(id)) continue;
                if (!matched.Contains(id)) matched.Add(id);
                bridge = true;
                directoryBridge |= proof.Source is "folder" or "product-name" or "file-description" or
                    "executable-name";
            }
        }

        bool From(string source) => evidence.References.Any(id => id.Source == source && ids.Contains(id.Value));
        return new([.. matched], conflict,
            Physical: From("steam-file") || From("steam-config"),
            TitleIndex: From("title-index"), Sidecar: From("sidecar"),
            Bridge: bridge, DirectoryBridge: directoryBridge);
    }

    private bool ConnectsTitles(TitleIndexProof proof, TitleProvenance sources, string[] canonical)
    {
        // Local title, official name and IDs must all belong to the same row.
        // A name the user entered cannot supply both sides of a proof.
        if (!IsAnchor(proof.Source) || proof.Source == "custom-name" || !sources.Human(proof.ObservedTitle))
            return false;
        return local.Any(title => title.Source == proof.Source && batch.Exact(title.Value, proof.ObservedTitle)) &&
            proof.RecordNames.Any(name => batch.Exact(name, proof.ObservedTitle)) &&
            canonical.Any(name => proof.RecordNames.Any(row => batch.Exact(name, row))) &&
            !HasConflictingIds(proof.References);
    }
}

// Ranking folds accents; release identity uses the legacy index key. Both must
// exclude purely machine-generated names from independent evidence.
internal sealed class TitleProvenance(WorkMetadata work, Func<string, string> key)
{
    private readonly ILookup<string, TitleEvidence> byName = (work.TitleEvidence ?? [])
        .ToLookup(t => key(t.Text), StringComparer.Ordinal);

    private static bool IsOfficial(TitleEvidence t) => !t.IsMachine && t.Kind is "official" or "original" or "latin";

    public IEnumerable<string> Official => (work.TitleEvidence ?? []).Where(IsOfficial).Select(t => t.Text);
    public string[] Primary => [.. new[] { work.Title, work.OriginalTitle }.Where(t => Allowed(t, IsOfficial))];

    public bool Human(string title) => Allowed(title, static t => !t.IsMachine);

    private bool Allowed(string title, Func<TitleEvidence, bool> accept)
    {
        var matches = byName[key(title)];
        return !matches.Any() || matches.Any(accept);
    }
}
