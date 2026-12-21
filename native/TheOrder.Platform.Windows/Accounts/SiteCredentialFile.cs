using System.Security.Cryptography;

namespace TheOrder.Platform.Windows;

// Bangumi and VNDB are both profile-bound. A clear is an encrypted tombstone,
// never a delete or a restore from backup. Even clearing must preserve a foreign,
// corrupt or newer version found between validation and replacement.
internal sealed class SiteCredentialFile<T>(NativeConfiguration configuration, string name, int limit,
    Func<NativeProfileStore, byte[], T?> decode, Func<NativeProfileStore, T?, byte[]> encode,
    Func<Exception> storageError, Func<PersistenceStage, Task>? probe = null) where T : class
{
    private readonly ProfileAccountFile file = new(configuration, limit, storageError);

    public Task<T?> ReadAsync(CancellationToken cancellation) => file.ReadAsync(name, Decode, cancellation);

    public Task SaveAsync(T? credential, CancellationToken cancellation) => file.RunAsync(name, async (profile, path) =>
    {
        var original = ProfileDataEnvelope.ReadBytes(path, limit, "凭据");
        if (original is not null) _ = Decode(profile, original);
        var encrypted = WindowsDataProtection.EncryptAndClear(encode(profile, credential));
        if (encrypted.Length > limit) throw storageError();
        await WindowsAtomicFile.WriteVerifiedAsync(path, encrypted, probe, () =>
        {
            cancellation.ThrowIfCancellationRequested();
            profile.ValidateAccess();
        }, () => ProfileDataEnvelope.RequireUnchanged(path, original, limit, "凭据")).ConfigureAwait(false);
        return true;
    }, cancellation);

    private T? Decode(NativeProfileStore profile, byte[] encrypted)
    {
        if (encrypted.Length == 0) throw storageError();
        var plain = WindowsDataProtection.Protect(encrypted, false);
        try
        {
            return decode(profile, plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }
}
