using System.Collections.Immutable;

namespace TheOrder.Domain;

public static class GameProgress
{
    // Keep the persisted pre-existing "planned" value for 未设置; 想玩 is a distinct Native value.
    public const string Default = "planned";
    // Highest progress wins on merge. This is also the edit order, not the shelf's filter order.
    private static readonly (string Key, string Label)[] Stages =
    [
        ("completed", "玩过"), ("playing", "在玩"), ("wish", "想玩"),
        ("paused", "搁置"), ("dropped", "放弃"), (Default, "未设置")
    ];
    public static readonly ImmutableArray<string> Ordered = [.. Stages.Select(s => s.Key)];

    public static bool Valid(string value) => Ordered.Contains(value);

    public static string Higher(string first, string second) => Index(first) <= Index(second) ? first : second;

    public static string Label(string value) => Stages[Index(value)].Label;

    private static int Index(string value)
    {
        var index = Ordered.IndexOf(value);
        return index >= 0 ? index : throw new InvalidDataException("游玩状态无效。");
    }
}
