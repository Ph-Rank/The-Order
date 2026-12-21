using System.Text.RegularExpressions;

namespace TheOrder.Platform.Windows;

// Derived pixels only. Personal JPEGs live in library.json and are never owned/deleted here.
public sealed partial class IsolatedThumbnailCache(NativeConfiguration configuration) : IThumbnailDiskCache
{
    private const string DirectoryName = "native-thumbnails-v1";
    private const int Magic = 0x314F4854;
    private const int MaximumFiles = 4096;
    private readonly SemaphoreSlim queue = new(1, 1);

    internal Task<ImageCacheUsage> ManageDiskAsync(bool clear) =>
        ImageCacheStorage.WithDirectoryAsync(configuration, DirectoryName,
            name => name.EndsWith(".thumb", StringComparison.Ordinal) && CacheKey().IsMatch(name[..^6]),
            MaximumFiles + 16, queue, clear);

    public Task<RasterPixels?> ReadAsync(string key, CancellationToken cancellation) => Run<RasterPixels?>(root =>
    {
        try
        {
            using var file = WindowsFilesystemIdentity.OpenChecked(Path.Combine(root, key + ".thumb"));
            using var reader = new BinaryReader(file);
            if (file.Length < 44 || file.Length > (long)ArtworkSizing.MaximumEdge * ArtworkSizing.MaximumEdge * 4 + 44
                || reader.ReadInt32() != Magic)
                return null;
            int width = reader.ReadInt32(), height = reader.ReadInt32();
            if (width < 1 || width > ArtworkSizing.MaximumEdge || height < 1 || height > ArtworkSizing.MaximumEdge ||
                file.Length != 44L + (long)width * height * 4)
                return null;
            return ImageCacheStorage.ReadPayload(reader, width * height * 4) is { } pixels
                ? new(width, height, pixels)
                : null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }, key, cancellation);

    public Task WriteAsync(string key, RasterPixels pixels, long maximumBytes, CancellationToken cancellation) =>
        Run(root =>
        {
            string target = Path.Combine(root, key + ".thumb");
            var remove = CacheSpace.PlanImages(target, pixels.Bytes + 44, MaximumFiles, maximumBytes,
                path => CacheKey().IsMatch(Path.GetFileNameWithoutExtension(path)));
            return ImageCacheStorage.WritePayload(target, [Magic, pixels.Width, pixels.Height], pixels.Bgra,
                remove, durable: false, cancellation);
        }, key, cancellation);

    private async Task<T> Run<T>(Func<string, T> action, string key, CancellationToken cancellation)
    {
        if (!CacheKey().IsMatch(key)) throw new InvalidDataException(UiText.Get("缩略图键无效。"));
        return await NativeProfileAccess.RunCacheAsync(configuration, DirectoryName, queue,
            (_, root) => Task.FromResult(action(root)), cancellation).ConfigureAwait(false);
    }

    // Personal banners use a fixed namespace plus the same SHA-256 identity.
    // Admit that exact namespace; paths, arbitrary prefixes and non-hex IDs stay rejected.
    [GeneratedRegex("^(?:local-banner-)?[A-F0-9]{64}-[0-9]{2,4}$", RegexOptions.CultureInvariant)]
    private static partial Regex CacheKey();
}
