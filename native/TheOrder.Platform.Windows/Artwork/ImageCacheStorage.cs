using System.Security.Cryptography;

namespace TheOrder.Platform.Windows;

public enum ImageCacheKind { OnlineArtwork, Thumbnails, HeroFrames }

public readonly record struct ImageCacheUsage(long Bytes, long RemovedBytes, int SkippedFiles);

public sealed class ImageCacheStorage(IsolatedArtworkCache artwork, IsolatedThumbnailCache thumbnails,
    IsolatedHeroFrameCache heroFrames)
{
    public Task<ImageCacheUsage> InspectAsync(ImageCacheKind kind) => ManageAsync(kind, false);
    public Task<ImageCacheUsage> ClearAsync(ImageCacheKind kind) => ManageAsync(kind, true);

    private Task<ImageCacheUsage> ManageAsync(ImageCacheKind kind, bool clear) => kind switch
    {
        ImageCacheKind.OnlineArtwork => artwork.ManageDiskAsync(clear),
        ImageCacheKind.Thumbnails => thumbnails.ManageDiskAsync(clear),
        ImageCacheKind.HeroFrames => heroFrames.ManageDiskAsync(clear),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static byte[]? ReadPayload(BinaryReader reader, int size)
    {
        var hash = reader.ReadBytes(32);
        var bytes = reader.ReadBytes(size);
        return bytes.Length == size && CryptographicOperations.FixedTimeEquals(hash, SHA256.HashData(bytes))
            ? bytes
            : null;
    }

    // The two uncompressed image envelopes only differ in their integer prefix.
    // Public originals are durable and never evict existing art. Thumbnails
    // are disposable but may evict only checked paths in their own namespace.
    internal static bool WritePayload(string target, ReadOnlySpan<int> header, byte[] bytes,
        IReadOnlyList<string>? remove, bool durable, CancellationToken cancellation)
    {
        if (remove is null) return false;
        cancellation.ThrowIfCancellationRequested();
        WindowsAtomicFile.CheckExisting(target);
        var temporary = Path.Combine(Path.GetDirectoryName(target)!, Guid.NewGuid().ToString("N") + ".tmp");
        var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (file)
            using (var writer = new BinaryWriter(file))
            {
                foreach (var word in header) writer.Write(word);
                writer.Write(SHA256.HashData(bytes));
                writer.Write(bytes);
                if (durable) file.Flush(true);
            }
            cancellation.ThrowIfCancellationRequested();
            foreach (var path in remove)
            {
                WindowsAtomicFile.CheckExisting(path);
                File.Delete(path);
            }
            File.Move(temporary, target, true);
            return true;
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    // Each store supplies the directory, name format and write lock it uses for normal cache operations.
    internal static Task<ImageCacheUsage> WithDirectoryAsync(NativeConfiguration configuration, string directory,
        Func<string, bool> ownsFile, int maximumEntries, SemaphoreSlim gate, bool clear) =>
        NativeProfileAccess.WithPinnedProfileAsync(configuration, gate, profile =>
        {
            var root = Path.Combine(profile, directory);
            NativeProfilePaths.CheckChain(root);
            using var held = WindowsPathPins.ProfileChild(root, create: false);
            return held is null ? default : InspectDirectory(root, ownsFile, maximumEntries, clear);
        }, default);

    private static ImageCacheUsage InspectDirectory(string root, Func<string, bool> ownsFile,
        int maximumEntries, bool clear)
    {
        var entries = new DirectoryInfo(root)
            .EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false })
            .Take(maximumEntries + 1).ToArray();
        if (entries.Length > maximumEntries)
            throw new IOException("Cache directory exceeds the inspection limit.");

        long bytes = 0, removedBytes = 0;
        int skipped = 0;
        foreach (var entry in entries)
        {
            if (!ownsFile(entry.Name)) continue;
            if (entry is not FileInfo file || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                skipped++;
                continue;
            }

            long length = 0;
            try
            {
                length = file.Length;
                if (!clear)
                {
                    bytes += length;
                    continue;
                }
                // Validate that it is a single, ordinary file under the pinned cache directory.
                using (var checkedFile = WindowsFilesystemIdentity.OpenChecked(file.FullName))
                    length = checkedFile.Length;
                file.Delete();
                removedBytes += length;
            }
            catch (FileNotFoundException) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DataIsolationException)
            {
                bytes += length;
                skipped++;
            }
        }
        return new(bytes, removedBytes, skipped);
    }
}
