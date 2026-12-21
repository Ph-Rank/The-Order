namespace TheOrder.Platform.Windows;

// Public downloaded artwork, independent from personal photos/library backups.
// No TTL/LRU deletion: browsing must not evict already prepared local-game art.
// A full cache refuses new writes; all reads and enumeration remain bounded.
public sealed class IsolatedArtworkCache(NativeConfiguration configuration) : IRemoteArtworkCache
{
    private const string DirectoryName = "native-artwork-v1";
    private const int Magic = 0x31414F54, MaximumFileBytes = 20 * 1024 * 1024, MaximumFiles = 20000;
    private const long MaximumBytes = 2L * 1024 * 1024 * 1024;
    private readonly SemaphoreSlim serial = new(1);

    internal Task<ImageCacheUsage> ManageDiskAsync(bool clear) =>
        ImageCacheStorage.WithDirectoryAsync(configuration, DirectoryName,
            name => name.EndsWith(".art", StringComparison.Ordinal) && Sha256Hex.IsUpper(name[..^4]),
            MaximumFiles + 16, serial, clear);

    private static byte[]? ReadFile(string path)
    {
        try
        {
            using var file = WindowsFilesystemIdentity.OpenChecked(path);
            if (file.Length is < 40 or > MaximumFileBytes + 40) return null;
            using var reader = new BinaryReader(file);
            if (reader.ReadInt32() != Magic) return null;
            int size = reader.ReadInt32();
            if (size is < 4 or > MaximumFileBytes || file.Length != 40L + size) return null;
            return ImageCacheStorage.ReadPayload(reader, size);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    public Task<byte[]?> ReadAsync(string key, CancellationToken cancellation) =>
        Run<byte[]?>(root => ReadFile(Path.Combine(root, key + ".art")), key, cancellation);

    public Task<bool> WriteAsync(string key, byte[] encoded, CancellationToken cancellation) => Run(root =>
    {
        if (encoded.Length is < 4 or > MaximumFileBytes) return false;
        var target = Path.Combine(root, key + ".art");
        if (ReadFile(target) is { } prior && prior.AsSpan().SequenceEqual(encoded)) return true;
        var remove = CacheSpace.PlanImages(target, encoded.Length + 40, MaximumFiles, MaximumBytes);
        return ImageCacheStorage.WritePayload(target, [Magic, encoded.Length], encoded, remove,
            durable: true, cancellation);
    }, key, cancellation);

    private async Task<T> Run<T>(Func<string, T> action, string key, CancellationToken cancellation)
    {
        if (!Sha256Hex.IsUpper(key)) throw new InvalidDataException("Invalid public artwork key");
        return await NativeProfileAccess.RunCacheAsync(configuration, DirectoryName, serial,
            (_, root) => Task.FromResult(action(root)), cancellation).ConfigureAwait(false);
    }
}
