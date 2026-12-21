using System.Globalization;

namespace TheOrder.Application.Playground;

// One usage sample describes a request. Combine propagates missing token counts.
// Money is accumulated separately because the price tier can change per request.
public sealed record PlaygroundUsage(long? InputTokens = null, long? OutputTokens = null, long? ReasoningTokens = null,
    long? CachedInputTokens = null, int? Searches = null, int? Fetches = null)
{
    // InputTokens includes uncached, cache reads and cache writes. OutputTokens
    // includes reasoning; ReasoningTokens is a subset, never an extra charge.
    public string? BillingModel { get; init; }
    public string? ServiceTier { get; init; }
    public decimal? ReportedCostUsd { get; init; }
    public long? CacheWriteInputTokens { get; init; }
    public long? CacheWrite5mInputTokens { get; init; }
    public long? CacheWrite1hInputTokens { get; init; }
    public long? CacheWrite30mInputTokens { get; init; }
    public long? CacheWrite12hInputTokens { get; init; }

    internal static PlaygroundUsage? Combine(PlaygroundUsage? a, PlaygroundUsage? b)
    {
        if (a is null) return b;
        if (b is null) return a;
        // Nullable addition intentionally keeps a missing count unknown.
        checked
        {
            return new(
                a.InputTokens + b.InputTokens,
                a.OutputTokens + b.OutputTokens,
                a.ReasoningTokens + b.ReasoningTokens,
                a.CachedInputTokens + b.CachedInputTokens,
                a.Searches + b.Searches,
                a.Fetches + b.Fetches)
            {
                BillingModel = a.BillingModel == b.BillingModel ? a.BillingModel : null,
                ServiceTier = a.ServiceTier == b.ServiceTier ? a.ServiceTier : null,
                ReportedCostUsd = a.ReportedCostUsd + b.ReportedCostUsd,
                CacheWriteInputTokens = a.CacheWriteInputTokens + b.CacheWriteInputTokens,
                CacheWrite5mInputTokens = a.CacheWrite5mInputTokens + b.CacheWrite5mInputTokens,
                CacheWrite1hInputTokens = a.CacheWrite1hInputTokens + b.CacheWrite1hInputTokens,
                CacheWrite30mInputTokens = a.CacheWrite30mInputTokens + b.CacheWrite30mInputTokens,
                CacheWrite12hInputTokens = a.CacheWrite12hInputTokens + b.CacheWrite12hInputTokens
            };
        }
    }

    public static bool IsValid(PlaygroundUsage? usage)
    {
        if (usage is null) return true;
        static bool InvalidCount(long? tokens) => tokens is < 0 or > 1_000_000_000_000;
        static bool InvalidId(string? id, int limit) => id is not null &&
            (id.Length > limit || string.IsNullOrWhiteSpace(id) || id.Any(char.IsControl));

        if (InvalidCount(usage.InputTokens) || InvalidCount(usage.OutputTokens) || InvalidCount(usage.ReasoningTokens)
            || InvalidCount(usage.CachedInputTokens) || InvalidCount(usage.CacheWriteInputTokens)
            || InvalidCount(usage.CacheWrite5mInputTokens) || InvalidCount(usage.CacheWrite1hInputTokens)
            || InvalidCount(usage.CacheWrite30mInputTokens) || InvalidCount(usage.CacheWrite12hInputTokens)
            || usage.Searches < 0 || usage.Fetches < 0 || usage.ReportedCostUsd is < 0 or > 1_000_000_000m
            || InvalidId(usage.BillingModel, 180) || InvalidId(usage.ServiceTier, 64)
            || usage.ReasoningTokens > usage.OutputTokens)
            return false;

        long writes = usage.CacheWriteInputTokens ?? 0;
        return (usage.InputTokens is null || writes + (usage.CachedInputTokens ?? 0) <= usage.InputTokens)
            && (usage.CacheWrite5mInputTokens ?? 0) + (usage.CacheWrite1hInputTokens ?? 0) <= writes
            && (usage.CacheWrite30mInputTokens ?? 0) + (usage.CacheWrite12hInputTokens ?? 0) <= writes;
    }

    public static bool IsLegacyClaude(PlaygroundMessage message) =>
        message.Provider == PlaygroundProviderKind.Claude
        && message.Role == "assistant" && message.Cost is null && message.Usage is { } usage
        && usage.BillingModel is null && usage.ServiceTier is null && usage.ReportedCostUsd is null
        && usage.CacheWriteInputTokens is null
        && usage.CacheWrite5mInputTokens is null && usage.CacheWrite1hInputTokens is null
        && usage.CacheWrite30mInputTokens is null && usage.CacheWrite12hInputTokens is null;

    public static bool ValidHistory(PlaygroundMessage message)
    {
        if (!IsLegacyClaude(message)) return IsValid(message.Usage);
        var usage = message.Usage!;
        // CachedInputTokens was an independent old bucket, so it may exceed
        // InputTokens. All bounds and the remaining relationships stay strict.
        return usage.CachedInputTokens is not < 0 and not > 1_000_000_000_000
            && IsValid(usage with { CachedInputTokens = null });
    }
}

public sealed record PlaygroundCostEstimate(string Currency, decimal? Minimum, decimal? Maximum,
    bool IsActual, bool IsComplete, string Notice)
{
    public static PlaygroundCostEstimate Unknown(string notice) => new("USD", null, null, false, false, notice);

    public static bool IsValid(PlaygroundCostEstimate? cost) => cost is null || cost.Currency == "USD"
        && cost.Minimum is not < 0 and not > 1_000_000_000m && cost.Maximum is not < 0 and not > 1_000_000_000m
        && (cost.Minimum is null) == (cost.Maximum is null) && (cost.Minimum is null || cost.Maximum >= cost.Minimum)
        && (!cost.IsActual || cost.IsComplete && cost.Minimum is not null && cost.Minimum == cost.Maximum)
        && (!cost.IsComplete || cost.Minimum is not null) && cost.Notice is { Length: <= 2000 };

    // A serialized amount only counts as reported when the provider's usage backs it.
    internal bool Matches(PlaygroundMessage message) => !IsActual ||
        message.Provider == PlaygroundProviderKind.Grok && message.Usage?.ReportedCostUsd == Minimum;

    public static PlaygroundCostEstimate Combine(PlaygroundCostEstimate? previous, PlaygroundCostEstimate next)
    {
        if (previous is null) return next;
        if (!IsValid(previous) || !IsValid(next) || previous.Currency != next.Currency)
            return Unknown("费用无法可靠合并。");
        decimal? min = previous.Minimum is null && next.Minimum is null
            ? null
            : (previous.Minimum ?? 0) + (next.Minimum ?? 0);
        decimal? max = previous.Maximum is null && next.Maximum is null
            ? null
            : (previous.Maximum ?? 0) + (next.Maximum ?? 0);
        bool complete = previous.IsComplete && next.IsComplete;
        string notice = previous.Notice == next.Notice ? previous.Notice : previous.Notice + " " + next.Notice;
        return new("USD", min, max, previous.IsActual && next.IsActual && complete, complete,
            MediaFields.Prefix(notice, 1800));
    }

    public static string Format(PlaygroundCostEstimate? cost)
    {
        if (cost is null || !IsValid(cost) || cost.Minimum is null || cost.Maximum is null)
            return "费用未知";
        string amount = cost.Minimum == cost.Maximum
            ? Money(cost.Minimum.Value)
            : Money(cost.Minimum.Value) + "–" + Money(cost.Maximum.Value);
        return (cost.IsActual ? "实际 " : cost.IsComplete ? "估算 " : "部分估算 ") + amount;
    }

    private static string Money(decimal value) => "US$" + (value > 0 && value < .000001m
        ? "<0.000001"
        : value.ToString("0.######", CultureInfo.InvariantCulture));
}
