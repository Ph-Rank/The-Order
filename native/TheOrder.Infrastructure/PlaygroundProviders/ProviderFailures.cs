using System.Text.Json.Nodes;
using TheOrder.Application.Playground;
using static TheOrder.Infrastructure.PlaygroundProviders.ProviderJson;

namespace TheOrder.Infrastructure.PlaygroundProviders;

// HTTP status and typed stream errors share the same user-visible policy.
// Never copy free-form error messages from a server into the failure.
internal static class ProviderFailures
{
    public static PlaygroundFailure HttpFailure(int status, int? retry = null,
        PlaygroundFailureKind? detail = null)
    {
        var kind = detail ?? (status switch
        {
            401 => PlaygroundFailureKind.Authentication,
            402 => PlaygroundFailureKind.Quota,
            403 => PlaygroundFailureKind.AccessDenied,
            404 => PlaygroundFailureKind.ModelUnavailable,
            408 or 504 => PlaygroundFailureKind.Timeout,
            429 => PlaygroundFailureKind.RateLimited,
            400 or 422 => PlaygroundFailureKind.Unsupported,
            _ => PlaygroundFailureKind.Network
        });
        string text = kind switch
        {
            PlaygroundFailureKind.Authentication => "服务商拒绝了凭据，请检查所选服务商的 API Key。",
            PlaygroundFailureKind.Quota => "服务商提示额度不足，请检查该账号的用量与账单。",
            PlaygroundFailureKind.AccessDenied => "服务商拒绝访问；可能涉及权限、地区或服务政策。",
            PlaygroundFailureKind.ModelUnavailable => "此模型或接口当前不可用，可重新枚举模型或填写有效模型 ID。",
            PlaygroundFailureKind.RateLimited => "服务商请求过于频繁，请稍后手动重试。",
            PlaygroundFailureKind.Timeout => "服务商请求超时，可稍后手动重试。",
            PlaygroundFailureKind.Unsupported => "所选模型或接口不接受本次参数，请调整模型或高级设置。",
            _ => "服务商暂时不可用，请稍后手动重试。"
        };
        return new(kind, text, kind != PlaygroundFailureKind.Quota && (status is 408 or 429 or >= 500),
            status, retry);
    }

    public static string StructuredErrorCode(JsonNode? error) => error is JsonObject
        ? ReadString(error["code"], ReadString(error["type"]))
        : "";

    public static PlaygroundFailureKind? StructuredErrorKind(JsonNode? error) =>
        StructuredErrorKind(StructuredErrorCode(error));

    public static PlaygroundFailureKind? StructuredErrorKind(string code)
    {
        return code switch
        {
            "insufficient_quota" or "quota_exceeded" or "credit_balance_too_low" => PlaygroundFailureKind.Quota,
            "authentication_error" or "invalid_api_key" => PlaygroundFailureKind.Authentication,
            "rate_limit_error" or "rate_limit_exceeded" => PlaygroundFailureKind.RateLimited,
            "model_not_found" => PlaygroundFailureKind.ModelUnavailable,
            "permission_error" => PlaygroundFailureKind.AccessDenied,
            _ => null
        };
    }

    public static PlaygroundFailure ChatGptFailure(string code) =>
        ChatGptPlanFailure(code, null, null) ?? ChatGptHttpFallback(503, null, StructuredErrorKind(code));

    public static PlaygroundFailure? ChatGptPlanFailure(string code, int? status, int? retry) => code switch
    {
        "subscription_sharing_usage_limit_exceeded" => new(PlaygroundFailureKind.Quota,
            ChatGptSignInPolicy.UsageLimitMessage, false, status, retry),
        "subscription_sharing_usage_unavailable" or "subscription_sharing_user_unavailable" =>
            new(PlaygroundFailureKind.Network,
            "ChatGPT 额度服务暂时不可用，请稍后重试；登录信息已保留。", true, status, retry),
        "subscription_sharing_user_not_eligible" => new(PlaygroundFailureKind.AccessDenied,
            "此 ChatGPT 账号当前不符合套餐额度使用条件，请在 ChatGPT 中检查账号资格。", false, status),
        "chatpass_v2_scope_not_authorized" or "chatpass_v2_invalid_authorization_context" =>
            new(PlaygroundFailureKind.Authentication,
            "尚未授权此连接使用 ChatGPT 额度，请在「连接与授权」中重新授权。", false, status),
        "subscription_sharing_invalid_user" => new(PlaygroundFailureKind.Authentication,
            "ChatGPT 账号授权已失效，请重新登录此连接。", false, status),
        "subscription_sharing_unsupported_capability" or "subscription_sharing_route_not_supported" =>
            new(PlaygroundFailureKind.Unsupported,
            "ChatGPT 额度连接不支持本次模型或能力，请更换模型或调整设置。", false, status),
        _ => null
    };

    public static PlaygroundFailure ChatGptHttpFallback(int status, int? retry, PlaygroundFailureKind? detail)
    {
        var failure = HttpFailure(status, retry, detail);
        return failure.Kind == PlaygroundFailureKind.Authentication
            ? failure with { Message = "ChatGPT 拒绝了此连接的授权，请在「连接与授权」中检查所选账号。" }
            : failure;
    }
}
