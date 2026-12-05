using System.Collections.Immutable;
using System.Globalization;
using TheOrder.Application;
using TheOrder.Domain;

namespace TheOrder.Presentation;

public sealed class AspectRatingDraft : ObservableState
{
    private readonly string[] initial;
    private readonly string[] scores;
    private bool clear;

    public AspectRatingDraft(double? previousOverall = null, RatingAspects? previous = null)
    {
        PreviousOverall = previousOverall;
        initial = previous is null ? Enumerable.Repeat("", RatingAspects.Count).ToArray()
            : new[] { previous.Art, previous.Story, previous.Music, previous.Character, previous.Route,
                previous.System, previous.Voice, previous.ReplayValue }.Select(score => score.ToString(CultureInfo.InvariantCulture)).ToArray();
        scores = (string[])initial.Clone();
    }

    public double? PreviousOverall { get; }
    public bool IsCleared => clear;
    public bool HasInput => scores.Any(score => !string.IsNullOrWhiteSpace(score));
    public bool IsDirty => clear || !scores.SequenceEqual(initial);
    public RatingAspects? Preview => PersonalValues.TryParseAspectScores(scores, out var result) ? result : null;
    public Change<ImmutableArray<string>> Change => !IsDirty ? default : new(true, clear ? [] : [.. scores]);

    public string GetScore(int index) => scores[index];

    public void SetScore(int index, string score)
    {
        if (string.IsNullOrWhiteSpace(score)) score = "";
        if (scores[index] == score) return;
        scores[index] = score;
        clear = false;
        Changed(nameof(IsDirty));
    }

    public void Clear()
    {
        Array.Fill(scores, "");
        clear = PreviousOverall.HasValue;
        Changed(nameof(IsDirty));
    }
}
