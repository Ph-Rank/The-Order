using System.Text.Json;

namespace TheOrder.Platform.Windows;

public sealed class WindowsVndbCredentialStore(NativeConfiguration configuration) : IVndbCredentialStore
{
    public const string FileName = "native-vndb-key.dpapi";
    private const int MaximumBytes = 8192;

    private sealed record Envelope(int Schema, Guid ProfileId, Guid StoreId, VndbCredential? Credential);

    private readonly SiteCredentialFile<VndbCredential> file = new(configuration, FileName, MaximumBytes, Decode,
        (profile, value) => JsonSerializer.SerializeToUtf8Bytes(
            new Envelope(1, profile.Manifest.ProfileId, profile.Manifest.StoreId, value), ProfileJson.Strict), Error);

    public Task<VndbCredential?> ReadAsync(CancellationToken cancellation) => file.ReadAsync(cancellation);

    public Task SaveAsync(VndbCredential? credential, CancellationToken cancellation) =>
        file.SaveAsync(credential, cancellation);

    private static VndbCredential? Decode(NativeProfileStore profile, byte[] plain)
    {
        var envelope = JsonSerializer.Deserialize<Envelope>(plain, ProfileJson.Strict);
        if (envelope is not { Schema: 1 } || envelope.ProfileId != profile.Manifest.ProfileId
            || envelope.StoreId != profile.Manifest.StoreId)
            throw Error();
        if (envelope.Credential is not { } credential) return null;
        try
        {
            if (VndbAuthorization.ValidAccount(credential.Account) &&
                VndbAuthorization.NormalizeToken(credential.Token) == credential.Token)
                return credential;
        }
        catch (CollectionSyncException)
        {
            throw Error();
        }
        throw Error();
    }

    private static CollectionSyncException Error() => new(CollectionSyncFailure.Storage);
}
