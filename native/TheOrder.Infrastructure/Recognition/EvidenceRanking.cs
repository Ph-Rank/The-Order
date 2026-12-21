using TheOrder.Domain;

namespace TheOrder.Infrastructure.Recognition;

// High confidence is a suggestion. Only the application can authorize a binding.
public sealed class EvidenceRanking : IRecognitionRanker
{
    internal enum Doubt { None, IdentifierSplit, Tie }

    internal const string SplitReason = "来源编号同时支持多个作品，需要核对";
    internal const string TieReason = "前两候选证据接近，需要补充线索";
    internal const double TieMargin = .075;

    public ImmutableArray<RankedRecognitionCandidate> Rank(
        RecognitionEvidence evidence, IEnumerable<WorkMetadata> works,
        IReadOnlyDictionary<string, ImmutableArray<ReleaseIdentity>>? releases = null,
        CancellationToken cancellation = default)
        => Score(evidence, works, releases, cancellation, new(cancellation), out _);

    internal static ImmutableArray<RankedRecognitionCandidate> Score(
        RecognitionEvidence evidence, IEnumerable<WorkMetadata> works,
        IReadOnlyDictionary<string, ImmutableArray<ReleaseIdentity>>? releases,
        CancellationToken cancellation, TitleMatching.Batch batch, out Doubt doubt)
    {
        if (evidence.Titles.Length > RecognitionEvidence.MaxTitles ||
            evidence.References.Length > RecognitionEvidence.MaxReferences)
            throw new InvalidDataException("识别证据超过上限。");

        var scoring = new CandidateScoring(evidence, batch);
        var candidates = new List<ScoredWork>();
        foreach (var work in UniqueWorks(works, cancellation))
        {
            cancellation.ThrowIfCancellationRequested();
            candidates.Add(scoring.Assess(work, releases?.GetValueOrDefault(work.Id) ?? []));
        }

        // Only eligible candidates compete on evidence level. Retain every rejected
        // candidate for manual review, using a culture-independent ID tie-break.
        var ranked = candidates.OrderByDescending(row => row.Eligible)
            .ThenByDescending(row => row.Eligible ? row.Candidate.EvidenceLevel : 0)
            .ThenByDescending(row => row.Candidate.Confidence)
            .ThenBy(row => row.Candidate.Work.Id, StringComparer.Ordinal)
            .ToArray();

        doubt = Doubt.None;
        if (ranked is [{ Eligible: true } best, ..])
        {
            doubt = CheckCompetitors(best, ranked);
            var top = best.Candidate with
            {
                HighConfidence = doubt == Doubt.None,
                Reason = doubt switch
                {
                    Doubt.IdentifierSplit => SplitReason,
                    Doubt.Tie => TieReason,
                    _ => best.Candidate.Reason
                }
            };
            ranked[0] = best with { Candidate = top };
        }
        cancellation.ThrowIfCancellationRequested();
        return [.. ranked.Select(row => row.Candidate)];
    }

    private static IEnumerable<WorkMetadata> UniqueWorks(IEnumerable<WorkMetadata> works,
        CancellationToken cancellation)
    {
        var unique = new Dictionary<string, WorkMetadata>(StringComparer.Ordinal);
        int inspected = 0;
        foreach (var work in works)
        {
            cancellation.ThrowIfCancellationRequested();
            if (++inspected > 1024) throw new InvalidDataException("识别候选输入超过上限。");
            unique[work.Id] = work; // A later card supersedes an earlier one with the same ID.
            if (unique.Count > RecognitionIdentity.MaxCandidates)
                throw new InvalidDataException($"识别候选超过{RecognitionIdentity.MaxCandidates}项上限。");
        }
        return unique.Values;
    }

    private static Doubt CheckCompetitors(ScoredWork best, ScoredWork[] ranked)
    {
        var top = best.Candidate;
        bool tied = false;
        bool checkedMargin = false;
        foreach (var other in ranked.AsSpan(1))
        {
            var rival = other.Candidate;
            bool identified = !rival.MatchedReferences.IsEmpty;
            if (!top.MatchedReferences.IsEmpty && identified)
                return Doubt.IdentifierSplit;

            // A conflicting VNDB identity can veto an index match even at a lower
            // level. Same-level title ties must never mask an identifier split.
            if (top.EvidenceLevel == 2 && best.Vndb.Length > 0 && other.Vndb.Length > 0 &&
                (other.FullCanonical || other.Eligible || identified) && !other.Vndb.Intersect(best.Vndb).Any())
                return Doubt.IdentifierSplit;

            if (rival.EvidenceLevel < top.EvidenceLevel) continue;
            if (!best.Physical && best.FullCanonical && other.FullCanonical && rival.Confidence >= .9)
                tied = true;

            // Compare the first qualifying rival in rank order, not the maximum
            // score across rejected and eligible works.
            if (!checkedMargin && (other.Eligible || rival.Confidence >= .85 || identified))
            {
                checkedMargin = true;
                tied |= top.Confidence - rival.Confidence < TieMargin;
            }
        }
        return tied ? Doubt.Tie : Doubt.None;
    }
}

internal readonly record struct ScoredWork(
    RankedRecognitionCandidate Candidate, bool Eligible, bool FullCanonical, bool Physical, string[] Vndb);
