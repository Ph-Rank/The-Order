using System.Collections.Immutable;
using System.Text.Json;

namespace TheOrder.Platform.Windows;

public sealed class WindowsLibrarySourcesStore(NativeConfiguration configuration) : ILibrarySourcesStore
{
    private readonly SemaphoreSlim queue = new(1);

    private sealed record Envelope(int Version, string Identity, ImmutableArray<LibrarySource> Sources);

    private static string Identity(NativeConfiguration configuration, string root) =>
        configuration.Profile is { } p ? p.Manifest.ProfileId + ":" + p.Manifest.StoreId
        : Sha256Hex.Utf8(root.ToUpperInvariant());

    public Task<ImmutableArray<LibrarySource>> LoadAsync(CancellationToken cancellation) =>
        Run((root, id) => Read(root, id)?.Sources ?? [], cancellation);

    private static Envelope? Read(string root, string id)
    {
        try
        {
            using var f = WindowsFilesystemIdentity.OpenChecked(Path.Combine(root, "native-library-sources-v1.json"));
            if (f.Length > 200000) throw new InvalidDataException("库目录配置过大。");
            var value = JsonSerializer.Deserialize<Envelope>(f, ProfileJson.Strict) ??
                throw new InvalidDataException("库目录配置损坏。");
            if (value.Version != 1 || value.Identity != id)
                throw new InvalidDataException("库目录配置版本或资料身份不匹配，原文件保留。");
            LibrarySourcesService.Validate(value.Sources);
            return value;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (JsonException e)
        {
            throw new InvalidDataException("库目录配置损坏，原文件保留。", e);
        }
    }

    public Task SaveAsync(ImmutableArray<LibrarySource> sources, CancellationToken cancellation) =>
        NativeProfileAccess.RunFileAsync(configuration, queue, async root =>
        {
            var id = Identity(configuration, root);
            LibrarySourcesService.Validate(sources);
            _ = Read(root, id);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope(1, id, sources), ProfileJson.Strict);
            if (bytes.Length > 200000) throw new InvalidDataException("库目录配置过大，请减少目录或恢复部分忽略记录。");
            cancellation.ThrowIfCancellationRequested();
            return await WindowsAtomicFile.WriteAsync(Path.Combine(root, "native-library-sources-v1.json"),
                bytes, stage =>
                {
                    if (stage == PersistenceStage.BeforeReplace) _ = Read(root, id);
                    return Task.CompletedTask;
                }).ConfigureAwait(false);
        }, cancellation);

    private Task<T> Run<T>(Func<string, string, T> action, CancellationToken cancellation)
        => NativeProfileAccess.WithPinnedProfileAsync(configuration, queue,
            root => action(root, Identity(configuration, root)), cancellation);
}
