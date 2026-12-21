namespace TheOrder.Application;

public enum NextMoeAccessMode { Anonymous, Account, ApiKey }

public sealed record NextMoeAccount(string Id, string Name);

public sealed record NextMoeAuthStatus(NextMoeAccessMode Mode, NextMoeAccount? Account, bool NeedsLogin,
    string[] Scopes)
{
    public bool CanReadFolders => NextMoeOAuthIdentity.HasScope(Scopes, "folder:read");
    public bool CanWriteFolders => NextMoeOAuthIdentity.HasScope(Scopes, "folder:write");
}

// A persisted refresh-in-progress flag makes a lost rotation fail closed after a crash.
public sealed record NextMoeAuthRecord(int Schema, NextMoeAccessMode Mode, NextMoeAccount? Account,
    string? RefreshToken, string[] Scopes, bool RefreshInProgress = false)
{
    public override string ToString() => $"NextMoeAuthRecord [{Mode}, protected]";
}

public static class NextMoeAuthValidation
{
    public static void Validate(NextMoeAuthRecord record)
    {
        if (record is null || record.Schema != 1 || !Enum.IsDefined(record.Mode) || record.Scopes is null ||
            record.Scopes.Length > 16
            || record.Scopes.Any(x => string.IsNullOrEmpty(x) || x.Length > 100 || x.Any(char.IsWhiteSpace)) ||
            record.Scopes.Distinct(StringComparer.Ordinal).Count() != record.Scopes.Length
            || record.Mode == NextMoeAccessMode.Account && record.Account is null
            || record.Account is null && record.RefreshToken is not null
            || record.Account is { } account
                && (string.IsNullOrWhiteSpace(account.Id) || account.Id.Length > 256 || account.Id.Any(char.IsControl)
                || account.Name is null || account.Name.Length > 256 || account.Name.Any(char.IsControl))
            || record.RefreshToken is { } refresh
                && (refresh.Length is < 1 or > 16384 || refresh.Any(c => c < 0x21 || c > 0x7e)))
            throw new OnlineException(OnlineFailure.CredentialStorageCorrupt);
    }
}

public interface INextMoeAuthStore
{
    Task<NextMoeAuthRecord?> LoadAsync(CancellationToken cancellation);

    Task SaveAsync(NextMoeAuthRecord record, CancellationToken cancellation);
}

public sealed record OAuthTokens(string AccessToken, string RefreshToken, DateTimeOffset ExpiresAt,
    string[] Scopes, NextMoeAccount Account)
{
    public override string ToString() => "OAuthTokens [protected]";
}

public sealed record OAuthAuthorizationCode(string Code, string Verifier, Uri Redirect)
{
    public override string ToString() => "OAuthAuthorizationCode [protected]";
}

public interface IOAuthLogin
{
    Task<OAuthAuthorizationCode> AuthorizeAsync(string clientId, string[] scopes, CancellationToken cancellation);
}

public interface INextMoeOAuth
{
    Task<OAuthTokens> ExchangeAsync(string clientId, OAuthAuthorizationCode code, CancellationToken cancellation);

    Task<OAuthTokens> RefreshAsync(string clientId, string refreshToken, CancellationToken cancellation);
}

public interface INextMoeSettings
{
    OnlineAuthContext AuthContext { get; }
    NextMoeAuthStatus? CurrentStatus { get; }
    bool CatalogAvailable { get; }
    event EventHandler? Changed;

    Task<NextMoeAuthStatus> StatusAsync(CancellationToken cancellation);

    Task SelectAsync(NextMoeAccessMode mode, CancellationToken cancellation);

    Task SignInAsync(CancellationToken cancellation);

    Task SignOutAsync(CancellationToken cancellation);

    Task RecoverCorruptLoginAsync(CancellationToken cancellation);

    Task<bool> HasCredentialAsync(CancellationToken cancellation);

    Task SaveAsync(string secret, CancellationToken cancellation);

    Task ClearAsync(CancellationToken cancellation);
}

public interface INextMoeAccess : ICredentialProvider
{
    OnlineAuthContext AuthContext { get; }

    Task<NextMoeAuthStatus> StatusAsync(CancellationToken cancellation);

    Task<string> UserTokenAsync(string? scope, CancellationToken cancellation);

    Task<bool> RefreshRejectedAsync(string rejectedAccess, CancellationToken cancellation);
}

public static class NextMoeOAuthIdentity
{
    // Public application number verified against the official authorization endpoint, not a secret.
    public const string ClientId = "2df77ee1e0167493048a94b677c73e10";
    public static readonly string[] CatalogScopes = ["openid", "profile", "catalog:read"];
    public static readonly string[] LoginScopes = [.. CatalogScopes, "folder:read", "folder:write"];

    internal static bool HasScope(string[] granted, string scope) => granted.Contains(scope, StringComparer.Ordinal)
        || scope == "folder:read" && granted.Contains("folder:write", StringComparer.Ordinal);
}

// Identity transitions use the existing request admission fence. Refresh keeps the same identity.
// Legacy key storage remains intact when selecting anonymous/account access.
public sealed class NextMoeAuthentication(IApiKeyStore keys, INextMoeAuthStore store,
    INextMoeOAuth oauth, IOAuthLogin login, string clientId = NextMoeOAuthIdentity.ClientId,
    TimeProvider? clock = null, bool catalogOnlyLogin = false)
    : INextMoeSettings, INextMoeAccess
{
    public OnlineAuthContext AuthContext { get; } = new();
    private volatile NextMoeAuthRecord? current;
    private OAuthTokens? access;

    private static bool NeedsLogin(NextMoeAuthRecord record) =>
        record.Mode == NextMoeAccessMode.Account
            && (record.RefreshInProgress || string.IsNullOrEmpty(record.RefreshToken));

    // Display-only committed identity; never reads or exposes tokens, and never refreshes a session.
    public NextMoeAuthStatus? CurrentStatus => current is { } record
        ? new(record.Mode, record.Account, NeedsLogin(record), [.. record.Scopes]) : null;

    public bool CatalogAvailable => current is { } record && !NeedsLogin(record);
    public event EventHandler? Changed;
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();

    private async Task Initialize(CancellationToken cancellation)
    {
        if (current is not null) return;
        var loaded = await store.LoadAsync(cancellation).ConfigureAwait(false);
        if (loaded is null)
        {
            // Only the old protected-key adapter decides whether a valid legacy key exists.
            var mode = await keys.HasCredentialAsync(cancellation).ConfigureAwait(false)
                ? NextMoeAccessMode.ApiKey
                : NextMoeAccessMode.Anonymous;
            await Commit(new(1, mode, null, null, []), cancellation).ConfigureAwait(false);
        }
        else
        {
            NextMoeAuthValidation.Validate(loaded);
            current = loaded;
        }
    }

    private async Task Commit(NextMoeAuthRecord next, CancellationToken cancellation)
    {
        await store.SaveAsync(next, cancellation).ConfigureAwait(false);
        current = next;
    }

    public Task RecoverCorruptLoginAsync(CancellationToken cancellation) => Transition(async token =>
    {
        try
        {
            await Initialize(token).ConfigureAwait(false);
        }
        catch (OnlineException e) when (e.Failure == OnlineFailure.CredentialStorageCorrupt)
        {
            await ForgetAccount(token).ConfigureAwait(false);
            return;
        }
        throw new OnlineException(OnlineFailure.InvalidRequest);
    }, cancellation, initialize: false);

    public async Task<NextMoeAuthStatus> StatusAsync(CancellationToken cancellation)
    {
        using var serialLease = await AuthContext.EnterAsync(cancellation).ConfigureAwait(false);
        await Initialize(cancellation).ConfigureAwait(false);
        return CurrentStatus!;
    }

    public async Task<string?> ReadAsync(CancellationToken cancellation)
    {
        using var serialLease = await AuthContext.EnterAsync(cancellation).ConfigureAwait(false);
        await Initialize(cancellation).ConfigureAwait(false);
        return current!.Mode switch
        {
            NextMoeAccessMode.Anonymous => null,
            NextMoeAccessMode.ApiKey => await keys.ReadAsync(cancellation).ConfigureAwait(false) ??
                throw new OnlineException(OnlineFailure.NoCredential),
            _ => (await GetAccountToken(cancellation).ConfigureAwait(false)).AccessToken
        };
    }

    public async Task<string> UserTokenAsync(string? scope, CancellationToken cancellation)
    {
        using var serialLease = await AuthContext.EnterAsync(cancellation).ConfigureAwait(false);
        await Initialize(cancellation).ConfigureAwait(false);
        if (current!.Mode != NextMoeAccessMode.Account)
            throw new OnlineException(OnlineFailure.UserIdentityRequired);
        var token = await GetAccountToken(cancellation).ConfigureAwait(false);
        if (scope is not null && !NextMoeOAuthIdentity.HasScope(token.Scopes, scope))
            throw new OnlineException(OnlineFailure.ScopeRequired);
        return token.AccessToken;
    }

    private async Task<OAuthTokens> GetAccountToken(CancellationToken cancellation)
    {
        var record = current!;
        if (record.RefreshInProgress || string.IsNullOrEmpty(record.RefreshToken))
            throw new OnlineException(OnlineFailure.LoginRequired);
        if (access is { } valid && valid.ExpiresAt > Now.AddSeconds(45)) return valid;

        // Mark the disk first. While the serial lock is held the UI still sees
        // the last committed identity. Only a failed rotation needs a new login.
        var pending = record with { RefreshInProgress = true };
        await store.SaveAsync(pending, cancellation).ConfigureAwait(false);
        try
        {
            var next = await oauth.RefreshAsync(clientId, record.RefreshToken, cancellation).ConfigureAwait(false);
            if (next.Account.Id != record.Account!.Id)
                throw new OnlineException(OnlineFailure.LoginRequired);
            await CommitAccount(next).ConfigureAwait(false);
        }
        catch
        {
            current = pending;
            access = null;
            Changed?.Invoke(this, EventArgs.Empty);
            throw;
        }
        cancellation.ThrowIfCancellationRequested();
        return access!;
    }

    // A server rotation already happened. Finish the bounded local atomic save even if the caller canceled.
    private async Task CommitAccount(OAuthTokens next)
    {
        await Commit(new(1, NextMoeAccessMode.Account, next.Account, next.RefreshToken, next.Scopes),
            CancellationToken.None).ConfigureAwait(false);
        access = next;
    }

    public async Task<bool> RefreshRejectedAsync(string rejectedAccess, CancellationToken cancellation)
    {
        using var serialLease = await AuthContext.EnterAsync(cancellation).ConfigureAwait(false);
        await Initialize(cancellation).ConfigureAwait(false);
        if (current!.Mode != NextMoeAccessMode.Account) return false;
        if (access?.AccessToken == rejectedAccess) access = null;
        await GetAccountToken(cancellation).ConfigureAwait(false);
        return true;
    }

    private async Task Transition(Func<CancellationToken, Task> change, CancellationToken cancellation,
        bool initialize = true)
    {
        try
        {
            await AuthContext.ChangeAsync(async token =>
            {
                if (initialize) await Initialize(token).ConfigureAwait(false);
                await change(token).ConfigureAwait(false);
            }, cancellation).ConfigureAwait(false);
        }
        finally
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public Task SelectAsync(NextMoeAccessMode mode, CancellationToken cancellation) => Transition(async token =>
    {
        if (!Enum.IsDefined(mode)) throw new OnlineException(OnlineFailure.InvalidRequest);
        if (mode == NextMoeAccessMode.ApiKey && !await keys.HasCredentialAsync(token).ConfigureAwait(false))
            throw new OnlineException(OnlineFailure.NoCredential);
        if (mode == NextMoeAccessMode.Account && current!.Account is null)
            throw new OnlineException(OnlineFailure.LoginRequired);
        await Commit(current! with { Mode = mode }, token).ConfigureAwait(false);
    }, cancellation);

    public Task SignInAsync(CancellationToken cancellation) => Transition(async token =>
    {
        var scopes = catalogOnlyLogin ? NextMoeOAuthIdentity.CatalogScopes : NextMoeOAuthIdentity.LoginScopes;
        var code = await login.AuthorizeAsync(clientId, scopes, token).ConfigureAwait(false);
        var next = await oauth.ExchangeAsync(clientId, code, token).ConfigureAwait(false);
        if (scopes.Any(scope => !NextMoeOAuthIdentity.HasScope(next.Scopes, scope)))
            throw new OnlineException(OnlineFailure.ScopeRequired);
        await CommitAccount(next).ConfigureAwait(false);
    }, cancellation);

    public Task SignOutAsync(CancellationToken cancellation) => Transition(ForgetAccount, cancellation);

    private async Task ForgetAccount(CancellationToken cancellation)
    {
        await Commit(new(1, NextMoeAccessMode.Anonymous, null, null, []), cancellation).ConfigureAwait(false);
        access = null;
    }

    public async Task<bool> HasCredentialAsync(CancellationToken cancellation)
    {
        // Historical UI uses this as key-presence, never as anonymous catalog availability.
        using var serialLease = await AuthContext.EnterAsync(cancellation).ConfigureAwait(false);
        await Initialize(cancellation).ConfigureAwait(false);
        return await keys.HasCredentialAsync(cancellation).ConfigureAwait(false);
    }

    public Task SaveAsync(string secret, CancellationToken cancellation) => Transition(async token =>
    {
        await keys.SaveAsync(secret, token).ConfigureAwait(false);
        await Commit(current! with { Mode = NextMoeAccessMode.ApiKey }, CancellationToken.None).ConfigureAwait(false);
    }, cancellation);

    public Task ClearAsync(CancellationToken cancellation) => Transition(async token =>
    {
        await keys.ClearAsync(token).ConfigureAwait(false);
        var next = current! with
        {
            Mode = current.Mode == NextMoeAccessMode.ApiKey ? NextMoeAccessMode.Anonymous : current.Mode
        };
        await Commit(next, CancellationToken.None).ConfigureAwait(false);
    }, cancellation);
}
