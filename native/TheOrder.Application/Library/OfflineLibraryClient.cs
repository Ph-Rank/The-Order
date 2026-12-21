namespace TheOrder.Application;

public sealed class OfflineLibraryClient(Func<CancellationToken, Task<TransactionalLibrary>> open,
    IClientTextRules text) : IOfflineLibraryClient, IRecognitionLibrarySource, IPersonalSyncLibrary
{
    private readonly SemaphoreSlim lifetime = new(1, 1);
    private volatile TransactionalLibrary? library;
    private LibraryCapability capability = new(false, false, UiText.Get("尚未读取书架"));
    private readonly object indexLock = new();
    private LibraryIndex? index;
    private bool disposed;

    public LibraryCapability Capability => Volatile.Read(ref capability);

    public async Task<ClientResult> LoadAsync(CancellationToken cancellation)
    {
        using var lifetimeLease = await SemaphoreLease.EnterAsync(lifetime, cancellation).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            // UI refresh cannot replace the writer underneath the application-owned engine.
            if (library?.HasSessionEngine == true)
                return new(ClientOutcome.Success, UiText.Get("已从当前会话书架刷新。"));
            await CloseAsync().ConfigureAwait(false);
            Volatile.Write(ref capability, new(false, false, UiText.Get("正在加载…")));
            library = await open(cancellation).ConfigureAwait(false);
            var snapshot = library.Snapshot;
            Volatile.Write(ref capability, new(true, snapshot.Access == LibraryAccess.ValidWritable,
                snapshot.ReadOnlyReason is not null
                    ? UiText.Get("资料可以查看，但当前容量条件下无法安全保存。已禁用编辑，原文件保持不变。")
                    : (snapshot.Recovery == LibraryRecovery.Backup
                        ? UiText.Get("已从有效备份加载书架，请核对最近的记录。")
                        : UiText.Get("书架已加载，修改会保存在当前资料目录。"))));
            return new(ClientOutcome.Success, snapshot.Recovery == LibraryRecovery.Backup ? Capability.Message : "");
        }
        catch (OperationCanceledException)
        {
            return new(ClientOutcome.Cancelled, UiText.Get("读取已取消。"));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or DataIsolationException or
            UnauthorizedAccessException or NativeProfileException)
        {
            Volatile.Write(ref capability, new(false, false, UiText.Get("书架未能读取，原文件已保留。请检查隔离目录与资料完整性。")));
            return new(ClientOutcome.LoadFailure, Capability.Message);
        }
    }

    internal TransactionalLibrary Required() => library ?? throw new InvalidOperationException(UiText.Get("书架尚未加载。"));

    public LibrarySnapshot? CurrentSnapshot => library?.Snapshot;

    public Task<(ImmutableArray<LibraryEntry> Entries, byte[] Document)> ExportBackupAsync(
        CancellationToken cancellation) => Required().ExportPortableAsync(cancellation);

    public SessionEngine CreateSessionEngine(IFilesystemIdentity filesystem, IGameProcessPlatform platform,
        ILaunchPositionStore positions,
        ISessionClock clock, ISessionRecoveryTokens tokens, ISessionPowerEvents? power = null,
        LaunchPolicy? launchPolicy = null,
        bool requireRecordingMinimum = false)
        => new(Required(), filesystem, platform, positions, clock, tokens, power, launchPolicy: launchPolicy,
            requireRecordingMinimum: requireRecordingMinimum);

    public Task<RecognitionEntrySnapshot> CaptureRecognitionAsync(string id, CancellationToken cancellation) =>
        Required().CaptureRecognitionAsync(id, cancellation);

    public Task<bool> IsRecognitionCurrentAsync(RecognitionEntrySnapshot snapshot, CancellationToken cancellation) =>
        Required().IsRecognitionCurrentAsync(snapshot, cancellation);

    public Task<ImmutableArray<string>> RecognitionTargetsAsync(ImmutableArray<string> selected,
        RecognitionMode mode, CancellationToken cancellation)
    {
        var snapshot = Required().Snapshot;
        return Task.Run(() =>
        {
            cancellation.ThrowIfCancellationRequested();
            var requested = selected.IsDefaultOrEmpty ? null : selected.ToHashSet(StringComparer.Ordinal);
            var ids = snapshot.Entries
                .Where(entry => requested == null || requested.Contains(entry.Id))
                .Where(entry => !entry.Installations.IsEmpty)
                .Where(entry => mode == RecognitionMode.Reidentify ||
                    string.IsNullOrWhiteSpace(entry.Metadata?.CoverUrl))
                .Select(entry => entry.Id)
                .Take(RecognitionQueue.MaximumJobs + 1)
                .ToImmutableArray();
            if (ids.Length > RecognitionQueue.MaximumJobs)
                throw new InvalidDataException(UiText.Get("一次最多识别 1,000 个条目，请缩小选择范围。"));
            return ids;
        }, cancellation);
    }

    public Task<LibraryQueryResult> QueryAsync(LibraryQuery query, CancellationToken cancellation)
    {
        var snapshot = Required().Snapshot;
        return Task.Run(() =>
        {
            LibraryIndex current;
            lock (indexLock)
            {
                cancellation.ThrowIfCancellationRequested();
                current = index?.Source.Entries == snapshot.Entries && index.Source.Folders == snapshot.Folders
                    ? index
                    : new(snapshot, index, text, cancellation);
                if (ReferenceEquals(CurrentSnapshot, snapshot)) index = current;
            }
            return current.Query(query, cancellation);
        }, cancellation);
    }

    public Task<GameDetails> DetailsAsync(string id, CancellationToken cancellation) =>
        Required().DetailsAsync(id, cancellation);

    public async Task<ClientResult> SaveAsync(GameDetails details, PersonalInput input, CancellationToken cancellation)
    {
        try
        {
            // Parsing/normalization is part of the Application operation, never a View responsibility.
            var patch = await Task.Run(() =>
            {
                var old = details.Entry;
                var aspects = PersonalInput.ParseAspectChange(input.AspectScores);
                var rating = aspects.IsSpecified ? old.PersonalRating : PersonalInput.ParseRating(input.Rating);
                return new PersonalPatch
                {
                    Name = new(input.Name != old.Name, input.Name),
                    Status = new(input.Status != old.Status, input.Status),
                    Rating = new(rating != old.PersonalRating, rating),
                    AspectScores = aspects,
                    Favorite = new(input.Favorite != old.Favorite, input.Favorite),
                    Notes = new(input.Notes != old.Notes, input.Notes),
                    Categories = new(input.Categories != string.Join(", ", old.Categories),
                        LibraryText.SplitLabels(input.Categories)),
                    Tags = new(input.Tags != string.Join(", ", old.CustomTags), LibraryText.SplitLabels(input.Tags))
                };
            }, cancellation).ConfigureAwait(false);
            var receipt = await Required().SavePersonalAsync(details, patch, cancellation).ConfigureAwait(false);
            var edit = CollectionEdit.From(receipt.Value, details.Entry.Status, details.Entry.PersonalRating,
                details.Entry.RatingAspects);
            return ClientResult.FromCommit(receipt) with
            {
                CollectionEdits = edit.Fields == CollectionFields.None ? [] : [edit]
            };
        }
        catch (Exception e) when (ClientResult.WriteFailure(e) is { } failure)
        {
            return failure;
        }
    }

    public async Task<ClientResult> BatchAsync(ImmutableArray<string> ids, BulkPersonalPatch patch,
        CancellationToken cancellation)
    {
        try
        {
            var receipt = await Required().UpdateBatchAsync(ids, patch, cancellation).ConfigureAwait(false);
            return ClientResult.FromCommit(receipt) with { CollectionEdits = receipt.Value };
        }
        catch (Exception e) when (ClientResult.WriteFailure(e) is { } failure)
        {
            return failure;
        }
    }

    public Task<ClientResult> EditFoldersAsync(LibrarySnapshot expected, ShelfFolderEdit edit, CancellationToken cancellation)
        => CommitAsync(store => store.EditFoldersAsync(expected, edit, cancellation));

    public Task<ClientResult> RemoveEntriesAsync(ImmutableArray<string> ids, CancellationToken cancellation)
        => CommitAsync(store => store.DeleteBatchAsync(ids, cancellation));

    internal async Task<ClientResult> CommitAsync<T>(Func<TransactionalLibrary, Task<CommitResult<T>>> write)
    {
        try
        {
            return ClientResult.FromCommit(await write(Required()).ConfigureAwait(false));
        }
        catch (Exception e) when (ClientResult.WriteFailure(e) is { } failure)
        {
            return failure;
        }
    }

    public Task<LaunchEntry> CaptureLaunchAsync(string id, CancellationToken cancellation) =>
        Required().CaptureLaunchAsync(id, cancellation);

    public Task<ClientResult> AddManualTimeAsync(GameDetails details, DateOnly date, long seconds,
        string note, bool replace, CancellationToken cancellation)
        => CommitAsync(store => store.AddManualTimeAsync(details, date, seconds, note, TimeZoneInfo.Local,
            replace, cancellation));

    public Task<ClientResult> UndoManualTimeAsync(GameDetails details, string id, CancellationToken cancellation)
        => CommitAsync(store => store.UndoManualTimeAsync(details, id, cancellation));

    public Task<ClientResult> SaveGuideAsync(GameDetails details, string? path, CancellationToken cancellation,
        string? remove = null)
        => CommitAsync(store => store.SaveGuideAsync(details, path, cancellation, remove));

    public Task<ClientResult> ReplaceGuideAsync(GameDetails details, string oldPath, string newPath,
        CancellationToken cancellation)
        => CommitAsync(store => store.ReplaceGuideAsync(details, oldPath, newPath, cancellation));

    public LibrarySnapshot ReadSnapshot(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return Required().Snapshot;
    }

    Task IPersonalSyncLibrary.ApplyStatesAsync((GameDetails Expected, string Status)[] updates,
        CancellationToken cancellation)
        => Required().ApplySyncStatesAsync(updates, cancellation);

    Task IPersonalSyncLibrary.RepairAssociationAsync(GameDetails details, string oldId,
        WorkMetadata canonical, bool confirmed, CancellationToken cancellation)
        => Required().RepairCatalogAssociationAsync(details, oldId, canonical, confirmed, cancellation);

    Task IPersonalSyncLibrary.AddWishlistAsync(WorkMetadata metadata, CancellationToken cancellation)
        => Required().AddAsync(metadata, cancellation);

    public async ValueTask DisposeAsync()
    {
        using var lifetimeLease = await SemaphoreLease.EnterAsync(lifetime).ConfigureAwait(false);
        if (disposed) return;
        disposed = true;
        await CloseAsync().ConfigureAwait(false);
    }

    private async Task CloseAsync()
    {
        if (library is null) return;
        await library.ShutdownAsync().ConfigureAwait(false);
        library = null;
        lock (indexLock) index = null;
    }
}
