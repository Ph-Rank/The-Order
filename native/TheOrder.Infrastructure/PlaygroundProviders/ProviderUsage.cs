using System.Text.Json.Nodes;
using TheOrder.Application.Playground;
using static TheOrder.Infrastructure.PlaygroundProviders.ProviderJson;

namespace TheOrder.Infrastructure.PlaygroundProviders;

// Token reports arrive in fragments. Keep raw provider counters separate
// from the normalized totals so a later delta cannot count a cache hit twice.
internal sealed class ProviderUsage(PlaygroundProviderKind kind)
{
    private long? geminiVisibleOutputTokens;
    private long? claudeUncachedInputTokens;
    private string? billingModel, serviceTier;
    public PlaygroundUsage? Total { get; private set; }

    public void ReadEnvelope(JsonNode? root)
    {
        if (root is null) return;
        billingModel = UsageLabel(root["model"], 180) ?? billingModel;
        serviceTier = UsageLabel(root["service_tier"], 64) ?? serviceTier;
        if (root["usage"] is { } counters)
            Merge(counters);
        else if (Total is { } prior)
            Total = prior with { BillingModel = billingModel, ServiceTier = serviceTier };
    }

    public void Merge(JsonNode? value)
    {
        if (value is null) return;
        var prior = Total ?? new();
        int? searches = ReportedSearches(value);
        var details = value["input_tokens_details"];
        long? reasoning = ReadInteger(value["output_tokens_details"]?["reasoning_tokens"])
            ?? ReadInteger(value["output_tokens_details"]?["thinking_tokens"])
            ?? ReadInteger(value["total_thought_tokens"]) ?? prior.ReasoningTokens;
        long? cached = ReadInteger(details?["cached_tokens"]) ?? ReadInteger(value["cache_read_input_tokens"])
            ?? ReadInteger(value["total_cached_tokens"]) ?? prior.CachedInputTokens;
        long? written = ReadInteger(details?["cache_write_tokens"])
            ?? ReadInteger(value["cache_creation_input_tokens"]) ?? prior.CacheWriteInputTokens;
        long? write5m = ReadInteger(value["cache_creation"]?["ephemeral_5m_input_tokens"])
            ?? prior.CacheWrite5mInputTokens;
        long? write1h = ReadInteger(value["cache_creation"]?["ephemeral_1h_input_tokens"])
            ?? prior.CacheWrite1hInputTokens;
        if (written is null && write5m is not null && write1h is not null)
            written = TokenTotal(write5m, write1h);

        long? input = InputTokens(value, cached, written, prior.InputTokens);
        long? output = OutputTokens(value, reasoning, prior.OutputTokens);
        decimal? reported = prior.ReportedCostUsd;
        if (kind == PlaygroundProviderKind.Grok && value.AsObject().ContainsKey("cost_in_usd_ticks"))
            reported = ReadInteger(value["cost_in_usd_ticks"]) is { } ticks ? ticks / 10_000_000_000m : null;

        serviceTier = UsageLabel(value["service_tier"], 64) ?? serviceTier;
        Total = new(input, output, reasoning, cached, searches ?? prior.Searches,
            ReadCount(value["server_tool_use"]?["tool_fetch"])
                ?? ReadCount(value["server_tool_use"]?["web_fetch_requests"]) ?? prior.Fetches)
        {
            BillingModel = billingModel,
            ServiceTier = serviceTier,
            ReportedCostUsd = reported,
            CacheWriteInputTokens = written,
            CacheWrite5mInputTokens = write5m,
            CacheWrite1hInputTokens = write1h,
            CacheWrite30mInputTokens = ReadInteger(details?["cache_write_tokens_details"]?["ttl_30m_tokens"])
                ?? prior.CacheWrite30mInputTokens,
            CacheWrite12hInputTokens = ReadInteger(details?["cache_write_tokens_details"]?["ttl_12h_tokens"])
                ?? prior.CacheWrite12hInputTokens
        };
    }

    private long? InputTokens(JsonNode value, long? cached, long? written, long? prior)
    {
        if (kind != PlaygroundProviderKind.Claude)
            return ReadInteger(value["input_tokens"]) ?? ReadInteger(value["total_input_tokens"]) ?? prior;

        // Claude excludes both cache reads and writes from input_tokens.
        claudeUncachedInputTokens = ReadInteger(value["input_tokens"]) ?? claudeUncachedInputTokens;
        return TokenTotal(claudeUncachedInputTokens, cached, written);
    }

    private long? OutputTokens(JsonNode value, long? reasoning, long? prior)
    {
        if (kind != PlaygroundProviderKind.Gemini)
            return ReadInteger(value["output_tokens"]) ?? ReadInteger(value["total_output_tokens"]) ?? prior;

        // Gemini reports visible tokens and thought tokens separately.
        geminiVisibleOutputTokens = ReadInteger(value["total_output_tokens"]) ?? geminiVisibleOutputTokens;
        return TokenTotal(geminiVisibleOutputTokens, reasoning);
    }

    private int? ReportedSearches(JsonNode value)
    {
        int? searches = ReadCount(value["server_tool_use"]?["web_search_requests"])
            ?? ReadCount(value["server_tool_use"]?["tool_search"]);
        // xAI exposes only web_search here. Source count is not request count.
        if (kind == PlaygroundProviderKind.Grok) searches ??= ReadCount(value["num_server_side_tools_used"]);
        if (value["grounding_tool_count"] is not JsonArray counts) return searches;

        int? total = null;
        foreach (var item in counts)
        {
            if (ReadString(item?["type"]) != "google_search" || ReadCount(item?["count"]) is not int count) continue;
            if (count > int.MaxValue - total.GetValueOrDefault()) throw Invalid("服务商检索用量超过安全范围。");
            total = total.GetValueOrDefault() + count;
        }
        return total ?? searches;
    }

    // Responses reports hosted invocations as typed output items, not
    // citations. An incomplete or duplicate record leaves the total unknown.
    public void CountCompletedSearches(JsonArray output)
    {
        if (kind is not (PlaygroundProviderKind.OpenAI or PlaygroundProviderKind.ChatGPT)) return;
        HashSet<string>? ids = null;
        foreach (var item in output)
        {
            if (ReadString(item?["type"]) != "web_search_call") continue;
            if (ReadString(item?["status"]) != "completed" || ReadString(item?["id"]) is not { Length: > 0 } id) return;
            ids ??= new(StringComparer.Ordinal);
            if (!ids.Add(id)) return;
        }
        if (Total is { } prior)
            Total = prior with { Searches = ids?.Count ?? 0 };
        else if (ids is not null)
            Total = new(Searches: ids.Count) { BillingModel = billingModel, ServiceTier = serviceTier };
    }

    private static long? TokenTotal(long? required, long? second, long? third = null)
    {
        if (required is not long total) return null;
        long add = second ?? 0;
        if (add > long.MaxValue - total) return null;
        total += add;
        add = third ?? 0;
        return add > long.MaxValue - total ? null : total + add;
    }

    private static string? UsageLabel(JsonNode? value, int maximum)
    {
        string text = ReadString(value);
        return text.Length > 0 && text.Length <= maximum && !text.Any(char.IsWhiteSpace) &&
            !text.Any(char.IsControl)
            ? text
            : null;
    }
}
