using System.Runtime.CompilerServices;
using System.Text.Json;

namespace TheOrder.Platform.Windows;

// Public bibliographic data is disposable. Confirmed publication mappings are
// user choices in a different directory and never participate in cache eviction.
public sealed class IsolatedBookBibliographyStore(NativeConfiguration configuration,
    Func<PersistenceStage, Task>? persistenceProbe = null) : IMediaMetadataCache<BookCacheValue>,
    IBookPublicationBindings
{
    public const string CacheDirectoryName = "native-book-bibliography-v1";
    public const string BindingsDirectoryName = "native-book-publications-v1";
    public const int MaximumFiles = 128, MaximumFileBytes = 1024 * 1024;
    public const long MaximumBytes = 32L * 1024 * 1024;
    private const string CacheKind = "bibliography", BindingKind = "publication-bindings";
    private static readonly CacheSpace Space = new(MaximumFiles, MaximumBytes);
    private static readonly ConditionalWeakTable<NativeProfileStore, SemaphoreSlim> Gates = new();
    private readonly SemaphoreSlim serial = configuration.Profile is { } store
        ? Gates.GetValue(store, _ => new(1, 1)) : new(1, 1);

    private sealed record BindingDocument(BookIdentity Source, BookPublicationBinding[] Bindings);

    public async Task<BookCacheValue?> ReadAsync(string key, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!BookValidation.CacheKey(key)) return null;
        try
        {
            return await Run(CacheDirectoryName, false, (BookCacheValue?)null,
                (root, profile) => Task.FromResult(ReadCache(Path.Combine(root, MediaCacheEnvelope.FileName(key)),
                    profile, key)), cancellation).ConfigureAwait(false);
        }
        catch (Exception e) when (ProfileMetadataCache.IsReadFailure(e))
        {
            return null;
        }
    }

    public async Task WriteAsync(BookCacheValue value, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!BookValidation.Cache(value)) throw new InvalidDataException("书目缓存格式或编号无效。");
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, ProfileDataEnvelope.Options);
        if (payload.Length > MaximumFileBytes ||
            !BookValidation.Cache(ProfileDataEnvelope.Decode<BookCacheValue>(payload, "书目")))
            throw new IOException("书目缓存超过限制或内容无效。");
        await Run(CacheDirectoryName, true, false, async (root, profile) =>
        {
            var bytes = ProfileDataEnvelope.Encode(profile, CacheKind, value.Key, payload);
            if (bytes.Length > MaximumFileBytes) throw new IOException("书目文件超过大小限制。");
            var target = Path.Combine(root, MediaCacheEnvelope.FileName(value.Key));
            bool stored = await Space.StoreMetadataAsync(target, bytes,
                path => ReadCache(path, profile, value.Key) is not null, path => ReadCache(path, profile) is not null,
                cancellation.ThrowIfCancellationRequested, "书目缓存", persistenceProbe).ConfigureAwait(false);
            if (!stored) throw new IOException("书目缓存空间不足或路径、原文件不可验证，已保留原内容。");
            return true;
        }, cancellation).ConfigureAwait(false);
    }

    public async Task<BookPublicationBinding[]> ReadAsync(BookIdentity source, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!BookValidation.Source(source)) throw new InvalidDataException("书籍来源身份无效。");
        return await Run(BindingsDirectoryName, false, Array.Empty<BookPublicationBinding>(), (root, profile) =>
            Task.FromResult(ReadBindings(root, profile, source, out _)), cancellation).ConfigureAwait(false);
    }

    public Task UpdateAsync(BookIdentity source, Func<BookPublicationBinding[], BookPublicationBinding[]?> update,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!BookValidation.Source(source)) throw new InvalidDataException("书籍来源身份无效。");
        return Run(BindingsDirectoryName, true, false, async (root, profile) =>
        {
            var bindings = update(ReadBindings(root, profile, source, out var file));
            if (bindings is null) return false;
            if (bindings.Length > BookValidation.MaximumBindings)
                throw new InvalidDataException("出版关联数量无效。");
            var document = new BindingDocument(source, [.. bindings]);
            if (!BookValidation.Bindings(source, document.Bindings))
                throw new InvalidDataException("出版关联身份、数量或编号无效。");
            await file.ReplaceAsync(document, cancellation).ConfigureAwait(false);
            return true;
        }, cancellation);
    }

    private static BookCacheValue? ReadCache(string path, NativeProfileStore profile, string? expected = null)
    {
        try
        {
            if (ProfileDataEnvelope.ReadBytes(path, MaximumFileBytes, "书目") is not { } bytes)
                return null;
            var envelope = ProfileDataEnvelope.Read(bytes, profile, CacheKind, expected, "书目");
            if (envelope.Key is not { Length: > 0 and <= 100 } ||
                Path.GetFileName(path) != MediaCacheEnvelope.FileName(envelope.Key))
                return null;
            var value = ProfileDataEnvelope.Decode<BookCacheValue>(envelope.Payload, "书目");
            return BookValidation.Cache(value) && value!.Key == envelope.Key ? value : null;
        }
        catch (Exception e) when (ProfileMetadataCache.IsReadFailure(e))
        {
            return null;
        }
    }

    private BookPublicationBinding[] ReadBindings(string root, NativeProfileStore profile,
        BookIdentity source, out ProfileDataFile<BindingDocument> file)
    {
        var key = "source:" + source.Key;
        file = new(profile, Path.Combine(root, MediaCacheEnvelope.FileName(key)), BindingKind, key,
            MaximumFileBytes, "书目", persistenceProbe);
        if (file.Value is not { } document) return [];
        if (document.Source != source || !BookValidation.Bindings(source, document.Bindings))
            throw new IOException("出版关联内容不可验证，原文件保留。");
        return document.Bindings;
    }

    private Task<T> Run<T>(string directory, bool create, T missing, Func<string, NativeProfileStore,
        Task<T>> action, CancellationToken cancellation) =>
        NativeProfileAccess.RunUserDataAsync(configuration, serial, "缺少书目资料身份，不能保存出版确认。", "书目资料路径或文件不可用，原内容保留。",
            directory, create, missing, action, cancellation);
}
