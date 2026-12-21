using System.Diagnostics;
using System.Net.Http.Headers;
using TheOrder.Domain;

namespace TheOrder.Infrastructure.Online;

public sealed record NetworkEvent(string Method, string Host, int? Status, long ElapsedMs, int RetryCount,
    Guid RequestId);

// Carry the size already measured by the bounded reader. Re-encoding the
// entire JSON document just to charge a cache entry can allocate many MiB.
public readonly struct CatalogResponse(JsonDocument document, int bytes) : IDisposable
{
    public JsonElement RootElement => document.RootElement;
    public int Bytes { get; } = bytes;

    public void Dispose() => document.Dispose();
}

public sealed class CatalogTransport(HttpClient client, ICredentialProvider credentials, Uri endpoint,
    Action<NetworkEvent>? log = null,
    TimeSpan? timeout = null, Func<TimeSpan, CancellationToken, Task>? delay = null,
    NextMoeRateCoordinator? rate = null)
{
    public const int MaximumBytes = 8 * 1024 * 1024;
    private readonly OnlineAuthContext auth = (credentials as INextMoeAccess)?.AuthContext ?? new();

    internal Action<OnlineAcceptanceStage>? AcceptanceProbe { get; set; }
    internal Func<TimeSpan>? OperationElapsed { get; set; }

    // Cache reads use the same auth lock as admission/rollback, so provisional entries cannot escape.
    internal T ReadCurrent<T>(RequestBudget budget, Func<T> read) => auth.Accept(budget.Auth, () =>
    {
        budget.Check();
        return read();
    });

    public async Task<T> Operation<T>(Func<RequestBudget, Task<T>> action, CancellationToken cancellation)
    {
        using var budget = new RequestBudget(timeout ?? TimeSpan.FromSeconds(45), cancellation)
        {
            Probe = AcceptanceProbe,
            Elapsed = OperationElapsed
        };
        try
        {
            budget.Attach(await auth.CaptureAsync(budget.Token).ConfigureAwait(false));
            var value = await action(budget).ConfigureAwait(false);
            return auth.Accept(budget.Auth, () => budget.Complete(value));
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested && (!budget.HasAuth ||
            !budget.Auth.Changed.IsCancellationRequested && budget.Auth.Generation == auth.Generation))
        {
            throw new OnlineException(OnlineFailure.Timeout);
        }
    }

    public async Task<CatalogResponse> GetAsync(string path, IReadOnlyDictionary<string, string> query,
        RequestBudget budget, (string Object, string Id)? detail = null)
    {
        // The public news list is anonymous, even when the catalog uses a saved key or account.
        var news = path == "news";
        if ((!news && !path.StartsWith("catalog/", StringComparison.Ordinal)) ||
            path.Contains("..", StringComparison.Ordinal)
            || path.Contains('\\') || path.Contains('?') || path.Contains('#') || path.Contains(':'))
            throw new OnlineException(OnlineFailure.InvalidRequest);
        var access = news ? null : credentials as INextMoeAccess;
        var secret = news ? null : await credentials.ReadAsync(budget.Token).ConfigureAwait(false);
        if (!news && string.IsNullOrEmpty(secret) && access is null)
            throw new OnlineException(OnlineFailure.NoCredential);
        if (secret is not null && (secret.Length > (access is null ? 4096 : 16384) ||
            secret.Any(c => c < 0x21 || c > 0x7e)))
            throw new OnlineException(OnlineFailure.InvalidCredential);
        var mode = news
            ? NextMoeAccessMode.Anonymous
            : access is null
                ? NextMoeAccessMode.ApiKey
                : (await access.StatusAsync(budget.Token).ConfigureAwait(false)).Mode;
        bool refreshed = false;
        var uri = new Uri(endpoint, path + "?" + string.Join("&",
            query.Select(k => Uri.EscapeDataString(k.Key) + "=" + Uri.EscapeDataString(k.Value))));
        while (true)
        {
            budget.Check();
            if (rate is not null)
                await rate.WaitAsync(budget.Auth.Generation, mode, budget.Token).ConfigureAwait(false);
            budget.Check();
            using var response = await SendAsync(uri, secret, budget).ConfigureAwait(false);
            int status = (int)response.StatusCode;
            if (status is >= 300 and < 400) throw new OnlineException(OnlineFailure.RedirectBlocked);
            if (response.IsSuccessStatusCode)
                return await ReadAsync(response, budget, detail).ConfigureAwait(false);

            // Some proxies return HTML on failure. Only a JSON error can carry an identity change.
            var type = response.Content.Headers.ContentType?.MediaType ?? "";
            using CatalogResponse? error = type.Equals("application/json", StringComparison.OrdinalIgnoreCase)
                || type.EndsWith("+json", StringComparison.OrdinalIgnoreCase)
                ? await ReadAsync(response, budget, null).ConfigureAwait(false)
                : null;
            var root = error?.RootElement ?? default;
            var code = CatalogJson.Text(root, "code");
            rate?.Observe(budget.Auth.Generation, response.Headers, code);
            if (status == 401 && !refreshed && access is not null && mode == NextMoeAccessMode.Account &&
                secret is not null)
            {
                refreshed = true;
                if (await access.RefreshRejectedAsync(secret, budget.Token).ConfigureAwait(false))
                {
                    secret = await access.ReadAsync(budget.Token).ConfigureAwait(false);
                    continue;
                }
            }
            var wait = RetryOrThrow(response, budget, root, code, detail);
            await (delay ?? Task.Delay)(wait, budget.Token).ConfigureAwait(false);
        }
    }

    private async Task<HttpResponseMessage> SendAsync(Uri uri, string? secret, RequestBudget budget)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (secret is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        request.Headers.UserAgent.ParseAdd(OnlineClients.UserAgent);
        request.Headers.Accept.Add(new("application/json"));
        var elapsed = Stopwatch.StartNew();
        var requestId = Guid.NewGuid();
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
                budget.Token).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            Emit(null);
            throw new OnlineException(OnlineFailure.Offline);
        }
        Emit((int)response.StatusCode);
        return response;

        void Emit(int? status)
        {
            try
            {
                log?.Invoke(new("GET", endpoint.Host, status, elapsed.ElapsedMilliseconds,
                    budget.Retries, requestId));
            }
            catch { /* Telemetry must never change a request result. */ }
        }
    }

    private async Task<CatalogResponse> ReadAsync(HttpResponseMessage response, RequestBudget budget,
        (string Object, string Id)? detail)
    {
        var bytes = await HttpResponseLimits.ReadBoundedAsync(response.Content, MaximumBytes, budget.Token).ConfigureAwait(false);
        budget.Checkpoint(OnlineAcceptanceStage.BodyComplete);
        JsonDocument body;
        try
        {
            body = HttpResponseLimits.ParseStrictJson(bytes);
        }
        catch (Exception e) when (e is JsonException or System.Text.DecoderFallbackException)
        {
            throw new OnlineException(OnlineFailure.InvalidResponse);
        }
        try
        {
            budget.Checkpoint(OnlineAcceptanceStage.Parsed);
            if (response.IsSuccessStatusCode)
            {
                rate?.Observe(budget.Auth.Generation, response.Headers, null);
                if (detail is { } requested
                    && (CatalogJson.Text(body.RootElement, "object") != requested.Object
                    || CatalogJson.Text(body.RootElement, "id") != requested.Id))
                    throw new OnlineException(OnlineFailure.InvalidResponse);
            }
            return new CatalogResponse(body, bytes.Length);
        }
        catch
        {
            body.Dispose();
            throw;
        }
    }

    private static TimeSpan RetryOrThrow(HttpResponseMessage response, RequestBudget budget, JsonElement root,
        string code, (string Object, string Id)? detail)
    {
        int status = (int)response.StatusCode;
        if (status == 404 && code == "ENTITY_MERGED")
        {
            var id = CatalogJson.Text(root, "current_id");
            if (detail is not { } expected || CatalogJson.Text(root, "object") != expected.Object ||
                !CatalogIds.IsNextMoe(id))
                throw new OnlineException(OnlineFailure.InvalidResponse);
            throw new MergedWorkException(id);
        }
        var failure = status switch
        {
            400 => OnlineFailure.InvalidRequest,
            401 => code == "INVALID_API_KEY" ? OnlineFailure.InvalidCredential : OnlineFailure.Unauthorized,
            403 => OnlineFailure.Forbidden,
            404 => OnlineFailure.NotFound,
            408 => OnlineFailure.Timeout,
            429 => code == "QUOTA_EXCEEDED" ? OnlineFailure.QuotaExceeded : OnlineFailure.RateLimited,
            >= 500 => OnlineFailure.Server,
            _ => OnlineFailure.InvalidResponse
        };
        var retryAfter = HttpResponseLimits.ReadRetryAfter(response.Headers, DateTimeOffset.UtcNow);
        var wait = TimeSpan.FromMilliseconds(500 * Math.Pow(2, budget.Retries));
        if (retryAfter > wait) wait = retryAfter.Value;
        bool retry = status is 502 or 503 or 504 || status == 429 && code == "RATE_LIMITED";
        if (!retry || budget.Retries >= 2 || wait >= budget.Remaining)
            throw new OnlineException(failure, retryAfter);
        budget.Retries++;
        return wait;
    }
}

internal sealed class MergedWorkException(string canonicalId) : Exception("ENTITY_MERGED")
{
    internal string CanonicalId { get; } = canonicalId;
}
