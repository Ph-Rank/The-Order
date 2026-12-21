using System.Text.Json;

namespace TheOrder.Platform.Windows;

// Disposable derived public catalog/CG choices. Independent from the profile component contract;
// bounded, identity-bound and physically pinned, like the existing thumbnail cache.
public sealed class IsolatedCatalogPresentationCache(NativeConfiguration configuration) : ICatalogPresentationCache
{
    private const int MaximumFiles = 128;
    private static readonly CacheSpace Space = new(MaximumFiles, 32 * 1024 * 1024);
    private readonly SemaphoreSlim serial = new(1);

    private sealed record Envelope(int Version, string Identity, string Hash, byte[] Payload);

    private string Identity(string root) => configuration.Profile is { } store
        ? store.Manifest.ProfileId.ToString("N") + ":" + store.Manifest.StoreId.ToString("N")
        : Sha256Hex.Utf8(root.ToUpperInvariant());

    private static string FileName(string id) => Sha256Hex.Utf8(id) + ".json";

    public Task<HashSet<string>?> FindStoredAsync(IReadOnlyCollection<string> ids, CancellationToken cancellation)
        => Run<HashSet<string>?>((root, _) => Task.FromResult(FindStored(root, ids, cancellation)), cancellation);

    private static HashSet<string>? FindStored(string root, IReadOnlyCollection<string> ids,
        CancellationToken cancellation)
    {
        // File names are hints only. Never open arbitrary listed files or follow a reparse
        // point. A flooded or non-enumerable cache falls back to known-key reads.
        var files = Directory.EnumerateFileSystemEntries(root).Take(MaximumFiles + 1).ToArray();
        if (files.Length > MaximumFiles) return null;
        var found = new HashSet<string>(StringComparer.Ordinal);
        if (files.Length == 0) return found;
        var names = files.Where(path => path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
        {
            cancellation.ThrowIfCancellationRequested();
            if (CatalogPresentationEntry.ValidId(id) && names.Contains(Sha256Hex.Utf8(id)))
                found.Add(id);
        }
        return found;
    }

    public Task<CatalogPresentationEntry?> ReadAsync(string id, CancellationToken cancellation)
        => CatalogPresentationEntry.ValidId(id)
            ? Run((root, identity) => Task.FromResult(Read(Path.Combine(root, FileName(id)), identity, id)),
                cancellation)
            : Task.FromException<CatalogPresentationEntry?>(new InvalidDataException("Invalid public work identifier"));

    private static Envelope? ReadEnvelope(string path)
    {
        using var file = WindowsFilesystemIdentity.OpenChecked(path);
        return file.Length is < 1 or > 1500000 ? null : JsonSerializer.Deserialize<Envelope>(file);
    }

    private static CatalogPresentationEntry? Read(string path, string identity, string? expected = null)
    {
        try
        {
            var data = ReadEnvelope(path);
            if (data is not { Version: 1, Payload.Length: > 0 and <= CatalogPresentationEntry.MaximumEntryBytes } ||
                data.Identity != identity || Sha256Hex.Bytes(data.Payload) != data.Hash)
                return null;
            var entry = JsonSerializer.Deserialize<CatalogPresentationEntry>(data.Payload);
            if (entry?.Current?.Metadata?.Id is not { } id || !entry.ValidFor(id))
                return null;
            if (expected is null ? Path.GetFileName(path) != FileName(id) : id != expected) return null;
            return entry;
        }
        catch (Exception e) when (e is FileNotFoundException or JsonException or InvalidDataException or
            ArgumentException)
        {
            return null;
        }
    }

    private static bool CanReplace(string path, string identity)
    {
        // A damaged derived payload can be regenerated. Never overwrite a different store or version.
        try
        {
            return ReadEnvelope(path) is { Version: 1 } old && old.Identity == identity;
        }
        catch (JsonException)
        {
            return true;
        }
    }

    public Task<bool> WriteAsync(CatalogPresentationEntry entry, CancellationToken cancellation)
    {
        if (!CatalogPresentationEntry.ValidId(entry.Work.Id))
            return Task.FromException<bool>(new InvalidDataException("Invalid public work identifier"));
        return Run((root, identity) =>
        {
            if (!entry.ValidFor(entry.Work.Id)) return Task.FromResult(false);
            var payload = JsonSerializer.SerializeToUtf8Bytes(entry);
            if (payload.Length > CatalogPresentationEntry.MaximumEntryBytes)
                return Task.FromResult(false);
            var bytes = JsonSerializer
                .SerializeToUtf8Bytes(new Envelope(1, identity, Sha256Hex.Bytes(payload), payload));
            return Space.StoreMetadataAsync(Path.Combine(root, FileName(entry.Work.Id)), bytes,
                path => CanReplace(path, identity),
                path => Path.GetExtension(path) == ".json" && Sha256Hex.IsUpper(Path.GetFileNameWithoutExtension(path))
                    && Read(path, identity) is not null,
                cancellation.ThrowIfCancellationRequested, "作品展示缓存");
        }, cancellation);
    }

    private Task<T> Run<T>(Func<string, string, Task<T>> action, CancellationToken cancellation)
    {
        return NativeProfileAccess.RunCacheAsync(configuration,
            "native-catalog-" + CatalogPresentationEntry.CurrentAlgorithm,
            serial, (profile, root) => action(root, Identity(profile)), cancellation);
    }
}
