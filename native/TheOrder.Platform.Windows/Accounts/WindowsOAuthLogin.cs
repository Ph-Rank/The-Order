using System.Diagnostics;
using System.Net.Sockets;

namespace TheOrder.Platform.Windows;

public interface IOAuthSystemBrowser
{
    Task OpenAsync(Uri authorization, CancellationToken cancellation);
}

public sealed class WindowsOAuthSystemBrowser : IOAuthSystemBrowser
{
    public Task OpenAsync(Uri authorization, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (authorization.Scheme != "https" || authorization.Host != "account.nextmoe.com" || authorization.Port != 443
            || authorization.AbsolutePath != "/api/v1/oauth/authorize" || authorization.UserInfo.Length > 0 ||
            authorization.Fragment.Length > 0)
            throw new OnlineException(OnlineFailure.InvalidRequest);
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
            throw new OnlineException(OnlineFailure.Offline);
        }
    }
}

// Raw bounded loopback HTTP avoids HttpListener URL ACLs/admin rights. Only IPv4 literal loopback.
public sealed class WindowsOAuthLogin(IOAuthSystemBrowser browser, TimeSpan? duration = null) : IOAuthLogin
{
    public async Task<OAuthAuthorizationCode> AuthorizeAsync(string clientId, string[] scopes,
        CancellationToken cancellation)
    {
        if (clientId.Length is < 1 or > 256 || !clientId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            || scopes.Except(NextMoeOAuthIdentity.LoginScopes, StringComparer.Ordinal).Any())
            throw new OnlineException(OnlineFailure.InvalidRequest);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(duration ?? TimeSpan.FromMinutes(5));
        try
        {
            using var callback = new OAuthLoopback("/callback");
            var uri = callback.Authorization("https://account.nextmoe.com/api/v1/oauth/authorize",
                new() { ["client_id"] = clientId, ["scope"] = string.Join(' ', scopes) });
            await browser.OpenAsync(uri, timeout.Token).ConfigureAwait(false);
            await foreach (var reply in callback.ReceiveAsync(8192, 5, timeout.Token).ConfigureAwait(false))
            {
                var values = reply.Fields;
                bool valid = values is not null &&
                    values.Keys.All(x => x is "state" or "code" or "error" or "error_description" or "iss")
                    && (!values.TryGetValue("iss", out var issuer) || issuer == "https://account.nextmoe.com");
                var code = valid && values!.TryGetValue("code", out var receivedCode) ? receivedCode : null;
                bool denied = valid && values!.ContainsKey("error") && code is null;
                valid &= code is { Length: > 0 and <= 4096 } && !code.Any(char.IsControl) &&
                    !values!.ContainsKey("error");
                var message = valid ? "授权已收到，可以关闭此页面。" : denied ? "登录未完成，可以关闭此页面。" : "无效回调，未更改登录状态。";
                await reply.ReplyAsync(message, valid || denied, html: false, timeout.Token).ConfigureAwait(false);
                if (denied) throw new OperationCanceledException("用户未授权 NextMoe 登录。", cancellation);
                if (valid) return new(code!, callback.Verifier, callback.Redirect);
            }
            throw new OnlineException(OnlineFailure.InvalidResponse);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested &&
            timeout.IsCancellationRequested)
        {
            throw new OnlineException(OnlineFailure.Timeout);
        }
        catch (SocketException)
        {
            throw new OnlineException(OnlineFailure.Offline);
        }
    }
}
