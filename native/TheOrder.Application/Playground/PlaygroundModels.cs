using Provider = TheOrder.Application.Playground.PlaygroundProviderKind;

namespace TheOrder.Application.Playground;

// Exact IDs. A price never grants capabilities or adds a model to the account's directory.
// ChatGPT shares the OpenAI request capabilities but never the API billing terms.
public static class PlaygroundModels
{
    private const string OpenAiSource = "https://developers.openai.com/api/docs/pricing";
    private const string GoogleSource = "https://ai.google.dev/gemini-api/docs/pricing";
    private const string ClaudeSource = "https://platform.claude.com/docs/en/about-claude/pricing";
    private const string GrokSource = "https://docs.x.ai/developers/pricing";
    private const string DeepSeekSource = "https://api-docs.deepseek.com/quick_start/pricing/";

    internal sealed record Rate(decimal Input, decimal Output, decimal Cache, string Source,
        long? LongThreshold = null, decimal LongInput = 1, decimal LongOutput = 1,
        string Notice = "");

    private static Rate OpenAI(decimal input, decimal output, decimal cache) =>
        new(input, output, cache, OpenAiSource, 272000, 2, 1.5m, "标准档；单次输入超过272K时整次输入/缓存×2、输出×1.5。");

    private static Rate DeepSeek(decimal input, decimal output, decimal cache) =>
        new(input, output, cache, DeepSeekSource, Notice: "谷时半价；峰窗UTC工作日01–04/06–10且排除中国法定节假日。");

    private readonly record struct Model(ImmutableArray<string> Efforts, Rate? Price, bool Images = true);

    private static readonly ImmutableArray<string> LowToHigh = ["low", "medium", "high"];
    private static readonly ImmutableArray<string> LowToXHigh = [.. LowToHigh, "xhigh"];
    private static readonly ImmutableArray<string> LowToMax = [.. LowToXHigh, "max"];
    private static readonly ImmutableArray<string> NoneToMax = ["none", .. LowToMax];
    private static readonly ImmutableArray<string> NoneToXHigh = ["none", .. LowToXHigh];
    private static readonly ImmutableArray<string> Claude4 = [.. LowToHigh, "max"];
    private static readonly ImmutableArray<string> DeepSeekLevels = ["none", .. LowToHigh, "max"];

    private static Model Lookup(Provider provider, string id, DateTimeOffset at) => (provider, id) switch
    {
        (Provider.OpenAI, "gpt-6.2-sol" or "gpt-6.2-astra") => new(LowToMax, null),
        (Provider.OpenAI, "gpt-6-astra") => new(LowToMax, OpenAI(10, 50, 1)),
        (Provider.OpenAI, "gpt-6.1-sol") => new(LowToMax, OpenAI(2, 10, .1m)),
        (Provider.OpenAI, "gpt-6.1-terra") => new(NoneToMax, OpenAI(1, 5, .05m)),
        (Provider.OpenAI, "gpt-6-luna") => new(NoneToMax, OpenAI(.1m, .5m, .01m)),
        (Provider.OpenAI, "gpt-5.4") => new(NoneToXHigh, OpenAI(2.5m, 15, .25m)),
        (Provider.OpenAI, "gpt-5.5") => new(NoneToXHigh, OpenAI(5, 30, .5m)),
        (Provider.Gemini, "gemini-4-hydrogen") => new(LowToXHigh, null),
        (Provider.Gemini, "gemini-4-carbon") => new(LowToHigh, null),
        (Provider.Gemini, "gemini-4-argon") =>
            new(LowToHigh, at < new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)
            ? new(2, 10, .1m, GoogleSource, Notice: "推广价至2026-11-30；12月起4/20/0.2美元。")
            : new(4, 20, .2m, GoogleSource)),
        (Provider.Gemini, "gemini-3.8-flash" or "gemini-3.6-flash") =>
            new(LowToHigh, at < new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero)
            ? new(.75m, 3.75m, .075m, GoogleSource, Notice: "推广价至2026-12-31；其后1.5/7.5/0.15美元。")
            : new(1.5m, 7.5m, .15m, GoogleSource)),
        (Provider.Gemini, "gemini-3.5-flash-lite") => new([], new(.3m, 2.5m, .03m, GoogleSource)),
        (Provider.Gemini, "gemini-3.1-pro-preview") => new([], new(2, 12, .2m, GoogleSource, 200000, 2, 1.5m,
            "单次输入超过200K时整次输入/缓存×2、输出×1.5。")),
        (Provider.Claude, "claude-fable-5-1") => new([], new(10, 50, .25m, ClaudeSource)),
        (Provider.Claude, "claude-fable-5") => new([], new(10, 50, 1, ClaudeSource)),
        (Provider.Claude, "claude-opus-5-5") => new(LowToMax, new(4, 20, .2m, ClaudeSource)),
        (Provider.Claude, "claude-opus-5") => new(LowToMax, new(5, 25, .5m, ClaudeSource)),
        (Provider.Claude, "claude-opus-4-6") => new(Claude4, new(5, 25, .5m, ClaudeSource)),
        (Provider.Claude, "claude-sonnet-5-5") => new([], new(2, 10, .1m, ClaudeSource)),
        (Provider.Claude, "claude-sonnet-5") => new([], new(2, 10, .2m, ClaudeSource)),
        (Provider.Claude, "claude-sonnet-4-6") => new(Claude4, new(3, 15, .3m, ClaudeSource)),
        (Provider.Claude, "claude-haiku-5-5") => new([], new(.1m, .5m, .01m, ClaudeSource, 100000, 5, 5,
            "单次全部输入超过100K时整次各类token价格×5。")),
        (Provider.Grok, "grok-4.7") => new(LowToXHigh, new(2, 6, .5m, GrokSource, 199999, 2, 2,
            "单次全部输入达到200K时整次各类token价格×2。")),
        (Provider.DeepSeek, "deepseek-flash") => new(DeepSeekLevels, DeepSeek(.3m, 1.2m, .006m)),
        (Provider.DeepSeek, "deepseek-v4-flash" or "deepseek-v4-flash-vision-exp") =>
            new([], DeepSeek(.3m, 1.2m, .006m)),
        (Provider.DeepSeek, "deepseek-v4-pro") => new(DeepSeekLevels, DeepSeek(1.32m, 3.96m, .044m), Images: false),
        _ => new([], null)
    };

    internal static Rate? Rates(Provider provider, string id, DateTimeOffset at) => Lookup(provider, id, at).Price;

    public static PlaygroundCapabilities Capabilities(Provider provider, string id)
    {
        var model = Lookup(PlaygroundEndpointPolicy.Group(provider), id, default);
        bool verified = !model.Efforts.IsEmpty;
        return new(verified, Streaming: true, Tools: verified, Search: verified)
        {
            ImageInput = verified && model.Images,
            ReasoningEfforts = model.Efforts,
            Notice = (provider == Provider.Claude ? "请使用限定工作区的 API Key；未限定 Key 暂不支持 workspace header。" : "")
                + (!verified ? "此模型未核实高级能力，仅尝试基础文字对话；可手动输入官方有效模型 ID。"
                : provider == Provider.Gemini ? "使用 Interactions；Google 搜索答复仅本次会话展示。"
                : provider == Provider.Claude ? "支持自适应思考与 effort；默认 high。"
                : provider == Provider.Grok ? "默认思考级别为 high；可降低思考级别，不能关闭。"
                : provider == Provider.DeepSeek ? "联网使用 DeepSeek 自研搜索与网页读取；中档为官方兼容值，实际与高档相同。" : null)
        };
    }
}
