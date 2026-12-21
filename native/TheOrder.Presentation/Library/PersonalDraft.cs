using System.Runtime.CompilerServices;

namespace TheOrder.Presentation;

public sealed class PersonalDraft : ObservableState
{
    public GameDetails Source { get; }
    public AspectRatingDraft AspectScores { get; }
    private readonly PersonalInput original;
    private PersonalInput values;

    public PersonalDraft(GameDetails source)
    {
        Source = source;
        original = values = PersonalInput.From(source.Entry);
        AspectScores = new(source.Entry.PersonalRating, source.Entry.RatingAspects);
        AspectScores.PropertyChanged += (_, _) => Changed(nameof(IsDirty));
    }

    private void Edit(PersonalInput next, [CallerMemberName] string? property = null)
    {
        if (Set(ref values, next, property)) Changed(nameof(IsDirty));
    }

    public string Name { get => values.Name; set => Edit(values with { Name = value }); }
    public string Status { get => values.Status; set => Edit(values with { Status = value }); }
    public string Rating { get => values.Rating; set => Edit(values with { Rating = value }); }
    public string Notes { get => values.Notes; set => Edit(values with { Notes = value }); }
    public string Categories { get => values.Categories; set => Edit(values with { Categories = value }); }
    public string Tags { get => values.Tags; set => Edit(values with { Tags = value }); }
    public bool Favorite { get => values.Favorite; set => Edit(values with { Favorite = value }); }
    public bool IsDirty => values != original || AspectScores.IsDirty;
    public PersonalInput Input => values with { AspectScores = AspectScores.Change };
}
