using System.Globalization;

namespace TheOrder.Application.Playground;

public enum PlaygroundChargeKind { Discussion, PublicSearch, PublicFetch }

public sealed record PlaygroundPriceQuote(string Currency, decimal InputPerMillion, decimal OutputPerMillion,
    decimal CachedInputPerMillion, string SourceUrl, DateTimeOffset VerifiedAt, string Notice);

// Public list prices, not account balances, negotiated discounts or invoices.
// Exact IDs only: an unknown model never inherits another generation's price.
public static class PlaygroundPricing
{
    private const decimal Million = 1_000_000m;
    private static readonly DateTimeOffset Verified = new(2026, 10, 31, 0, 0, 0, TimeSpan.Zero);

    public static PlaygroundPriceQuote? Quote(PlaygroundProviderKind provider, string model, DateTimeOffset at)
    {
        var rate = PlaygroundModels.Rates(provider, model, at);
        return rate is null ? null : new("USD", rate.Input, rate.Output, rate.Cache, rate.Source, Verified,
            rate.Notice + " 每百万token；输出价包含思考。缓存命中另计，搜索另计；不代表账户折扣或最终账单。");
    }

    public static string Describe(PlaygroundProviderKind provider, string model, DateTimeOffset at)
    {
        if (provider == PlaygroundProviderKind.ChatGPT) return "使用 ChatGPT 额度";
        var rate = PlaygroundModels.Rates(provider, model, at);
        if (rate is null) return "收费标准尚未核实";
        string Range(decimal value) => provider == PlaygroundProviderKind.DeepSeek
            ? Number(value / 2) + "–" + Number(value)
            : Number(value);
        return "输入 US$" + Range(rate.Input) + " · 输出 US$" + Range(rate.Output) + " / 百万 token"
            + (provider == PlaygroundProviderKind.DeepSeek ? "（峰谷）" : rate.LongThreshold is not null ? "（长上下文另价）" : "");
    }

    public static PlaygroundCostEstimate Calculate(PlaygroundProviderKind provider, string model,
        PlaygroundUsage? usage, DateTimeOffset at, PlaygroundChargeKind kind = PlaygroundChargeKind.Discussion)
    {
        if (provider == PlaygroundProviderKind.ChatGPT)
            return PlaygroundCostEstimate.Unknown("使用 ChatGPT 额度；可在 ChatGPT 用量设置中查看和管理。");
        if (usage is null || !PlaygroundUsage.IsValid(usage))
            return PlaygroundCostEstimate.Unknown("未取得完整计费用量；请求可能已经计费。");
        if (provider == PlaygroundProviderKind.Grok && usage.ReportedCostUsd is { } actual)
            return new("USD", actual, actual, true, true,
                "服务商返回的本次实际收费，已含其工具与折扣；不是账户余额。");
        if (provider == PlaygroundProviderKind.DeepSeek && kind != PlaygroundChargeKind.Discussion)
            return DeepSeekRequest(usage, at, kind);

        var rate = PlaygroundModels.Rates(provider, usage.BillingModel ?? model, at);
        if (rate is null)
            return PlaygroundCostEstimate.Unknown("该实际计费型号的单价尚未核实，未套用其他型号价格。");

        var notices = new List<string>();
        var (low, high) = TokenCost(provider, usage, rate, notices);
        if (provider == PlaygroundProviderKind.DeepSeek)
        {
            low /= 2;
            if (PossiblePeak(at)) notices.Add("中国法定节假日未核实，按峰/谷区间估算。");
            else high /= 2;
        }

        // Tiers apply to tokens only. Add the tool fee after the multiplier.
        decimal? multiplier = TierMultiplier(provider, usage.ServiceTier);
        if (multiplier is null) notices.Add("服务档位价格尚未核实。");
        low *= multiplier ?? 1;
        high *= multiplier ?? 1;
        bool complete = usage.InputTokens.HasValue && usage.OutputTokens.HasValue && multiplier.HasValue;
        if (kind == PlaygroundChargeKind.PublicSearch)
        {
            var fee = SearchCost(provider, usage.Searches, notices);
            low += fee.Low;
            high += fee.High;
            complete &= usage.Searches.HasValue;
        }

        if (usage.InputTokens is null && usage.OutputTokens is null
            && (kind != PlaygroundChargeKind.PublicSearch || usage.Searches is not > 0))
            return PlaygroundCostEstimate.Unknown(string.Join(" ", notices));
        return new("USD", low, high, false, complete, "按公开单价估算（非账单）；每次请求单独计价，思考已含输出。 "
            + string.Join(" ", notices) + " 来源核验2026-10-31：" + rate.Source);
    }

    private static (decimal Low, decimal High) TokenCost(PlaygroundProviderKind provider, PlaygroundUsage usage,
        PlaygroundModels.Rate rate, List<string> notices)
    {
        bool longContext = usage.InputTokens > rate.LongThreshold;
        if (longContext) notices.Add("已按本次全部输入的长上下文价格计算。");

        decimal inputFactor = longContext ? rate.LongInput : 1;
        decimal outputRate = rate.Output * (longContext ? rate.LongOutput : 1);
        var (low, high) = InputCost(provider, usage, rate.Input * inputFactor, rate.Cache * inputFactor, notices);

        // Output already includes reasoning. Its upper bound depends on the input tier.
        if (usage.OutputTokens is { } output)
        {
            decimal price = output * outputRate / Million;
            low += price;
            high += price;
        }
        else notices.Add("缺少输出用量。");

        if (usage.InputTokens is null && rate.LongThreshold is not null)
        {
            high *= Math.Max(rate.LongInput, rate.LongOutput);
            notices.Add("输入规模未知，不能确认长上下文档。");
        }
        return (low, high);
    }

    private static (decimal Low, decimal High) InputCost(PlaygroundProviderKind provider, PlaygroundUsage usage,
        decimal inputRate, decimal cacheRate, List<string> notices)
    {
        if (usage.InputTokens is not { } input)
        {
            notices.Add("缺少输入用量。");
            return (0, 0);
        }

        long writes = usage.CacheWriteInputTokens ?? 0;
        long cached = usage.CachedInputTokens ?? 0;
        long ordinary = input - writes - cached;
        decimal high = ordinary * inputRate / Million + cached * cacheRate / Million;
        decimal low = high;
        if (usage.CachedInputTokens is null)
        {
            low -= ordinary * (inputRate - cacheRate) / Million;
            notices.Add("缓存命中未返回，保留缓存至普通输入价格区间。");
        }
        if (writes == 0) return (low, high);

        bool openAI = provider == PlaygroundProviderKind.OpenAI;
        long shorter = (openAI ? usage.CacheWrite30mInputTokens : usage.CacheWrite5mInputTokens) ?? 0;
        long longer = (openAI ? usage.CacheWrite12hInputTokens : usage.CacheWrite1hInputTokens) ?? 0;
        long unknown = writes - shorter - longer;
        decimal longMultiplier = openAI ? 2.5m : 2;
        decimal known = shorter * 1.25m + longer * longMultiplier;
        low += (known + unknown * 1.25m) * inputRate / Million;
        high += (known + unknown * longMultiplier) * inputRate / Million;
        if (unknown > 0) notices.Add("缓存写入保留时长未知，按已核实两档区间估算。");
        return (low, high);
    }

    private static (decimal Low, decimal High) SearchCost(PlaygroundProviderKind provider, int? searches,
        List<string> notices)
    {
        if (searches is null)
        {
            notices.Add("搜索次数未返回，未含未知搜索费。");
            return (0, 0);
        }
        if (provider == PlaygroundProviderKind.Gemini)
        {
            if (searches > 0) notices.Add("Google共享免费额度未知，搜索费按US$0–0.014/查询计入区间。");
            return (0, searches.Value * .014m);
        }
        decimal fee = searches.Value * (provider == PlaygroundProviderKind.Grok ? .005m : .01m);
        return (fee, fee);
    }

    private static PlaygroundCostEstimate DeepSeekRequest(PlaygroundUsage usage, DateTimeOffset at,
        PlaygroundChargeKind kind)
    {
        int? count = kind == PlaygroundChargeKind.PublicSearch ? usage.Searches : usage.Fetches;
        if (count is null)
            return PlaygroundCostEstimate.Unknown("未取得独立搜索/网页读取成功请求数。");
        decimal fee = at < new DateTimeOffset(2026, 10, 31, 16, 0, 0, TimeSpan.Zero) ? 0 : count.Value * .00075m;
        return new("USD", fee, fee, false, true, "按DeepSeek成功请求数与调用时段估算；北京时间2026-11-01前搜索/Fetch免费，其后每千次US$0.75。");
    }

    private static bool PossiblePeak(DateTimeOffset at)
    {
        var utc = at.UtcDateTime;
        return utc.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)
            && (utc.Hour is >= 1 and < 4 or >= 6 and < 10);
    }

    private static decimal? TierMultiplier(PlaygroundProviderKind provider, string? tier)
    {
        if (tier is null or "default" or "standard" or "auto") return 1;
        return provider switch
        {
            PlaygroundProviderKind.OpenAI => tier switch
            {
                "fast" or "priority" => 2m,
                "ultrafast" => 6m,
                "flex" or "batch" => .5m,
                _ => null
            },
            PlaygroundProviderKind.Grok => tier switch { "priority" => 2m, "batch" => .8m, _ => null },
            _ => null
        };
    }

    public static PlaygroundCostEstimate ForMessage(PlaygroundMessage message)
    {
        if (message.Cost is { } saved && PlaygroundCostEstimate.IsValid(saved) && saved.Matches(message))
            return saved;
        if (message.Provider is not { } provider || message.Model is not { Length: > 0 } model)
            return PlaygroundCostEstimate.Unknown("旧记录缺少计费型号。");
        if (PlaygroundUsage.IsLegacyClaude(message))
        {
            if (!PlaygroundUsage.ValidHistory(message))
                return PlaygroundCostEstimate.Unknown("旧Claude用量无效，未推定为免费请求。");
            var usage = message.Usage!;
            // Only old Claude stored uncached input separately from cache hits.
            // Interpret a copy for display; never migrate or rewrite the record.
            var known = usage with
            {
                InputTokens = usage.InputTokens is { } input
                    ? input + (usage.CachedInputTokens ?? 0) : null,
                CachedInputTokens = usage.CachedInputTokens ?? 0
            };
            var legacy = Calculate(provider, model, known, message.CreatedAt);
            return legacy with
            {
                IsActual = false,
                IsComplete = false,
                Notice = "旧Claude记录：输入为未缓存用量，缓存命中另列；仅估算可确认部分，缓存写入及逐请求档位未知。 " + legacy.Notice
            };
        }
        var estimate = Calculate(provider, model, message.Usage, message.CreatedAt);
        // Historical Usage aggregates tool rounds: tier thresholds and models
        // cannot be reconstructed from that sum. Never call it a complete bill.
        return estimate with
        {
            IsActual = false,
            IsComplete = false,
            Notice = "旧记录按消息时间与汇总用量估算；缺少逐请求档位、研究型号和搜索计费信息。 " + estimate.Notice
        };
    }

    private static string Number(decimal value) => value.ToString("0.######", CultureInfo.InvariantCulture);
}
