using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using TheOrder.Application.Playground;
using static TheOrder.Infrastructure.PlaygroundProviders.ProviderFailures;
using static TheOrder.Infrastructure.PlaygroundProviders.ProviderJson;

namespace TheOrder.Infrastructure.PlaygroundProviders;

internal sealed partial class NativePlaygroundProvider
{
    private const string ClientRequestHeader = "X-Client-Request-Id";
    private const int HttpErrorLimit = 16 * 1024;
    private static readonly UTF8Encoding ResponseEncoding = new(false, true);
    private static readonly string[] SseFieldPrefixes = ["data:", "event:", "id:", "retry:"];

    private async Task<HttpResponseMessage> RequestAsync(string endpoint, string relative, HttpMethod method,
        JsonNode? body, CancellationToken cancellation, string? accountId = null)
    {
        endpoint = OfficialEndpoint(endpoint);
        string? secret;
        try
        {
            secret = Kind == PlaygroundProviderKind.ChatGPT
                       ? await credentials.ReadForAccountAsync(Kind, endpoint, accountId,
                           cancellation).ConfigureAwait(false)
                       : await credentials.ReadAsync(Kind, endpoint, cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ChatGptAuthException e)
        {
            throw new PlaygroundProviderException(new(e.Kind == ChatGptAuthFailure.Network
                       ? PlaygroundFailureKind.Network
                       : PlaygroundFailureKind.Authentication, e.Message, e.Kind == ChatGptAuthFailure.Network));
        }
        catch (Exception)
        {
            throw new PlaygroundProviderException(new(PlaygroundFailureKind.Authentication,
                Kind == PlaygroundProviderKind.ChatGPT
                       ? "无法安全读取 ChatGPT 连接，原资料已保留；请在连接设置中检查。" : "无法读取所选连接的凭据，请重新保存 API Key。"));
        }
        if (string.IsNullOrWhiteSpace(secret))
            throw new PlaygroundProviderException(new(PlaygroundFailureKind.Authentication,
                       Kind == PlaygroundProviderKind.ChatGPT ? "请先登录此 ChatGPT 账号并授权使用额度。" : "请先为此服务商保存 API Key。"));
        if (secret.Length > (Kind == PlaygroundProviderKind.ChatGPT
            ? 65536
            : 16384) || secret.Any(c => c is '\r' or '\n' || char.IsControl(c)))
            throw new PlaygroundProviderException(new(PlaygroundFailureKind.Authentication, "保存的凭据格式无效，请重新配置。"));
        var uri = new Uri(endpoint.TrimEnd('/') + "/" + relative);
        using var request = new HttpRequestMessage(method, uri);
        if (Kind == PlaygroundProviderKind.Gemini)
            request.Headers.Add("x-goog-api-key", secret);
        else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        if (Kind == PlaygroundProviderKind.Claude)
            request.Headers.Add("anthropic-version", ClaudeVersion);
        bool wantsEvents = ReadBoolean(body?["stream"]);
        bool requiresEvents = Kind == PlaygroundProviderKind.ChatGPT && wantsEvents;
        if (wantsEvents) request.Headers.Accept.Add(new("text/event-stream"));
        if (requiresEvents)
            request.Headers.Add(ClientRequestHeader, Guid.NewGuid().ToString("N"));
        else request.Headers.Accept.Add(new("application/json"));
        if (body is not null)
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new PlaygroundProviderException(new(PlaygroundFailureKind.Timeout, "服务商请求超时；可手动重试。", true));
        }
        catch (HttpRequestException)
        {
            throw new PlaygroundProviderException(new(PlaygroundFailureKind.Network, "无法连接所选服务商，请检查网络与代理。", true));
        }
        finally
        {
            secret = null;
            request.Headers.Authorization = null;
            request.Headers.Remove("x-goog-api-key");
        }
        if (response.RequestMessage?.RequestUri is { } actual
            && (actual.Scheme != uri.Scheme || actual.Host != uri.Host || actual.Port != uri.Port))
        {
            response.Dispose();
            throw new PlaygroundProviderException(new(PlaygroundFailureKind.AccessDenied, "已拒绝服务商请求的跨站重定向。"));
        }
        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!response.IsSuccessStatusCode || (requiresEvents && mediaType is not null && !IsEventStream(response)))
        {
            using (response)
            {
                int status = (int)response.StatusCode;
                int? retry = response.Headers.RetryAfter?.Delta is { } wait
                    ? (int)Math.Clamp(wait.TotalSeconds, 0, 3600)
                    : null;
                var error = !response.IsSuccessStatusCode || IsJsonMediaType(mediaType)
                    ? await ReadHttpError(response, cancellation).ConfigureAwait(false) : default;
                if (Kind == PlaygroundProviderKind.ChatGPT)
                    throw new PlaygroundProviderException(ChatGptHttpFailure(response, mediaType,
                        error, status, retry));
                throw new PlaygroundProviderException(HttpFailure(status, retry, StructuredErrorKind(error.Code ?? "")));
            }
        }
        // No automatic POST retry: the server may already have accepted/billed it.
        return response;
    }

    private static bool IsEventStream(HttpResponseMessage response) =>
        string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream",
            StringComparison.OrdinalIgnoreCase);

    private static bool IsJsonMediaType(string? mediaType) =>
        string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase)
        || mediaType?.EndsWith("+json", StringComparison.OrdinalIgnoreCase) == true;

    private enum HeaderlessBody { Events, Json, Html, Unknown }

    private async IAsyncEnumerable<string> ReadResponseSseAsync(HttpResponseMessage response,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
        using var reader = new StreamReader(stream, ResponseEncoding, false, 4096, leaveOpen: true);
        ReadOnlyMemory<char> prefix = default;

        if (Kind == PlaygroundProviderKind.ChatGPT && response.Content.Headers.ContentType?.MediaType is null)
        {
            // Inspect only enough of the decoded body to identify its framing.
            // Replay those characters before reading further from the same reader.
            var probe = new char[512];
            int length = 0;
            HeaderlessBody? shape = null;
            while (length < probe.Length && shape is null)
            {
                int read = await reader.ReadAsync(probe.AsMemory(length), cancellation).ConfigureAwait(false);
                if (read == 0) break;
                length += read;
                shape = ClassifyHeaderlessBody(probe.AsSpan(0, length));
            }
            prefix = probe.AsMemory(0, length);

            if (shape is not HeaderlessBody.Events)
            {
                var detail = shape == HeaderlessBody.Json
                    ? await ReadHttpError(reader, prefix, cancellation).ConfigureAwait(false) : default;
                string format = detail.Format ?? (shape switch
                {
                    HeaderlessBody.Json => "JSON",
                    HeaderlessBody.Html => "网页",
                    _ => WithoutBom(prefix.Span).Trim().IsEmpty && length < probe.Length ? "空响应" : "未知正文格式"
                });
                throw ChatGptStreamFailure(response, format, detail);
            }
        }

        await foreach (var packet in PlaygroundSse.ReadAsync(reader, prefix, cancellation).ConfigureAwait(false))
            yield return packet;
    }

    private static HeaderlessBody? ClassifyHeaderlessBody(ReadOnlySpan<char> prefix)
    {
        prefix = WithoutBom(prefix).TrimStart();
        if (prefix.IsEmpty) return null;
        if (prefix[0] == ':') return HeaderlessBody.Events;
        if (prefix[0] is '{' or '[') return HeaderlessBody.Json;
        if (prefix[0] == '<') return HeaderlessBody.Html;
        foreach (string field in SseFieldPrefixes)
        {
            if (prefix.StartsWith(field, StringComparison.Ordinal)) return HeaderlessBody.Events;
            if (field.AsSpan().StartsWith(prefix, StringComparison.Ordinal)) return null;
        }
        return HeaderlessBody.Unknown;
    }

    private static ReadOnlySpan<char> WithoutBom(ReadOnlySpan<char> value) =>
        !value.IsEmpty && value[0] == '\ufeff' ? value[1..] : value;

    private static PlaygroundProviderException ChatGptStreamFailure(HttpResponseMessage response, string format,
        ProviderHttpError detail = default) => new(ChatGptHttpFailure(response,
            response.Content.Headers.ContentType?.MediaType, detail with { Format = format },
            (int)response.StatusCode, null));

    private readonly record struct ProviderHttpError(string? Code, string? Parameter, string? Format);

    private static async Task<ProviderHttpError> ReadHttpError(HttpResponseMessage response,
        CancellationToken cancellation)
    {
        // Retain only the envelope shape and explicitly mapped fields in diagnostics.
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellation).ConfigureAwait(false);
            using var reader = new StreamReader(stream, ResponseEncoding, false, 4096, leaveOpen: true);
            return await ReadHttpError(reader, default, cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is InvalidOperationException or IOException or ArgumentException)
        {
            return default;
        }
    }

    private static async Task<ProviderHttpError> ReadHttpError(TextReader reader, ReadOnlyMemory<char> prefix,
        CancellationToken cancellation)
    {
        try
        {
            var buffer = new char[HttpErrorLimit + 1];
            prefix.CopyTo(buffer);
            int length = prefix.Length;
            while (length < buffer.Length)
            {
                int count = await reader.ReadAsync(buffer.AsMemory(length), cancellation).ConfigureAwait(false);
                if (count == 0) break;
                length += count;
            }
            if (length > HttpErrorLimit || ResponseEncoding.GetByteCount(buffer.AsSpan(0, length)) > HttpErrorLimit)
                return default;
            var envelope = JsonNode.Parse(WithoutBom(buffer.AsSpan(0, length)).ToString(),
                documentOptions: new() { MaxDepth = 16 }) as JsonObject;
            if (envelope?["error"] is JsonObject error)
                return new(StructuredErrorCode(error), ReadString(error["param"]), "JSON 错误");
            return envelope?.ContainsKey("detail") == true ? new(null, null, "JSON 接入错误") : default;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or
            IOException or ArgumentException)
        {
            return default;
        }
    }

    private static PlaygroundFailure ChatGptHttpFailure(HttpResponseMessage response, string? mediaType,
        ProviderHttpError error, int status, int? retry)
    {
        string code = error.Code ?? "";
        var planFailure = ChatGptPlanFailure(code, status, retry);
        var detail = StructuredErrorKind(code);
        var failure = planFailure ?? (response.IsSuccessStatusCode && detail is null
            ? new PlaygroundFailure(PlaygroundFailureKind.InvalidResponse, "ChatGPT 额度请求没有返回可读取的回复流。", false, status)
            : ChatGptHttpFallback(status, retry, detail));

        string format = error.Format ?? (IsJsonMediaType(mediaType) ? "JSON" : mediaType?.ToLowerInvariant() switch
        {
            "text/html" or "application/xhtml+xml" => "网页",
            "text/plain" => "纯文本",
            "text/event-stream" => "事件流",
            null => "无内容类型",
            _ => "其他格式"
        });
        List<string> diagnostics = [$"HTTP {status}", format];
        if (planFailure is not null || detail is not null) diagnostics.Add(code);
        string? field = error.Parameter?.Split(['.', '['], 2)[0];
        if (field is "model" or "input" or "tools" or "reasoning" or "service_tier" or "include" or
            "instructions" or "stream" or "store")
            diagnostics.Add($"参数 {field}");
        if (response.Headers.TryGetValues("x-request-id", out var ids)
            && ids.FirstOrDefault() is { Length: > 4 and <= 80 } requestId
            && requestId.StartsWith("req_", StringComparison.Ordinal)
            && requestId.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
            diagnostics.Add($"请求编号 {requestId}");
        else if (response.RequestMessage?.Headers.TryGetValues(ClientRequestHeader, out var clientIds) == true
            && clientIds.FirstOrDefault() is { } clientId && Guid.TryParseExact(clientId, "N", out _))
            diagnostics.Add($"客户端请求编号 {clientId}");
        return failure with { Message = $"{failure.Message}（{string.Join(" · ", diagnostics)}）" };
    }

    private static async Task<JsonNode> ReadJsonAsync(HttpResponseMessage response, CancellationToken cancellation)
    {
        var bytes = await Online.HttpResponseLimits.ReadBodyAsync(response.Content, 2 * 1024 * 1024,
            static () => Invalid("服务商返回内容超过本次安全上限。"), cancellation).ConfigureAwait(false);
        return JsonNode.Parse(bytes, documentOptions: new() { MaxDepth = 48 }) ?? throw Invalid();
    }
}
