using System.Diagnostics;
using System.Net.Sockets;
using TheOrder.Application.Playground;

namespace TheOrder.Platform.Windows;

public sealed class WindowsChatGptSystemBrowser : IOAuthSystemBrowser
{
    public Task OpenAsync(Uri authorization, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (authorization.GetLeftPart(UriPartial.Path) != ChatGptSignInPolicy.Authorize ||
            authorization.UserInfo.Length != 0
            || authorization.Fragment.Length != 0)
            throw new ChatGptAuthException(ChatGptAuthFailure.InvalidResponse, "已拒绝非官方 ChatGPT 登录地址。");
        try
        {
            using var process = Process.Start(new ProcessStartInfo(authorization.AbsoluteUri)
            {
                UseShellExecute = true
            });
            return Task.CompletedTask;
        }
        catch
        {
            throw new ChatGptAuthException(ChatGptAuthFailure.Network, "无法打开系统浏览器，请检查默认浏览器后重试。");
        }
    }
}

public sealed class WindowsChatGptSignIn(IOAuthSystemBrowser browser, TimeSpan? duration = null) : IChatGptBrowserSignIn
{
    public async Task<ChatGptAuthorizationCode> AuthorizeAsync(ChatGptSignInRequest request,
        CancellationToken cancellation)
    {
        if (!ChatGptSignInPolicy.ValidHost(request.HostId) || request.ClientId is not null &&
            !ChatGptSignInPolicy.ValidClient(request.ClientId)
            || request.IdTokenHint is not null && !ChatGptSignInPolicy.SafeToken(request.IdTokenHint))
            throw Invalid();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(duration ?? TimeSpan.FromMinutes(5));
        try
        {
            using var callback = new OAuthLoopback("/auth/callback");
            var nonce = OAuthProof.RandomSecret();
            var query = new Dictionary<string, string>
            {
                ["client_id"] = request.ClientId ?? ChatGptSignInPolicy.DynamicClient,
                ["ext_agent_host_id"] = request.HostId,
                ["scope"] = ChatGptSignInPolicy.Scopes,
                ["resource"] = ChatGptSignInPolicy.Resource,
                ["nonce"] = nonce
            };
            if (request.ClientId is null) query["agent_name_hint"] = "The Order";
            if (request.ClientId is not null && request.IdTokenHint is not null)
                query["id_token_hint"] = request.IdTokenHint;
            if (request.ClientId is not null && request.LoginHint is { Length: > 0 and <= 240 })
                query["login_hint"] = request.LoginHint;
            if (request.RequestConsent) query["prompt"] = "consent";
            await browser.OpenAsync(callback.Authorization(ChatGptSignInPolicy.Authorize, query),
                timeout.Token).ConfigureAwait(false);
            await foreach (var reply in callback.ReceiveAsync(16384, 3, timeout.Token).ConfigureAwait(false))
            {
                if (reply.MalformedFields) throw Invalid();
                if (reply.Fields is not { } values) continue;
                string? code = values.GetValueOrDefault("code"), clientId = values.GetValueOrDefault("client_id") ??
                    request.ClientId;
                bool denied = values.ContainsKey("error");
                var html = denied ? "登录未完成。请返回 The Order。" : "ChatGPT 授权已返回。请回到 The Order 完成连接，可以关闭此页面。";
                await reply.ReplyAsync(html, ok: true, html: true, timeout.Token).ConfigureAwait(false);
                if (denied)
                    throw new ChatGptAuthException(ChatGptAuthFailure.AccessDenied, "ChatGPT 登录或额度授权未完成，原连接保持不变。");
                if (!ChatGptSignInPolicy.SafeToken(code) || !ChatGptSignInPolicy.ValidClient(clientId)
                    || request.ClientId is not null && request.ClientId != clientId)
                    throw Invalid();
                return new(code!, clientId!, callback.Verifier, nonce, callback.Redirect.AbsoluteUri);
            }
            throw Invalid();
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new ChatGptAuthException(ChatGptAuthFailure.Cancelled, "ChatGPT 登录已超时，可重新登录。");
        }
        catch (SocketException)
        {
            throw new ChatGptAuthException(ChatGptAuthFailure.Network, "无法建立本机登录回调，请检查网络后重试。");
        }
    }

    private static ChatGptAuthException Invalid() => new(ChatGptAuthFailure.InvalidResponse, "ChatGPT 登录回调无法核实，未保存凭据。");
}
