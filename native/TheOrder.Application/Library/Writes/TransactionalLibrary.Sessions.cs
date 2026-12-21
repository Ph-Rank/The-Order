namespace TheOrder.Application;

public sealed class SessionConflictException(string message = "Session 已变化，未保存旧请求。")
    : InvalidOperationException(message);

public sealed partial class TransactionalLibrary
{
    private int LaunchIndex(GameLaunchIdentity identity, string installationId, bool requireInstallation = true)
    {
        int i = current.IndexOf(identity.GameId);
        return identity.Epoch == epoch && i >= 0 && current.Origins[i].LaunchIncarnation == identity.Incarnation
            && (!requireInstallation || current.Entries[i].Installations.Any(item => item.Id == installationId))
                ? i
                : -1;
    }

    public Task<LaunchEntry> CaptureLaunchAsync(string id, CancellationToken cancellation = default) => Enqueue(() =>
    {
        int index = EntryIndex(id);
        var life = current.Origins[index];
        var entry = current.Entries[index];
        return new LaunchEntry(new(epoch, life.LaunchIncarnation, id, life.OptionsRevision),
            entry.Installations, entry.PreferredInstallationId);
    }, cancellation);

    // A position check and a process creation use the same current-generation test.
    // Only successful creation reserves the first write, even if the OS observer fails later.
    public Task<T> WithLaunchAdmissionAsync<T>(LaunchSnapshot snapshot, Func<T> create,
        CancellationToken cancellation = default)
        => Enqueue(() =>
        {
            var index = LaunchIndex(snapshot.Game, snapshot.Installation.Id);
            if (index < 0 || current.Origins[index].OptionsRevision != snapshot.Game.OptionsRevision)
                throw new LaunchValidationException(LaunchOutcome.StaleInstallation, UiText.Get("作品或安装关系已失效，请重新打开详情。"));
            if (current.Access != LibraryAccess.ValidWritable)
                throw new LibraryReadOnlyException(current.ReadOnlyReason!);
            if (SessionOccupied)
                throw new LaunchValidationException(LaunchOutcome.AlreadyRunning, UiText.Get("已有自有会话待处理，没有启动第二个程序。"));
            cancellation.ThrowIfCancellationRequested();
            var result = create();
            if (result is IObservedProcess) pendingLaunch = snapshot;
            return result;
        }, cancellation);

    private LaunchSnapshot? pendingLaunch;

    private bool SessionOccupied => pendingLaunch is not null || current.Entries.Any(e => e.HasOpenSession());
    private bool sessionEngineOwned;

    internal bool HasSessionEngine { get { lock (admission) return sessionEngineOwned; } }

    public Guid SessionWriterOwner => epoch;

    internal IDisposable AcquireSessionEngine()
    {
        lock (admission)
        {
            ObjectDisposedException.ThrowIf(shutdown is not null, this);
            if (sessionEngineOwned) throw new SessionConflictException(UiText.Get("此 writer 已有会话引擎。"));
            sessionEngineOwned = true;
            return new EngineLease(this);
        }
    }

    private sealed class EngineLease(TransactionalLibrary owner) : IDisposable
    {
        private TransactionalLibrary? current = owner;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref current, null) is { } value)
                lock (value.admission) value.sessionEngineOwned = false;
        }
    }

    // The initial checkpoint may fail. If play ends before it was ever saved, release
    // that admission without rewriting the library or disturbing the launch scope.
    internal Task ReleaseUnrecordedLaunchAsync(LaunchSnapshot launch) => Enqueue(() =>
    {
        if (pendingLaunch?.OperationId != launch.OperationId || pendingLaunch.Game != launch.Game
            || pendingLaunch.Installation.Id != launch.Installation.Id)
            throw new SessionConflictException();
        pendingLaunch = null;
        return true;
    }, default);

    public Task<CommitResult<PlaySession>> CommitSessionAsync(GameLaunchIdentity identity, PlaySession target,
        bool create = false, bool recover = false, long? expectedRevision = null,
        CancellationToken cancellation = default)
        => Mutate(games =>
        {
            var next = target.Native ?? throw new SessionConflictException();
            next.Validate();
            if (next.WriterOwner != epoch || next.GameId != identity.GameId)
                throw new SessionConflictException();

            int index = LaunchIndex(identity, next.InstallationId, !(recover && next.IsTerminal));
            if (index < 0) throw new StaleLibraryRequestException();
            var game = games[index];
            var previous = game.Sessions.FirstOrDefault(session => session.Id == target.Id);
            if (previous == null)
            {
                if (!create || recover) throw new SessionConflictException();
                RequirePendingLaunch(games, identity, target.Id, next);
            }
            else if (!ShouldWrite(previous.Native, next, recover, expectedRevision))
            {
                return (games, previous);
            }

            var projected = next.Project(target.Id);
            // Keep recoverable short sessions on disk only while live. Closing one
            // must leave no trace in count, seconds or last played.
            if (next.IsTerminal && next.AwaitingRecordingMinimum)
                return (games.SetItem(index, game with { Sessions = game.Sessions.Remove(previous!) }), projected);

            return (games.SetItem(index, ApplyCheckpoint(game, previous, projected)), projected);
        }, cancellation, sessionId: target.Id);

    private void RequirePendingLaunch(
        ImmutableArray<LibraryEntry> games, GameLaunchIdentity identity, string id, NativeSession next)
    {
        if (pendingLaunch is not { } launch || launch.Game != identity ||
            launch.Installation.Id != next.InstallationId || launch.OperationId.ToString() != id ||
            games.Any(game => game.Sessions.Any(session => session.Id == id)))
            throw new SessionConflictException();

        if (next.Accumulated100ns != 0 || next.Revision != 0 || next.Recovery != new SessionRecovery(0, null) ||
            next.IsTerminal && next.AwaitingRecordingMinimum)
            throw new SessionConflictException();
    }

    // A replay of a committed revision is a no-op. A conflicting edit to that
    // same revision is rejected even when the process still owns the writer.
    private bool ShouldWrite(NativeSession? previous, NativeSession next, bool recover, long? expectedRevision)
    {
        if (previous == null || !previous.SameLaunch(next) ||
            previous.StartedAtUtc != null && previous.StartedAtUtc != next.StartedAtUtc)
            throw new SessionConflictException();

        bool sameWriter = previous.WriterOwner == next.WriterOwner;
        if (previous == next || sameWriter && next.Revision < previous.Revision) return false;
        if (previous.IsTerminal || sameWriter && next.Revision == previous.Revision)
            throw new SessionConflictException();

        if (recover)
        {
            // Recovery transfers ownership without adding time. A given writer
            // may update the recovery receipt only on its first attempt.
            if (previous.Revision != expectedRevision || next.Revision != previous.Revision + 1 ||
                next.Accumulated100ns != previous.Accumulated100ns || next.UserPaused != previous.UserPaused ||
                next.Recovery.Count < previous.Recovery.Count || next.Recovery.Count > previous.Recovery.Count + 1 ||
                next.Recovery != previous.Recovery &&
                    (previous.Recovery.LastAttemptId == epoch || next.Recovery.LastAttemptId != epoch))
                throw new SessionConflictException();
        }
        else if (!sameWriter || next.Recovery != previous.Recovery)
            throw new SessionConflictException();

        if (next.Accumulated100ns < previous.Accumulated100ns ||
            next.AwaitingRecordingMinimum != previous.StillAwaitingMinimum(next.Accumulated100ns))
            throw new SessionConflictException();
        return true;
    }

    private static LibraryEntry ApplyCheckpoint(LibraryEntry game, PlaySession? previous, PlaySession current)
    {
        bool countedBefore = previous?.IsRecorded() == true;
        bool countedNow = current.IsRecorded();
        long delta = checked((countedNow ? current.Seconds : 0) - (countedBefore ? previous!.Seconds : 0));
        var lastPlayed = game.LastPlayedAt;
        if (countedNow && string.CompareOrdinal(current.StartedAt, lastPlayed) > 0)
            lastPlayed = current.StartedAt;

        return game with
        {
            Sessions = previous == null ? game.Sessions.Add(current) : game.Sessions.Replace(previous, current),
            TotalPlaySeconds = checked(game.TotalPlaySeconds + delta),
            PlayCount = checked(game.PlayCount + (countedNow && !countedBefore ? 1 : 0)),
            LastPlayedAt = lastPlayed
        };
    }

    private void ProtectSessionBindings(ImmutableArray<LibraryEntry> before, ImmutableArray<LibraryEntry> after,
        string? forceNewGeneration)
    {
        for (int index = 0; index < before.Length; index++)
        {
            var e = before[index];
            if (forceNewGeneration != e.Id && index < after.Length && ReferenceEquals(e, after[index]))
                continue;
            var pending = pendingLaunch?.Game.GameId == e.Id ? pendingLaunch.Installation.Id : null;
            if (e.Sessions.IsEmpty && pending is null) continue;
            var bindings = e.Sessions.Where(s => s.Native is { IsTerminal: false })
                .Select(s => s.Native!.InstallationId).ToHashSet();
            if (pending is not null) bindings.Add(pending);
            if (bindings.Count == 0) continue;
            var next = after.FirstOrDefault(g => g.Id == e.Id);
            if (next is null || forceNewGeneration == e.Id || bindings.Any(id =>
                e.Installations.FirstOrDefault(i => i.Id == id) != next.Installations.FirstOrDefault(i => i.Id == id))
                || !SameInstallationIds(e.Installations, next.Installations))
                throw new SessionConflictException(UiText.Get("请先处理此游戏的活动会话，再删除、合并或更换安装。"));
        }
    }

    internal Task<CommitResult<bool>> InvalidateSessionRecoveryAsync(SessionReason reason) =>
        Mutate(games => (games.Select(e => ClosedHistory(e, reason, epoch)).ToImmutableArray(), true), default);

    private static ImmutableArray<LibraryEntry> PortableEntries(ImmutableArray<LibraryEntry> games) =>
        [.. games.Select(PortableSessionHistory)];

    private static LibraryEntry PortableSessionHistory(LibraryEntry entry) =>
        ClosedHistory(entry, SessionReason.ImportedSnapshot, null);

    // Only an in-place recovery changes writer and revision. Neither path may leak
    // a live recovery token or make a short, still-private checkpoint count as play.
    private static LibraryEntry ClosedHistory(LibraryEntry entry, SessionReason reason, Guid? owner)
    {
        var history = entry.RecordedSessions;
        if (entry.HasOpenSession())
            history = [.. history.Select(s => s.Native is { IsTerminal: false } n
                ? (n with { WriterOwner = owner ?? n.WriterOwner, Revision = owner is null
                    ? n.Revision
                    : n.Revision + 1,
                    Lifecycle = SessionLifecycle.Incomplete, Reason = reason, EndedAtUtc = null, RecoveryToken = null })
                        .Project(s.Id) : s)];
        return history == entry.Sessions ? entry : entry with { Sessions = history };
    }
}
