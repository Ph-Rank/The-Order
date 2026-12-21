using TheOrder.Application.Playground;

namespace TheOrder.Infrastructure.PlaygroundProviders;

// Official services only. API credentials never form part of provider requests,
// model metadata, continuations, source records or diagnostics.
public static class PlaygroundProviderRegistry
{
    public static ImmutableArray<IPlaygroundProvider> Create(HttpClient client, IPlaygroundCredentials credentials)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(credentials);
        return [.. Enum.GetValues<PlaygroundProviderKind>()
            .Select(kind => new NativePlaygroundProvider(kind, client, credentials))];
    }
}

internal sealed partial class NativePlaygroundProvider(PlaygroundProviderKind kind, HttpClient client,
    IPlaygroundCredentials credentials) : IPlaygroundProvider
{
    public PlaygroundProviderKind Kind { get; } = kind;
    public string DefaultEndpoint => PlaygroundEndpointPolicy.Default(Kind);

    private string OfficialEndpoint(string endpoint)
    {
        try
        {
            return PlaygroundEndpointPolicy.Normalize(Kind, string.IsNullOrWhiteSpace(endpoint)
                ? DefaultEndpoint
                : endpoint.Trim());
        }
        catch (ArgumentException)
        {
            throw new PlaygroundProviderException(new(PlaygroundFailureKind.Unsupported, "仅支持此服务商的官方 HTTPS 端点与路径。"));
        }
    }

    private const string ClaudeVersion = "2026-10-21";

    public PlaygroundCapabilities Capabilities(string model, string endpoint)
    {
        OfficialEndpoint(endpoint);
        string id = string.IsNullOrWhiteSpace(model) ? "" : CleanModel(model);
        return ModelCapabilities(id);
    }

    private static string CleanModel(string model)
    {
        model = model.Trim();
        if (model.StartsWith("models/", StringComparison.Ordinal)) model = model[7..];
        if (model.Length is < 1 or > 160 ||
            model.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':' or '/')))
            throw InvalidModel();
        return model;
    }

    private static PlaygroundProviderException InvalidModel() =>
        new(new(PlaygroundFailureKind.ModelUnavailable, "请填写有效的模型 ID。"));
}
