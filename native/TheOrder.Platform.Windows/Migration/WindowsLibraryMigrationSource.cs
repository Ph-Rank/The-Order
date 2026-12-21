using System.Security.Cryptography;
using TheOrder.Application.Migrations;

namespace TheOrder.Platform.Windows;

public sealed class WindowsLibraryMigrationSource(ILibraryMigrationAdapter adapter) : ILibraryMigrationSource
{
    public Task<ImportDataset> ReadAsync(string selectedFile, CancellationToken cancellation)
        => ReadPinnedAsync(selectedFile, adapter.ReadAsync, cancellation);

    // The desktop checks the same ZIP twice, once per process. Keep both the
    // directory chain and the read-only file open until the consumer returns.
    internal static Task<ImportDataset> ReadPinnedAsync(string selectedFile,
        Func<FileStream, string, CancellationToken, Task<ImportDataset>> consume,
        CancellationToken cancellation, bool testSource = false) => Task.Run(async () =>
    {
        var path = Path.GetFullPath(selectedFile);
        if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            if (!testSource) throw new InvalidDataException("MANAGER_BACKUP_ZIP_REQUIRED");
            if (!Path.GetFileName(path).Equals("data.galgames.json", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("ONLY_EXPLICIT_MANAGER_BACKUPS_SUPPORTED");
        }
        var parent = Path.GetDirectoryName(path) ?? throw new InvalidDataException("SOURCE_DIRECTORY_REQUIRED");
        NativeProfilePaths.Validate(new(NativeProfileKind.Test, parent));
        using var held = WindowsPathPins.DirectoryChain(parent);
        await using var file = WindowsFilesystemIdentity.OpenChecked(path);
        if (file.Length > ImportValidation.MaximumArchiveBytes)
            throw new InvalidDataException("SOURCE_TOO_LARGE");
        if (!testSource)
        {
            var magic = new byte[4];
            if (await file.ReadAtLeastAsync(magic, 4, false, cancellation) != 4 || magic[0] != 'P' || magic[1] != 'K')
                throw new InvalidDataException("MANAGER_BACKUP_ZIP_REQUIRED");
            file.Position = 0;
        }
        var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, cancellation));
        file.Position = 0;
        return await consume(file, digest, cancellation).ConfigureAwait(false);
    }, cancellation);
}
