using System.Threading.Channels;

namespace TheOrder.Application;

// Commands from the launch monitor, UI, power events and polling share a single
// reader. Only that reader mutates the active session. The gate serializes
// admission and shutdown; it is never held while waiting for a disk write.
public sealed class SessionEngine : IAsyncDisposable
{
    private readonly TransactionalLibrary library;
    private readonly IGameProcessPlatform platform;
    private readonly ISessionClock clock;
    private readonly SessionResumption recovery;
    private readonly ISessionPowerEvents? power;
    private readonly bool requireRecordingMinimum;
    private readonly GameLaunchService launch;
    private readonly IDisposable engineLease;

    private readonly record struct Command(Func<Task>? Work, TaskCompletionSource? Completion = null);

    private readonly Channel<Command> commands = Channel.CreateBounded<Command>(new BoundedChannelOptions(256)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait
    });
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task worker, polling;
    private readonly object gate = new();
    private Task? initialization, disposal;
    private Task<LaunchStatus>? launching;
    private bool closing, disposed;
    private int pendingPower = -1, announcedPower;
    private ActiveSession? active;
    private SessionEngineSnapshot snapshot = new(null, SessionTracking.Unknown, SessionTiming.Stopped,
        false, 0, null, null);

    public SessionEngineSnapshot Snapshot => Volatile.Read(ref snapshot);
    public LaunchStatus LaunchStatus => launch.Status;

    public SessionEngine(TransactionalLibrary library, IFilesystemIdentity filesystem, IGameProcessPlatform platform,
        ILaunchPositionStore positions, ISessionClock clock, ISessionRecoveryTokens tokens,
        ISessionPowerEvents? power = null, bool autoPoll = true, LaunchTrackingOptions? launchOptions = null,
        LaunchPolicy? launchPolicy = null,
        bool requireRecordingMinimum = false)
    {
        this.library = library;
        this.platform = platform;
        this.clock = clock;
        recovery = new(library, filesystem, platform, tokens);
        this.power = power;
        this.requireRecordingMinimum = requireRecordingMinimum;
        engineLease = library.AcquireSessionEngine();
        launch = new(library, filesystem, platform, positions, launchOptions, launchPolicy);
        worker = Task.Run(ConsumeAsync);
        launch.ProcessChanged += ProcessChanged;
        if (power is not null) power.SuspendedChanged += PowerChanged;
        polling = autoPoll ? Task.Run(PollAsync) : Task.CompletedTask;
    }

    public Task InitializeAsync()
    {
        lock (gate)
        {
            if (initialization is null || initialization.IsFaulted || initialization.IsCanceled)
                initialization = Submit(RecoverCoreAsync);
            return initialization;
        }
    }

    public Task<LaunchPreparation> PrepareAsync(LaunchRequest request, CancellationToken cancellation = default)
        => launch.PrepareAsync(request, cancellation);

    public Task ConfirmPositionAsync(LaunchSnapshot reviewed, CancellationToken cancellation = default) =>
        launch.ConfirmPositionAsync(reviewed, cancellation);

    public async Task<LaunchStatus> LaunchAsync(LaunchRequest request, CancellationToken cancellation = default)
    {
        await InitializeAsync().ConfigureAwait(false);
        Task<LaunchStatus> task;
        lock (gate)
        {
            if (closing || disposed) return launch.Status with { Outcome = LaunchOutcome.Closed };
            if (launching is { IsCompleted: false })
                return launch.Status with { Outcome = LaunchOutcome.AlreadyLaunching };
            if (Snapshot.Session?.Native is { IsTerminal: false })
                return launch.Status with
                {
                    Outcome = LaunchOutcome.AlreadyRunning,
                    Message = UiText.Get("已有自有会话待处理。")
                };
            task = launching = Task.Run(() => LaunchWithRecoveredOccupancyAsync(request, cancellation));
        }
        return await task.ConfigureAwait(false);
    }

    private async Task<LaunchStatus> LaunchWithRecoveredOccupancyAsync(LaunchRequest request,
        CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested)
            return launch.Status with { Outcome = LaunchOutcome.Cancelled };
        var presence = recovery.RecheckReservation();
        if (presence != ProcessPresence.Inactive)
            return launch.Status with
            {
                Outcome = LaunchOutcome.AlreadyRunning,
                Message = presence == ProcessPresence.Active
                    ? UiText.Get("原恢复游戏仍在运行；停止观察不会释放启动占用。")
                    : UiText.Get("无法确认原恢复游戏已结束，未启动另一个游戏；可稍后重试。")
            };

        var result = await launch.LaunchAsync(request, cancellation).ConfigureAwait(false);
        // Admission lasts until the writer has observed this creation. A failed
        // event subscriber cannot undo OS creation, so reconcile its receipt too.
        if (result.ProcessCreated)
            await Submit(() => HandleStatusAsync(result)).ConfigureAwait(false);
        return result;
    }

    public Task DrainAsync() => Submit(() => Task.CompletedTask);

    // Windows may cancel shutdown after QUERYENDSESSION. Reopen the same invocation only
    // from exit preparation, preserving pause/count/duration and establishing a fresh baseline.
    public async Task CancelExitPreparationAsync()
    {
        await Submit(async () =>
        {
            if (active is { Native.Lifecycle: SessionLifecycle.RecoveryPending } session)
                await session.ReopenAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);
        lock (gate)
        {
            if (!disposed && disposal is null) closing = false;
        }
    }

    internal Task ObserveFactAsync(ProcessEvent fact) => Submit(() => HandleFactAsync(fact));

    internal Task ObserveLaunchStatusAsync(LaunchStatus value) => Submit(() => HandleStatusAsync(value));

    public Task SampleAsync() => Submit(SampleCoreAsync);

    public Task CheckpointAsync() => Submit(() => active?.SaveAsync() ?? Task.CompletedTask);

    public Task PauseAsync() => Submit(() => active?.PauseAsync() ?? Task.CompletedTask);

    public Task ResumeAsync() => Submit(() => active?.ResumeAsync(recovery) ?? Task.CompletedTask);

    public Task SuspendAsync() => Submit(() => HandlePowerAsync(true));
    public Task ResumeFromSuspendAsync() => Submit(() => HandlePowerAsync(false));

    public Task StopObservingAsync() => Submit(async () =>
    {
        if (active is not { Native.IsTerminal: false } session) return;
        session.Finish(SessionReason.UserStoppedObservation);
        await session.SaveAsync().ConfigureAwait(false);
    });

    public Task<bool> CheckpointForExitAsync(SessionReason reason = SessionReason.ManagerExit)
        => CheckpointForExitAsync(reason, stopTiming: false);

    internal async Task<bool> CheckpointForExitAsync(SessionReason reason, bool stopTiming)
    {
        if (reason is not (SessionReason.ManagerExit or SessionReason.SystemShutdown))
            throw new ArgumentOutOfRangeException(nameof(reason));
        Task<LaunchStatus>? pending;
        lock (gate)
        {
            closing = true;
            pending = launching;
        }
        bool saved = false;
        try
        {
            if (pending is not null) await pending.ConfigureAwait(false);
            // This command runs behind all prior launch facts on the single reader.
            await Submit(async () =>
            {
                if (stopTiming) await SampleCoreAsync().ConfigureAwait(false);
                if (active is not { } session) return;
                await session.PrepareExitAsync(reason, stopTiming).ConfigureAwait(false);
            }).ConfigureAwait(false);
            return saved = Snapshot.Error is null;
        }
        finally
        {
            if (!saved)
                lock (gate)
                {
                    if (disposal is null) closing = false;
                }
        }
    }

    private async Task Submit(Func<Task> work)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await commands.Writer.WriteAsync(new(work, completion)).ConfigureAwait(false);
        await completion.Task.ConfigureAwait(false);
    }

    private void ProcessChanged(LaunchStatus status, ProcessEvent fact)
    {
        // One item binds the event to its own status, even when the monitor
        // publishes the next process generation before this command runs.
        async Task Apply()
        {
            await HandleStatusAsync(status).ConfigureAwait(false);
            if (fact.Kind != ProcessEventKind.ProcessStarted)
                await HandleFactAsync(fact).ConfigureAwait(false);
        }
        // The background publisher may wait for capacity. Critical facts cannot be dropped.
        try
        {
            commands.Writer.WriteAsync(new(Apply)).AsTask().GetAwaiter().GetResult();
        }
        catch (ChannelClosedException) { }
    }

    private void PowerChanged(bool suspended)
    {
        if (Interlocked.Exchange(ref announcedPower, suspended ? 1 : 0) == (suspended ? 1 : 0))
            return;
        clock.Discontinuity();
        Interlocked.Exchange(ref pendingPower, suspended ? 1 : 0);
        commands.Writer
            .TryWrite(default); // Coalesced flag survives a full queue; native callback never waits for disk.
    }

    private async Task ConsumeAsync()
    {
        await foreach (var (work, completion) in commands.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            // A wake-up can overtake queued work. Its failure must never consume
            // that command, strand its caller or discard a process-exit fact.
            int changed = Interlocked.Exchange(ref pendingPower, -1);
            if (changed >= 0)
            {
                try
                {
                    await HandlePowerAsync(changed == 1).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    ReportFailure(e);
                }
                Publish();
            }
            if (work is null) continue;
            Exception? error = null;
            try
            {
                await work().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                ReportFailure(e);
                error = e;
            }
            Publish();
            if (error is null)
                completion?.SetResult();
            else completion?.SetException(error);
        }
    }

    private async Task PollAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(lifetime.Token).ConfigureAwait(false))
                try
                {
                    await SampleAsync().ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or InvalidOperationException or
                    System.Runtime.InteropServices.ExternalException
                    or EntryPointNotFoundException or DllNotFoundException)
                { /* The command already exposed/froze the failure. */ }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (ChannelClosedException) { }
    }

    private void Publish()
    {
        if (active is { } session) Volatile.Write(ref snapshot, session.Snapshot());
    }

    private void ReportFailure(Exception e)
    {
        if (active is { } session)
        {
            session.Block(UiText.Format($"会话未能保存或验证：{e.GetType().Name}。可重试；游戏不会被关闭。"));
        }
        else
            Volatile.Write(ref snapshot, snapshot with { Error = UiText.Format($"会话核心不可用：{e.GetType().Name}。") });
    }

    private async Task HandleStatusAsync(LaunchStatus status)
    {
        if (!status.ProcessCreated || status.Snapshot is not { } origin) return;
        if (active?.Id == origin.OperationId.ToString()) return;
        if (active is { Native.IsTerminal: false })
            throw new SessionConflictException(UiText.Get("不允许第二个 owned Session。"));
        active?.Dispose();
        var record = new NativeSession(1, origin.Game.GameId, origin.Installation.Id,
            ActiveSession.CreationUtc(status.Initial), ActiveSession.Utc(clock), null, null,
            0, SessionLifecycle.Open, null, false, 0, library.SessionWriterOwner, new(0, null), null)
        {
            AwaitingRecordingMinimum = requireRecordingMinimum
        };
        var session = active = new(library, platform, clock, origin,
            origin.OperationId.ToString(), record, status.Current);
        recovery.Bind(session);
        await session.SaveAsync().ConfigureAwait(false);
    }

    private async Task HandleFactAsync(ProcessEvent fact)
    {
        if (active is not { } session || session.Id != fact.OperationId.ToString() || session.Native.IsTerminal)
            return;
        switch (fact.Kind)
        {
            case ProcessEventKind.ProcessStarted:
                return; // The bound status admits this launch.

            case ProcessEventKind.ProcessTrackingAttached:
                if (!session.Attach(fact.Current, recovery)) return;
                break;

            case ProcessEventKind.ProcessHandoff:
                if (fact.Current is null || fact.Current == session.Current || fact.Previous != session.Current) return;
                session.Handoff(fact.Current);
                recovery.Bind(session);
                break;

            case ProcessEventKind.TrackingLimited:
                session.LimitTracking();
                await session.SampleAsync(recovery).ConfigureAwait(false);
                // Sampling may have finalized the session. Keep its cutoff fixed even if the save failed.
                if (session.Native.IsTerminal) return;
                break;

            case ProcessEventKind.Detached:
                session.Detach();
                break;

            case ProcessEventKind.ProcessExited:
                if (fact.Current != session.Current || fact.Current is null) return;
                if (fact.ExitOccurredAtUtc is { } exit && fact.OccurredAtUtc == exit)
                    session.Finish(SessionReason.ExitConfirmed, exit);
                else
                    session.LoseTracking();
                break;
        }
        await session.SaveAsync().ConfigureAwait(false);
    }

    private Task SampleCoreAsync() => active?.SampleAsync(recovery) ?? Task.CompletedTask;

    private Task HandlePowerAsync(bool suspended) =>
        active?.PowerChangedAsync(suspended, recovery) ?? Task.CompletedTask;

    private async Task RecoverCoreAsync()
    {
        var baseline = library.Snapshot;
        if (baseline.Access != LibraryAccess.ValidWritable)
            throw new LibraryReadOnlyException(baseline.ReadOnlyReason!);
        if (active is null) Volatile.Write(ref snapshot, snapshot with { Error = null });
        active = await recovery.RestoreAsync(baseline, clock).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        lock (gate) return new(disposal ??= DisposeCoreAsync());
    }

    private async Task DisposeCoreAsync()
    {
        Task<LaunchStatus>? pending;
        lock (gate)
        {
            closing = true;
            pending = launching;
        }
        if (pending is not null) await pending.ConfigureAwait(false);
        lifetime.Cancel();
        await polling.ConfigureAwait(false);
        if (power is not null) power.SuspendedChanged -= PowerChanged;
        // Resource disposal itself is not a successful graceful-exit checkpoint.
        launch.ProcessChanged -= ProcessChanged;
        await launch.DisposeAsync().ConfigureAwait(false);
        commands.Writer.TryComplete();
        await worker.ConfigureAwait(false);
        active?.Dispose();
        lifetime.Dispose();
        engineLease.Dispose();
        lock (gate) disposed = true;
    }
}
