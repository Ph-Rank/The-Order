using System.Text.Json;

namespace TheOrder.Platform.Windows;

// A separate optional DPAPI companion, bound to this profile/store. No schema change
// to library.json, no secret in UI preferences, and no cross-provider credential reuse.
public sealed class WindowsBangumiCredentialStore(NativeConfiguration configuration,
    Func<PersistenceStage, Task>? persistenceProbe = null) : IBangumiCredentialStore
{
    public const string FileName = "native-bangumi-key.dpapi";
    private readonly SiteCredentialFile<BangumiCredential> file = new(configuration, FileName, 32768,
        Decode, Encode, Error, persistenceProbe);

    private sealed record Envelope(int Version, Guid ProfileId, Guid StoreId, string? Token);

    private sealed record OAuthEnvelope(int Version, Guid ProfileId, Guid StoreId, string? Token, string? RefreshToken,
        DateTimeOffset? Expires, string? Service, string? AccountId);

    public async Task<string?> ReadAsync(CancellationToken cancellation)
        => (await ReadCredentialAsync(cancellation).ConfigureAwait(false))?.WithSecrets((token, _) => token);

    public Task<BangumiCredential?> ReadCredentialAsync(CancellationToken cancellation) => file.ReadAsync(cancellation);

    public Task SaveAsync(string token, CancellationToken cancellation) =>
        file.SaveAsync(BangumiCredential.Manual(token), cancellation);

    public Task SaveCredentialAsync(BangumiCredential value, CancellationToken cancellation) =>
        file.SaveAsync(value, cancellation);

    public Task ClearAsync(CancellationToken cancellation) => file.SaveAsync(null, cancellation);

    private static byte[] Encode(NativeProfileStore profile, BangumiCredential? credential)
    {
        // Manual tokens and cleared values retain the older compatible format.
        return credential?.IsOAuth == true
            ? credential.WithSecrets((token, refresh) => JsonSerializer.SerializeToUtf8Bytes(new OAuthEnvelope(2,
                profile.Manifest.ProfileId, profile.Manifest.StoreId, token, refresh, credential.Expires,
                credential.Service?.AbsoluteUri, credential.AccountId), ProfileJson.Strict))
            : JsonSerializer.SerializeToUtf8Bytes(new Envelope(1, profile.Manifest.ProfileId, profile.Manifest.StoreId,
                credential?.WithSecrets((token, _) => token)), ProfileJson.Strict);
    }

    private static BangumiCredential? Decode(NativeProfileStore profile, byte[] plain)
    {
        using var document = JsonDocument.Parse(plain);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("Version", out var version)
            || version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var number))
            throw Error();
        if (number == 1)
        {
            var old = document.RootElement.Deserialize<Envelope>(ProfileJson.Strict);
            if (old is null || old.ProfileId != profile.Manifest.ProfileId || old.StoreId != profile.Manifest.StoreId)
                throw Error();
            return old.Token is null ? null : BangumiCredential.Manual(old.Token);
        }
        if (number != 2) throw Error();
        var value = document.RootElement.Deserialize<OAuthEnvelope>(ProfileJson.Strict);
        if (value is null || value.ProfileId != profile.Manifest.ProfileId || value.StoreId != profile.Manifest.StoreId)
            throw Error();
        if (value.RefreshToken is null)
        {
            if (value.Expires is not null || value.Service is not null || value.AccountId is not null)
                throw Error();
            return value.Token is null ? null : BangumiCredential.Manual(value.Token);
        }
        if (value.Token is null || value.Expires is null || value.AccountId is null
            || !Uri.TryCreate(value.Service, UriKind.Absolute, out var service))
            throw Error();
        return BangumiCredential.OAuth(value.Token, value.RefreshToken, value.Expires.Value, service, value.AccountId);
    }

    private static BangumiAuthorizationException Error() => new(BangumiAuthorizationFailure.Storage);
}
