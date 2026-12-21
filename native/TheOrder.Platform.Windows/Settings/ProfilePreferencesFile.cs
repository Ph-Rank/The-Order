using System.Text.Json;

namespace TheOrder.Platform.Windows;

// Optional settings borrow the profile lease. This queue owns only one settings file.
internal sealed class ProfilePreferencesFile(NativeConfiguration configuration, string fileName, Type owner,
    string profileRequiredMessage, Func<PersistenceStage, Task>? probe,
    int maximumBytes = ProfilePreferencesFile.MaximumBytes) : IAsyncDisposable
{
    public const int MaximumBytes = 4096;

    private readonly SemaphoreSlim queue = new(1, 1);
    private bool disposed;

    public Task<TRead> LoadAsync<TRead>(TRead fallback, Func<byte[], NativeProfileStore, TRead> decode,
        CancellationToken cancellation) => RunAsync((target, profile) =>
        Task.FromResult(ReadBytes(target, maximumBytes) is { } bytes
            ? decode(bytes, profile)
            : fallback), cancellation);

    public Task SaveAsync<TEnvelope, T>(Func<NativeProfileStore, TEnvelope> encode,
        Func<byte[], NativeProfileStore, PreferenceRead<T>> decode,
        CancellationToken cancellation) => RunAsync(async (target, profile) =>
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(encode(profile));
        if (bytes.Length > maximumBytes) throw new InvalidDataException("设置内容超过文件容量，未保存。");
        if (ReadBytes(target, maximumBytes) is { } previous)
        {
            var (_, warning, readOnly) = decode(previous, profile);
            if (readOnly) throw new InvalidDataException(warning);
            if (warning is null)
                await WindowsAtomicFile.WriteAsync(target + ".bak", previous).ConfigureAwait(false);
        }

        // Once admitted, the atomic write completes even if its caller cancels.
        await WindowsAtomicFile.WriteAsync(target, bytes, probe).ConfigureAwait(false);
        return true;
    }, cancellation);

    internal static byte[]? ReadBytes(string target, int maximumBytes)
    {
        try
        {
            using var file = WindowsFilesystemIdentity.OpenChecked(target);
            if (file.Length > maximumBytes) return new byte[maximumBytes + 1];
            var bytes = new byte[checked((int)file.Length)];
            file.ReadExactly(bytes);
            return bytes;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private async Task<T> RunAsync<T>(Func<string, NativeProfileStore, Task<T>> action, CancellationToken cancellation)
    {
        using var queueLease = await SemaphoreLease.EnterAsync(queue, cancellation).ConfigureAwait(false);
        ObjectDisposedException.ThrowIf(disposed, owner);
        if (configuration.Profile is not { } profile)
            throw new InvalidOperationException(profileRequiredMessage);
        return await NativeProfileAccess.PinnedAsync(configuration,
            root => action(Path.Combine(root, fileName), profile)).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        using var queueLease = await SemaphoreLease.EnterAsync(queue).ConfigureAwait(false);
        disposed = true;
    }
}
