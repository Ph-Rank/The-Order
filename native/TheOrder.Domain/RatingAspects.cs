using System.Text.Json.Serialization;

namespace TheOrder.Domain;

public sealed record RatingAspects(int Art, int Story, int Music, int Character, int Route, int System,
    int Voice, int ReplayValue)
{
    public const int Count = 8;

    [JsonIgnore]
    public double Average => (Art + Story + Music + Character + Route + System + Voice + ReplayValue) / (double)Count;

    [JsonIgnore]
    public int Rounded => (int)Math.Round(Average, MidpointRounding.AwayFromZero);

    [JsonIgnore]
    public bool IsValid => Valid(Art) && Valid(Story) && Valid(Music) && Valid(Character)
        && Valid(Route) && Valid(System) && Valid(Voice) && Valid(ReplayValue);

    private static bool Valid(int value) => value is >= 1 and <= 10;
}
