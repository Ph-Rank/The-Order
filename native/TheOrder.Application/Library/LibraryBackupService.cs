namespace TheOrder.Application;

public sealed class LibraryBackupService(OfflineLibraryClient library, ILibraryBackupStore store,
    TimeProvider? timeProvider = null)
{
    internal const string DigestStamp = "2000-01-01T00:00:00.000Z";
    public static readonly TimeSpan AutomaticInterval = TimeSpan.FromHours(1);

    public static string ContentDigest(ILibraryCodec codec, ReadOnlyMemory<byte> bytes)
        => ContentDigest(codec, codec.DecodeContents(bytes));

    internal static string ContentDigest(ILibraryCodec codec, LibraryContents contents)
        => Sha256Hex.Bytes(codec.EncodeContents(contents, DigestStamp));

    public Task<LibraryBackupState> ReadStateAsync(CancellationToken cancellation) =>
        store.ReadStateAsync(cancellation);

    public Task SaveSettingsAsync(bool automatic, CancellationToken cancellation) =>
        store.SaveSettingsAsync(new(automatic), cancellation);

    public async Task<string?> ExportAsync(string path, CancellationToken cancellation)
    {
        var snapshot = await library.ExportBackupAsync(cancellation).ConfigureAwait(false);
        return await store.WriteExternalAsync(path, snapshot.Document, cancellation).ConfigureAwait(false);
    }

    public async Task<LibraryRestorePreview> PreviewAsync(string pathOrId, bool savedSnapshot,
        LibraryRestoreMode mode, CancellationToken cancellation)
    {
        var bytes = savedSnapshot ? await store.ReadSnapshotAsync(pathOrId, cancellation).ConfigureAwait(false)
            : await store.ReadExternalAsync(pathOrId, cancellation).ConfigureAwait(false);
        return await library.Required().PreviewRestoreAsync(bytes, mode, cancellation).ConfigureAwait(false);
    }

    public Task<ClientResult> RestoreAsync(LibraryRestorePreview preview, CancellationToken cancellation)
        => library.CommitAsync(writer => writer.RestoreAsync(preview, VerifiedCheckpoint(store, "恢复前"), cancellation));

    internal static SaveLibraryCheckpoint VerifiedCheckpoint(ILibraryBackupStore store, string reason)
        => async (bytes, count, token) =>
        {
            var saved = await store.SaveSnapshotAsync(bytes, count, reason, token).ConfigureAwait(false);
            // A valid snapshot for another generation is not a usable rollback either.
            var restored = await store.ReadSnapshotAsync(saved.Record.Id, token).ConfigureAwait(false);
            if (!bytes.Span.SequenceEqual(restored)) throw new InvalidDataException("回退备份校验失败，书架未改动。");
        };

    public async Task<LibraryBackupWrite?> AutomaticAsync(bool onExit, CancellationToken cancellation)
    {
        if (!library.Capability.CanEdit || library.CurrentSnapshot is not { } snapshotAtStart
            || snapshotAtStart.Entries.IsEmpty && snapshotAtStart.Folders.IsEmpty)
            return null;
        var state = await store.ReadStateAsync(cancellation).ConfigureAwait(false);
        if (!state.Settings.Automatic) return null;
        var newest = state.Records.FirstOrDefault();
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        if (!onExit && newest is not null && now - newest.CreatedAt < AutomaticInterval)
            return null;
        var changed = await library.Required().AutomaticSnapshotAsync(newest?.Digest,
            cancellation).ConfigureAwait(false);
        return changed is { } snapshot
            ? await store.SaveSnapshotAsync(snapshot.Document, snapshot.Count, "自动", cancellation).ConfigureAwait(false)
            : null;
    }
}
