using System.Security.Cryptography;
using System.Text;

namespace TheOrder.Platform.Windows;

// Current-user DPAPI, separate from Electron safeStorage and settings.json. No plaintext file or secret-bearing errors.
public sealed class IsolatedCredentialStore(NativeConfiguration configuration) : IApiKeyStore
{
    private readonly SemaphoreSlim queue = new(1, 1);

    public async Task<bool> HasCredentialAsync(CancellationToken cancellation) =>
        await ReadAsync(cancellation).ConfigureAwait(false) is not null;

    public Task<string?> ReadAsync(CancellationToken cancellation) => Run<string?>(root =>
    {
        try
        {
            using Stream input = configuration.Profile is { } profile
                ? new MemoryStream(profile.ReadComponent(ProfileComponents.OnlineKey) ??
                    throw new FileNotFoundException())
                : WindowsFilesystemIdentity.OpenChecked(Path.Combine(root, ProfileComponents.OnlineKey));
            if (input.Length is <= 0 or > 16384)
                throw new OnlineException(OnlineFailure.CredentialStorageCorrupt);
            var encrypted = new byte[(int)input.Length];
            input.ReadExactly(encrypted);
            var plain = WindowsDataProtection.Protect(encrypted, false);
            try
            {
                var secret = new UTF8Encoding(false, true).GetString(plain);
                if (secret.Length is < 1 or > 4096 || secret.Any(c => c < 0x21 || c > 0x7e))
                    throw new OnlineException(OnlineFailure.CredentialStorageCorrupt);
                return Task.FromResult<string?>(secret);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        catch (FileNotFoundException)
        {
            return Task.FromResult<string?>(null);
        }
        catch (Exception e) when (e is CryptographicException or DecoderFallbackException)
        {
            throw new OnlineException(OnlineFailure.CredentialStorageCorrupt);
        }
    }, cancellation);

    public Task SaveAsync(string secret, CancellationToken cancellation)
    {
        var normalized = secret.Trim();
        if (normalized.Length is < 1 or > 4096 || normalized.Any(c => c < 0x21 || c > 0x7e))
            throw new OnlineException(OnlineFailure.InvalidCredential);
        return Run(root =>
        {
            var plain = Encoding.UTF8.GetBytes(normalized);
            var encrypted = WindowsDataProtection.EncryptAndClear(plain);
            return NativeProfileAccess.WriteComponentAsync(configuration, root, ProfileComponents.OnlineKey, encrypted);
        }, cancellation);
    }

    public Task ClearAsync(CancellationToken cancellation) => Run(root =>
    {
        if (configuration.Profile is { } profile)
        {
            profile.WriteComponent(ProfileComponents.OnlineKey, ReadOnlyMemory<byte>.Empty);
            return Task.FromResult(true);
        }
        var target = Path.Combine(root, ProfileComponents.OnlineKey);
        try
        {
            using (WindowsFilesystemIdentity.OpenChecked(target)) { }
            File.Delete(target);
        }
        catch (FileNotFoundException) { }
        return Task.FromResult(true);
    }, cancellation);

    private async Task<T> Run<T>(Func<string, Task<T>> action, CancellationToken cancellation)
    {
        try
        {
            return await NativeProfileAccess.RunFileAsync(configuration, queue, root =>
                   {
                       cancellation.ThrowIfCancellationRequested();
                       return action(root);
                   }, cancellation).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DataIsolationException or
            CryptographicException)
        {
            throw new OnlineException(OnlineFailure.CredentialStorage);
        }
    }
}
