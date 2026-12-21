using TheOrder.Application.Migrations;

namespace TheOrder.Application;

public enum LibraryRestoreMode { AddMissing, ReplaceLibrary }

public sealed class LibraryRestorePreview
{
    internal LibraryRestorePreview(Guid owner, LibrarySnapshot baseline, ImmutableArray<LibraryEntry> incoming,
        ImmutableArray<ShelfFolder> folders, LibraryRestoreMode mode, int added, int skipped)
    {
        Owner = owner;
        Baseline = baseline;
        Incoming = incoming;
        Folders = folders;
        Mode = mode;
        Added = added;
        Skipped = skipped;
    }

    internal Guid Owner { get; }
    internal LibrarySnapshot Baseline { get; }
    internal ImmutableArray<LibraryEntry> Incoming { get; }
    internal ImmutableArray<ShelfFolder> Folders { get; }
    public LibraryRestoreMode Mode { get; }
    public int CurrentCount => Baseline.Entries.Length;
    public int BackupCount => Incoming.Length;
    public int Added { get; }
    public int Skipped { get; }
    public int ResultCount => Mode == LibraryRestoreMode.ReplaceLibrary ? BackupCount : CurrentCount + Added;
    public ImmutableArray<string> Names => [.. Incoming.Take(12).Select(e => e.Name)];
}

public sealed record LibraryBackupSettings(bool Automatic = true);

public sealed record LibraryBackupRecord(string Id, DateTimeOffset CreatedAt, string Reason, int Entries,
    string Digest);

public sealed record LibraryBackupState(LibraryBackupSettings Settings, ImmutableArray<LibraryBackupRecord> Records);

public sealed record LibraryBackupWrite(LibraryBackupRecord Record, string? Warning = null);

public interface ILibraryBackupStore
{
    Task<LibraryBackupState> ReadStateAsync(CancellationToken cancellation);

    Task SaveSettingsAsync(LibraryBackupSettings settings, CancellationToken cancellation);

    Task<LibraryBackupWrite> SaveSnapshotAsync(ReadOnlyMemory<byte> document, int entries, string reason,
        CancellationToken cancellation);

    Task<byte[]> ReadSnapshotAsync(string id, CancellationToken cancellation);

    Task<byte[]> ReadExternalAsync(string path, CancellationToken cancellation);

    Task<string?> WriteExternalAsync(string path, ReadOnlyMemory<byte> document, CancellationToken cancellation);
}

public delegate Task SaveLibraryCheckpoint(ReadOnlyMemory<byte> document, int entries, CancellationToken cancellation);

public sealed partial class TransactionalLibrary
{
    public Task<CommitResult<ImportCount>> ImportAsync(ReadOnlyMemory<byte> backup,
        CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        ImmutableArray<ShelfFolder> incoming = [];
        return Mutate(games =>
        {
            var contents = codec.DecodeContents(backup.ToArray());
            incoming = contents.Folders;
            var plan = AddMissing(games, contents.Entries.Select(PortableSessionHistory).ToImmutableArray());
            return (plan.Entries, plan.Count);
        }, cancellation, updateFolders: result => ShelfFolder.Import(current, result, incoming));
    }

    private (ImmutableArray<LibraryEntry> Entries, byte[] Document) PortableSnapshot(string stamp)
    {
        if (current.Access != LibraryAccess.ValidWritable)
            throw new LibraryReadOnlyException(current.ReadOnlyReason!);
        return codec.PrepareWrite(PortableEntries(current.Entries), stamp, portable: true, folders: current.Folders);
    }

    public Task<(ImmutableArray<LibraryEntry> Entries,
        byte[] Document)> ExportPortableAsync(CancellationToken cancellation = default)
        => Enqueue(() => PortableSnapshot(now()), cancellation);

    internal Task<(int Count, byte[] Document)?> AutomaticSnapshotAsync(string? latest, CancellationToken cancellation)
        => Enqueue<(int, byte[])?>(() =>
        {
            // Decide on the same generation that is exported, after any queued removals.
            if (current.Entries.IsEmpty && current.Folders.IsEmpty) return null;
            var stamp = now();
            var (entries, bytes) = PortableSnapshot(latest is null ? stamp : LibraryBackupService.DigestStamp);
            if (latest is null) return (entries.Length, bytes);
            if (Sha256Hex.Bytes(bytes) == latest) return null;
            return (entries.Length, codec.EncodeContents(new(entries, current.Folders), stamp));
        }, cancellation);

    // Called from the writer queue, after validating the replacement and before the
    // durable phase. The current snapshot still belongs to the old generation.
    private Task CheckpointAsync(SaveLibraryCheckpoint save, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return save(PortableSnapshot(now()).Document, current.Entries.Length, cancellation);
    }

    public Task<LibraryRestorePreview> PreviewRestoreAsync(ReadOnlyMemory<byte> document, LibraryRestoreMode mode,
        CancellationToken cancellation = default)
    {
        if (!Enum.IsDefined(mode)) throw new InvalidDataException("恢复方式无效。");
        var bytes = document.ToArray();
        return Enqueue(() =>
        {
            if (current.Access != LibraryAccess.ValidWritable)
                throw new LibraryReadOnlyException(current.ReadOnlyReason!);
            var contents = codec.DecodeContents(bytes);
            var incoming = contents.Entries.Select(PortableSessionHistory).ToImmutableArray();
            var plan = AddMissing(current.Entries, incoming);
            return new LibraryRestorePreview(epoch, current, incoming, contents.Folders, mode,
                plan.Count.Added, plan.Count.Skipped);
        }, cancellation);
    }

    public Task<CommitResult<int>> RestoreAsync(LibraryRestorePreview preview,
        SaveLibraryCheckpoint saveRollback, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(saveRollback);
        return Mutate(games =>
        {
            // Preview consent is tied to the exact snapshot and writer, including personal edits and sessions.
            if (preview.Owner != epoch || !ReferenceEquals(preview.Baseline, current))
                throw new StaleLibraryRequestException();
            if (preview.Mode == LibraryRestoreMode.ReplaceLibrary && SessionOccupied)
                throw new SessionConflictException("请先结束计时并处理待恢复的游玩会话，再恢复整份书架。");
            var next = preview.Mode == LibraryRestoreMode.ReplaceLibrary
                ? preview.Incoming
                : AddMissing(games, preview.Incoming).Entries;
            return (next, next.Length);
        }, cancellation, verifyBeforeCommit: () => CheckpointAsync(saveRollback, cancellation),
            renewGenerations: preview.Mode == LibraryRestoreMode.ReplaceLibrary,
            updateFolders: result => preview.Mode == LibraryRestoreMode.ReplaceLibrary
                ? preview.Folders : ShelfFolder.Import(current, result, preview.Folders));
    }

    private (ImmutableArray<LibraryEntry> Entries, ImportCount Count) AddMissing(ImmutableArray<LibraryEntry> games,
        ImmutableArray<LibraryEntry> incoming)
    {
        var ids = games.Select(e => e.Id).ToHashSet(StringComparer.Ordinal);
        var works = games.Where(e => e.Metadata is not null).Select(e => e.Metadata!.Id)
            .ToHashSet(StringComparer.Ordinal);
        var folders = games.SelectMany(e => e.Installations).Select(i => codec.InstallationKey(i.Folder))
            .ToHashSet(StringComparer.Ordinal);
        var result = games.ToBuilder();
        int added = 0, skipped = 0;
        foreach (var e in incoming)
        {
            var keys = e.Installations.Select(i => codec.InstallationKey(i.Folder)).ToArray();
            if (ids.Contains(e.Id) || e.Metadata is { } m && works.Contains(m.Id) || keys.Any(folders.Contains))
            {
                skipped++;
                continue;
            }
            result.Add(e);
            ids.Add(e.Id);
            if (e.Metadata is not null) works.Add(e.Metadata.Id);
            folders.UnionWith(keys);
            added++;
        }
        return (result.ToImmutable(), new(added, skipped));
    }

    // A superseded preview must stay invalid, but the writer must not keep the source archive alive.
    private object? migrationConsent;

    private void RequireCurrent(LibraryMigrationPreview preview)
    {
        if (preview.Consent != migrationConsent || !ReferenceEquals(preview.Baseline, current))
            throw new StaleLibraryRequestException();
    }

    private LibraryMigrationPreview PublishPreview(MigrationPlan plan, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var preview = new LibraryMigrationPreview(current, plan);
        migrationConsent = preview.Consent;
        return preview;
    }

    internal Task<LibraryMigrationPreview> PreviewActiveMigrationAsync(ImportDataset dataset,
        CancellationToken cancellation = default)
        => Enqueue(() =>
        {
            if (current.Access != LibraryAccess.ValidWritable)
                throw new LibraryReadOnlyException(current.ReadOnlyReason!);
            var plan = MigrationResolver.Preview(dataset, current.Entries, codec, cancellation,
                ImportHash.Text(epoch.ToString()));
            return PublishPreview(plan, cancellation);
        }, cancellation);

    internal Task<LibraryMigrationPreview> ReviewActiveMigrationAsync(LibraryMigrationPreview preview,
        ImportReviewDecision decision, CancellationToken cancellation = default)
        => Enqueue(() =>
        {
            if (current.Access != LibraryAccess.ValidWritable)
                throw new LibraryReadOnlyException(current.ReadOnlyReason!);
            RequireCurrent(preview);
            var plan = MigrationResolver.Review(preview.Plan, decision, current.Entries, codec, cancellation);
            return PublishPreview(plan, cancellation);
        }, cancellation);

    internal Task<CommitResult<MigrationCommit>> ApplyActiveMigrationAsync(LibraryMigrationPreview preview,
        SaveLibraryCheckpoint backup, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(backup);
        return ApplyMigrationCoreAsync(preview.Plan, cancellation,
            preview, () => CheckpointAsync(backup, cancellation));
    }

    // CLI remains restricted by its marked Test-only Windows gateway.
    internal Task<CommitResult<MigrationCommit>> ApplyMigrationAsync(MigrationPlan plan,
        CancellationToken cancellation = default)
        => ApplyMigrationCoreAsync(plan, cancellation);

    private Task<CommitResult<MigrationCommit>> ApplyMigrationCoreAsync(MigrationPlan plan,
        CancellationToken cancellation,
        LibraryMigrationPreview? preview = null, Func<Task>? backup = null)
        => Mutate(games =>
        {
            if (preview is not null) RequireCurrent(preview);
            ImportValidation.Validate(plan.Dataset);
            if (ImportHash.Snapshot(games, codec) != plan.TargetDigest)
                throw new StaleLibraryRequestException();
            if (SessionOccupied)
                throw new SessionConflictException("Migration cannot modify a library with live or pending sessions.");
            var result = plan.Project(games, now, cancellation);
            int created = result.Length - games.Length;
            int changed = plan.Operations.Count();
            return (result, new MigrationCommit(created, changed - created, plan.Rows.Length - changed, plan.Id));
        }, cancellation, skipUnchanged: true, verifyBeforeCommit: backup);
}
