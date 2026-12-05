using System.Text;
using System.Text.Json;
using TheOrder.Application;

namespace TheOrder.Infrastructure.Online;

// Owned by one provider. Successive requests in one relation traversal share its retry budget.
internal sealed class BangumiSubjectRequests(HttpClient client, Func<DateTimeOffset>? clock,
    Func<TimeSpan, CancellationToken, Task>? delay, BangumiAccessContext? access, int maximumBytes,
    Func<BangumiRelationsException> timeout, Func<BangumiRelationsException> tooLarge, bool relations)
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    internal BangumiAccessContext Authorization { get; } = access ?? new();
    internal DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.UtcNow;
    private DateTimeOffset nextRequest, rateLimitedUntil;

    internal sealed class Budget(DateTimeOffset deadline, CancellationToken token, BangumiAccessSnapshot access)
    {
        public DateTimeOffset Deadline { get; } = deadline;
        public CancellationToken Token { get; } = token;
        public BangumiAccessSnapshot Access { get; } = access;
        public int Retries;
    }

    internal void CheckDefaultHeaders()
    {
        if (client.DefaultRequestHeaders.Authorization is not null || client.DefaultRequestHeaders.Contains("Cookie"))
            throw Invalid("匿名资料网络配置无效，未发送请求。");
    }

    internal async Task<T> ReadAsync<T>(SemaphoreSlim queue, TimeSpan? operationTimeout, Func<Budget, Task<T>> read,
        CancellationToken cancellation)
    {
        var duration = operationTimeout ?? TimeSpan.FromSeconds(25);
        var access = Authorization.Capture();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation, access.Changed);
        deadline.CancelAfter(duration);
        var budget = new Budget(Now + duration, deadline.Token, access);
        bool entered = false;
        try
        {
            // Queueing, all requests, their body reads and retries share one deadline.
            await queue.WaitAsync(budget.Token).ConfigureAwait(false);
            entered = true;
            CheckDefaultHeaders();
            return await read(budget).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && !access.Changed.IsCancellationRequested) { throw timeout(); }
        catch (HttpRequestException) { throw new BangumiRelationsException(BangumiRelationsFailure.Offline, "无法连接 Bangumi，请检查网络后重试。"); }
        catch (IOException) { throw Invalid("Bangumi 响应未完整读取，请稍后重试。"); }
        finally { if (entered) queue.Release(); }
    }

    internal static JsonDocument Parse(byte[] bytes)
    {
        _ = StrictUtf8.GetCharCount(bytes);
        return JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
    }

    internal async Task<T> GetAsync<T>(string url, Budget budget, Func<byte[], T> read)
    {
        while (true)
        {
            budget.Token.ThrowIfCancellationRequested();
            if (Now >= budget.Deadline) throw timeout();
            if (rateLimitedUntil > Now && rateLimitedUntil >= budget.Deadline)
                throw new BangumiRelationsException(BangumiRelationsFailure.RateLimited, "Bangumi 请求过于频繁，请稍后重试。", rateLimitedUntil - Now);
            var next = nextRequest > rateLimitedUntil ? nextRequest : rateLimitedUntil;
            if (next > Now) await WaitAsync(next - Now, budget.Token).ConfigureAwait(false);
            budget.Token.ThrowIfCancellationRequested();
            if (Now >= budget.Deadline) throw timeout();
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd(BangumiAccountProvider.UserAgent);
            request.Headers.Accept.ParseAdd("application/json");
            budget.Access.Authorize(request);
            nextRequest = Now.AddSeconds(2);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, budget.Token).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status == 200)
            {
                var media = response.Content.Headers.ContentType?.MediaType;
                if (media is null || !media.Equals("application/json", StringComparison.OrdinalIgnoreCase) && !media.EndsWith("+json", StringComparison.OrdinalIgnoreCase))
                    throw Invalid("Bangumi 未返回有效的 JSON 资料，请稍后重试。");
                var bytes = await HttpResponseLimits.ReadBodyAsync(response.Content, maximumBytes, tooLarge, budget.Token).ConfigureAwait(false);
                budget.Token.ThrowIfCancellationRequested();
                try
                {
                    return read(bytes);
                }
                catch (Exception e) when (e is JsonException or DecoderFallbackException)
                { throw Invalid("Bangumi 返回的 JSON 资料损坏，请稍后重试。"); }
            }
            if (relations && response.IsSuccessStatusCode) throw Invalid("Bangumi 返回了无法识别的关联响应，请稍后重试。");
            if (status == 401 && budget.Access.Authorized)
            {
                Authorization.Reject(budget.Access);
                throw new BangumiRelationsException(BangumiRelationsFailure.Unauthorized, "番组计划授权已失效，请在设置中重新授权。");
            }
            if (status is 401 or 403 or 404)
                throw new BangumiRelationsException(BangumiRelationsFailure.Unavailable, budget.Access.Authorized
                    ? "番组计划未返回该条目，请在原站核对编号或访问权限。"
                    : "暂时无法匿名读取。可在设置中授权番组计划后重试，或到原站核对条目。");
            var retryAfter = HttpResponseLimits.ReadRetryAfter(response, Now);
            bool retryable = status == 429 || status is >= 500 and <= 599;
            var failure = status == 429 ? BangumiRelationsFailure.RateLimited : status >= 500 ? BangumiRelationsFailure.Server : BangumiRelationsFailure.InvalidResponse;
            var message = status == 429 ? "Bangumi 请求过于频繁，请稍后重试。"
                : status >= 500 ? "Bangumi 服务暂时不可用，请稍后重试。"
                : relations ? "Bangumi 返回了无法读取的响应（HTTP " + status + "），请稍后重试。" : "Bangumi 返回了无法读取的响应，请稍后重试。";
            var wait = TimeSpan.FromMilliseconds(500 * Math.Pow(2, budget.Retries));
            if (retryAfter > wait) wait = retryAfter.Value;
            if (status == 429) rateLimitedUntil = Now + (retryAfter ?? TimeSpan.FromSeconds(2));
            if (!retryable || budget.Retries >= 2 || wait >= budget.Deadline - Now)
                throw new BangumiRelationsException(failure, message, retryAfter);
            budget.Retries++;
            await WaitAsync(wait, budget.Token).ConfigureAwait(false);
        }
    }
    private Task WaitAsync(TimeSpan duration, CancellationToken cancellation) => (delay ?? Task.Delay)(duration, cancellation);

    private static BangumiRelationsException Invalid(string message) => new(BangumiRelationsFailure.InvalidResponse, message);
}
