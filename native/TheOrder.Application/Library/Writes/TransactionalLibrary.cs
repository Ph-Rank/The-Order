using System.Globalization;

namespace TheOrder.Application;

public sealed record CommitResult<T>(T Value, bool CancellationAfterCommit, string? Warning);

public sealed record ImportCount(int Added, int Skipped);

// UI-independent transaction service. All state is immutable; only this queue publishes snapshots.
// Metadata fetching, directory authorization and game launch deliberately do not live here.
public sealed partial class TransactionalLibrary : IDisposable, IAsyncDisposable, IRecognitionLibrarySource,
    ILaunchLibrary
{
    private readonly ILibraryCodec codec;
    private readonly ILibraryPersistence persistence;
    private readonly Func<string> now;
    private readonly Func<string> newId;
    private readonly SemaphoreSlim queue = new(1, 1);
    private readonly object admission = new();
    private int admitted;
    private TaskCompletionSource? drained;
    private Task? shutdown;
    private readonly Guid epoch = Guid.NewGuid();
    private long revision;
    private LibrarySnapshot current;

    private LibrarySnapshot.Origin NewOrigin(long incarnation) =>
        new(new(epoch, Guid.NewGuid()), incarnation, incarnation);

    public LibrarySnapshot Snapshot => Volatile.Read(ref current);

    private TransactionalLibrary(ILibraryCodec codec, ILibraryPersistence persistence, Func<string> now,
        Func<string> newId, LibrarySnapshot loaded)
    {
        this.codec = codec;
        this.persistence = persistence;
        this.now = now;
        this.newId = newId;
        var origins = ImmutableArray.CreateBuilder<LibrarySnapshot.Origin>(loaded.Entries.Length);
        for (int i = 0; i < loaded.Entries.Length; i++) origins.Add(NewOrigin(++revision));
        current = loaded with { Origins = origins.MoveToImmutable() };
    }

    public static TransactionalLibrary Open(ILibraryCodec codec, ILibraryPersistence persistence,
        Func<string>? clock = null, Func<string>? idFactory = null, TimeProvider? timeProvider = null)
    {
        string Now() => clock is not null
            ? clock()
            : (timeProvider ?? TimeProvider.System).GetUtcNow().ToUniversalTime()
                .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

        try
        {
            var loaded = persistence.Load(codec, Now);
            return new(codec, persistence, Now, idFactory ?? (() => Guid.NewGuid().ToString()), loaded);
        }
        catch
        {
            persistence.Dispose();
            throw;
        }
    }

    private Task<T> Enqueue<T>(Func<T> read, CancellationToken cancellation)
        => RunAsync<T>(() => new(read()), cancellation);

    private async Task<T> RunAsync<T>(Func<ValueTask<T>> action, CancellationToken cancellation)
    {
        Task turn;
        lock (admission)
        {
            ObjectDisposedException.ThrowIf(shutdown is not null, this);
            // Register in caller order, before yielding even an uncontended turn off the UI thread.
            turn = queue.WaitAsync(cancellation);
            admitted++;
        }
        try
        {
            await turn.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            cancellation.ThrowIfCancellationRequested();
            return await action().ConfigureAwait(false);
        }
        finally
        {
            if (turn.IsCompletedSuccessfully) queue.Release();
            lock (admission)
            {
                if (--admitted == 0) drained?.TrySetResult();
            }
        }
    }

    // All edits cross the same commit boundary. Build the immutable next state
    // before the last cancellation check. After SaveAsync the disk has switched
    // and publication must finish even if the caller has gone away.
    private Task<CommitResult<T>> Mutate<T>(
        Func<ImmutableArray<LibraryEntry>, (ImmutableArray<LibraryEntry> Entries, T Result)> operation,
        CancellationToken cancellation, string? forceNewGeneration = null, Action? precommit = null,
        Func<Task>? verifyBeforeCommit = null, string? sessionId = null, bool renewGenerations = false,
        bool skipUnchanged = false,
        Func<ImmutableArray<LibraryEntry>, ImmutableArray<ShelfFolder>>? updateFolders = null)
        => RunAsync(async () =>
        {
            if (current.Access != LibraryAccess.ValidWritable)
                throw new LibraryReadOnlyException(current.ReadOnlyReason!);

            var (candidate, result) = operation(current.Entries);
            if (skipUnchanged && candidate == current.Entries)
            {
                cancellation.ThrowIfCancellationRequested();
                return new CommitResult<T>(result, false, null);
            }
            if (sessionId == null)
                ProtectSessionBindings(current.Entries, candidate, forceNewGeneration);

            // One timestamp for validation and serialization, even across a clock tick.
            var folders = updateFolders != null ? updateFolders(candidate)
                : candidate.Length < current.Entries.Length
                    ? ShelfFolder.AfterRemoval(current.Folders, candidate, forceNewGeneration)
                    : current.Folders;
            var (validated, serialized) = codec.PrepareWrite(candidate, now(), folders: folders);
            var (next, nextRevision) = PrepareSnapshot(validated, forceNewGeneration, renewGenerations);
            if (folders != current.Folders) next = next with { Folders = folders };
            bool completesLaunch = sessionId != null && pendingLaunch?.OperationId.ToString() == sessionId;

            precommit?.Invoke();
            if (verifyBeforeCommit != null) await verifyBeforeCommit().ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();

            var receipt = await persistence.SaveAsync(serialized).ConfigureAwait(false);
            bool changedOrigins = next.Origins != current.Origins;
            revision = nextRevision;
            Volatile.Write(ref current, next);
            if (completesLaunch) pendingLaunch = null;
            if (changedOrigins) RetireObsoleteRequests();
            return new CommitResult<T>(result, cancellation.IsCancellationRequested, receipt.Warning);
        }, cancellation);

    private (LibrarySnapshot Snapshot, long Revision) PrepareSnapshot(
        ImmutableArray<LibraryEntry> entries, string? replacement, bool renewAll)
    {
        long nextRevision = revision;
        var previous = current.Origins;
        ImmutableArray<LibrarySnapshot.Origin>.Builder? changed = null;
        for (int index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            int oldIndex = current.IndexOf(entry.Id, index);
            var origin = oldIndex < 0 || renewAll || entry.Id == replacement
                ? NewOrigin(++nextRevision)
                : AdvanceOrigin(previous[oldIndex], current.Entries[oldIndex], entry, ref nextRevision);

            // Notes, ratings and playtime do not change any authority. Keep the
            // original immutable array until an identity or row position changes.
            if (changed == null)
            {
                if (oldIndex == index && ReferenceEquals(origin, previous[index])) continue;
                changed = ImmutableArray.CreateBuilder<LibrarySnapshot.Origin>(entries.Length);
                changed.AddRange(previous.AsSpan(0, index));
            }
            changed.Add(origin);
        }

        // The unchanged common prefix can also be the whole result after a tail deletion.
        var origins = changed?.MoveToImmutable() ?? (entries.Length == previous.Length
            ? previous
            : previous.Slice(0, entries.Length));
        var next = current with
        {
            Entries = entries,
            Recovery = LibraryRecovery.Main,
            ReadOnlyReason = null,
            Origins = origins
        };
        return (next, nextRevision);
    }

    private LibrarySnapshot.Origin AdvanceOrigin(
        LibrarySnapshot.Origin origin, LibraryEntry before, LibraryEntry after, ref long nextRevision)
    {
        if (ReferenceEquals(before, after)) return origin;

        if (!SameInstallationIds(before.Installations, after.Installations))
            origin = origin with { LaunchIncarnation = ++nextRevision };
        else if (!SameLaunchOptions(before.Installations, after.Installations))
            origin = origin with { OptionsRevision = ++nextRevision };

        if (!SameRecognitionEvidence(before, after))
            origin = origin with { Version = new(epoch, Guid.NewGuid()), EvidenceRevision = ++nextRevision };
        return origin;
    }

    public Task<CommitResult<bool>> EditFoldersAsync(LibrarySnapshot expected, ShelfFolderEdit edit,
        CancellationToken cancellation = default)
        => Mutate(games =>
        {
            if (!ReferenceEquals(expected, current)) throw new StaleLibraryRequestException();
            return (games, true);
        }, cancellation, updateFolders: _ => edit.Apply(current));

    public Task<CommitResult<bool>> DeleteAsync(string id, CancellationToken cancellation = default)
        => Mutate(games => (games.RemoveAt(EntryIndex(id)), true), cancellation);

    public Task<CommitResult<int>> DeleteBatchAsync(ImmutableArray<string> ids,
        CancellationToken cancellation = default)
        => Mutate(games =>
        {
            if (ids.IsDefaultOrEmpty) throw new InvalidDataException("请选择需要移除的作品。");
            var selected = ids.ToHashSet(StringComparer.Ordinal);
            foreach (var id in selected) _ = EntryIndex(id);
            return (games.Where(e => !selected.Contains(e.Id)).ToImmutableArray(), selected.Count);
        }, cancellation);

    private static bool SameInstallationIds(ImmutableArray<Installation> a, ImmutableArray<Installation> b)
    {
        if (a == b) return true;
        if (a.Length != b.Length) return false;
        if (a.Length == 1) return a[0].Id == b[0].Id;
        return a.Select(i => i.Id).Order().SequenceEqual(b.Select(i => i.Id).Order());
    }

    // Membership was checked above. Reordering is harmless, compare options by id.
    private static bool SameLaunchOptions(ImmutableArray<Installation> previous, ImmutableArray<Installation> current)
    {
        if (previous == current) return true;
        static bool Same(Installation a, Installation b) => a.Compatibility == b.Compatibility &&
            a.SteamAppId == b.SteamAppId;
        if (previous.Length == 1) return Same(previous[0], current[0]);
        return current.All(i => previous.FirstOrDefault(p => p.Id == i.Id) is { } prior && Same(prior, i));
    }

    // Called on the transaction queue. Indices and both identities belong to the same committed snapshot.
    private int EntryIndex(string id)
    {
        int i = current.IndexOf(id);
        return i >= 0 ? i : throw new InvalidDataException(UiText.Get("游戏不存在。"));
    }

    private LibraryEntry Find(string id) => current.Entries[EntryIndex(id)];

    public Task<GameDetails> DetailsAsync(string id, CancellationToken cancellation = default)
        => Enqueue(() => current.Details(id), cancellation);

    private int RequireVersion(string id, EntryVersion expected)
    {
        int i = current.IndexOf(id);
        return i >= 0 && current.Origins[i].Version == expected ? i : throw new StaleLibraryRequestException();
    }

    private Task<CommitResult<LibraryEntry>> MutateEntry(string id, Func<LibraryEntry, LibraryEntry> edit,
        CancellationToken cancellation, Action? precommit = null) => Mutate(games =>
    {
        int index = EntryIndex(id);
        var changed = edit(games[index]);
        // Editors return the original instance only when no write was requested.
        return ReferenceEquals(changed, games[index]) ? (games, changed) : (games.SetItem(index, changed), changed);
    }, cancellation, precommit: precommit, skipUnchanged: true);

    public void Dispose()
    {
        lock (admission)
        {
            if (shutdown is { IsCompletedSuccessfully: true }) return;
            // Compatibility for idle owners only; NEVER block a UI thread waiting for I/O.
            if (admitted != 0 || shutdown is not null)
                throw new InvalidOperationException(UiText.Get("事务仍在运行，请 await DisposeAsync / ShutdownAsync。"));
            shutdown = Task.CompletedTask;
            try
            {
                DisposeResources();
            }
            catch
            {
                shutdown = null;
                throw;
            }
        }
    }

    public Task ShutdownAsync()
    {
        lock (admission)
        {
            if (shutdown is not null) return shutdown;
            if (admitted > 0) drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return shutdown = DrainAsync(drained?.Task ?? Task.CompletedTask);
        }
    }

    private async Task DrainAsync(Task pending)
    {
        // A durable write is allowed to publish before we release the profile.
        await pending.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        DisposeResources();
    }

    public ValueTask DisposeAsync() => new(ShutdownAsync());

    private void DisposeResources()
    {
        foreach (var slot in requests.Values) slot.Pending?.Retire();
        requests.Clear();
        persistence.Dispose();
        queue.Dispose();
    }
}
