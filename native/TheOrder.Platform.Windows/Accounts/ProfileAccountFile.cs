using System.Security.Cryptography;
using System.Text.Json;

namespace TheOrder.Platform.Windows;

// One queue per store, including all account partitions. Codecs own the wire
// format, account binding and the meaning of a clear operation.
internal sealed class ProfileAccountFile(NativeConfiguration configuration, int limit,
    Func<Exception> storageError, Func<Exception>? corrupt = null)
{
    private readonly SemaphoreSlim serial = new(1, 1);

    internal static ProfileAccountFile NextMoe(NativeConfiguration configuration, int limit) =>
        new(configuration, limit, static () => new OnlineException(OnlineFailure.CredentialStorage),
            static () => new OnlineException(OnlineFailure.CredentialStorageCorrupt));

    internal Task<T?> ReadAsync<T>(string name, Func<NativeProfileStore, byte[], T?> decode,
        CancellationToken cancellation) where T : class => RunAsync<T?>(name, async (profile, path) =>
    {
        Stream stream;
        try
        {
            stream = WindowsFilesystemIdentity.OpenChecked(path);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        using (stream)
        {
            var length = stream.Length;
            if (length > limit) throw new IOException();
            var bytes = new byte[(int)length];
            await stream.ReadExactlyAsync(bytes, cancellation).ConfigureAwait(false);
            return decode(profile, bytes);
        }
    }, cancellation, corrupt);

    internal Task SaveAsync(string name, Func<NativeProfileStore, byte[]> encode, CancellationToken cancellation) =>
        RunAsync(name, async (profile, path) =>
        {
            var bytes = encode(profile);
            if (bytes.Length > limit) throw storageError();
            profile.ValidateAccess();
            var receipt = await WindowsAtomicFile.WriteAsync(path, bytes,
                cancellation: cancellation).ConfigureAwait(false);
            if (receipt.Warning is not null) throw storageError();
            return true;
        }, cancellation);

    internal async Task<T> RunAsync<T>(string name, Func<NativeProfileStore, string, Task<T>> operation,
        CancellationToken cancellation, Func<Exception>? readError = null)
    {
        if (configuration.Profile is not { } profile || name is "" or "." or ".."
            || Path.GetFileName(name) != name || name.Contains(':'))
            throw storageError();
        try
        {
            return await NativeProfileAccess.RunFileAsync(configuration, serial, root =>
            {
                cancellation.ThrowIfCancellationRequested();
                return operation(profile, Path.Combine(root, name));
            }, cancellation).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DataIsolationException
            or NativeProfileException or CryptographicException or JsonException
            || readError is not null && error is InvalidOperationException)
        {
            throw (readError ?? storageError)();
        }
    }
}
