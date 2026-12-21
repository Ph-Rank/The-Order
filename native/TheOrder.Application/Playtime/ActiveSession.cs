namespace TheOrder.Application;

// One running game, exclusively accessed on SessionEngine's command queue.
// Native is the working record; Durable is the last acknowledged write. A
// failed checkpoint must never advance the revision used by the next attempt.
internal sealed class ActiveSession : IDisposable
{
    private readonly TransactionalLibrary library;
    private readonly IGameProcessPlatform platform;
    private readonly ISessionClock clock;
    private IObservedProcess? observed;
    private SessionClockStamp? handoffStart;

    internal LaunchSnapshot Launch { get; }
    internal string Id { get; }
    internal ProcessIdentity? Current { get; private set; }
    internal NativeSession Native { get; private set; }
    private PlaySession? Durable { get; set; }
    private readonly SessionAccumulator time;
    private SessionTracking tracking;
    private SessionTiming timing = SessionTiming.Unverified;
    private bool fullMonitor;
    private bool suspended;
    private bool installationUnverified;
    private string? error;

    private SessionTracking Scope => fullMonitor ? SessionTracking.LaunchScope : SessionTracking.CurrentProcessOnly;

    internal ActiveSession(TransactionalLibrary library, IGameProcessPlatform platform, ISessionClock clock,
        LaunchSnapshot launch, string id, NativeSession native,
        ProcessIdentity? current, PlaySession? durable = null, IObservedProcess? observed = null)
    {
        native.Validate();
        this.library = library;
        this.platform = platform;
        this.clock = clock;
        Launch = launch;
        Id = id;
        Native = native;
        Current = current;
        time = new(native.Accumulated100ns);
        Durable = durable;
        this.observed = observed;
        fullMonitor = durable is null;
        tracking = Scope;
    }

    internal SessionEngineSnapshot Snapshot()
    {
        var record = ReferenceEquals(Durable?.Native, Native) ? Durable : Native.Project(Id);
        return new(record, tracking, timing, Durable is not null, time.Durable, Current, error);
    }

    private void Update(NativeSession next)
    {
        next.Validate();
        Native = next;
    }

    private ProcessObservation Query()
    {
        if (Current is null) return new(null, ProcessTrackingState.Unknown);
        try
        {
            observed ??= platform.Attach(Current);
            if (observed is null)
            {
                var presence = platform.RevalidateExternal(Current);
                return new(null, presence == ProcessPresence.Inactive
                    ? ProcessTrackingState.Exited : ProcessTrackingState.Unknown);
            }

            var status = observed.Query();
            return status.Identity == Current ? status : new(status.Identity, ProcessTrackingState.Exited);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return new(null, ProcessTrackingState.Unknown);
        }
    }

    internal void ReplaceRecoveryToken(string? value) => Update(Native with { RecoveryToken = value });

    internal bool Attach(ProcessIdentity? initial, SessionResumption recovery)
    {
        if (Current is null && initial is not null)
        {
            Current = initial;
            Update(Native with { StartedAtUtc = CreationUtc(initial) });
            recovery.Bind(this);
        }
        else if (initial != Current) return false;
        tracking = SessionTracking.LaunchScope;
        return true;
    }

    internal void Handoff(ProcessIdentity successor)
    {
        ReleaseProcess();
        Current = successor;
        var bridge = handoffStart ?? time.Baseline;
        time.Freeze();
        handoffStart = null;
        var before = clock.Read();
        var status = Query();
        var after = clock.Read();
        if (bridge is { } from && !Native.UserPaused && !suspended && error is null &&
            status.IsRunning() && Durable is not null)
            time.Bridge(from, before, after);
    }

    internal void LimitTracking()
    {
        fullMonitor = false;
        tracking = Current is null ? SessionTracking.Unknown : SessionTracking.CurrentProcessOnly;
        Freeze();
    }

    internal void LoseTracking()
    {
        Freeze();
        tracking = SessionTracking.Unknown;
    }

    internal void Detach()
    {
        fullMonitor = false;
        tracking = SessionTracking.Detached;
        Freeze();
        if (Native.Lifecycle != SessionLifecycle.RecoveryPending)
            PrepareRecovery(SessionReason.ObserverDetached);
        ReleaseProcess();
    }

    internal Task ReopenAsync()
    {
        Freeze();
        Update(Native with { Lifecycle = SessionLifecycle.Open, Reason = null });
        tracking = Scope;
        return SaveAsync();
    }

    internal Task PauseAsync()
    {
        if (Native.IsTerminal || Native.UserPaused) return Task.CompletedTask;
        Freeze();
        Update(Native with { UserPaused = true });
        return SaveAsync();
    }

    internal async Task ResumeAsync(SessionResumption recovery)
    {
        if (Native.IsTerminal || !Native.UserPaused) return;
        Freeze();
        installationUnverified = !recovery.ValidateInstallation(Launch);
        if (!installationUnverified && Query().IsRunning())
            Update(Native with { UserPaused = false });
        await SampleAsync(recovery).ConfigureAwait(false);
        await SaveAsync().ConfigureAwait(false);
    }

    internal async Task PowerChangedAsync(bool isSuspended, SessionResumption recovery)
    {
        if (Native.IsTerminal || suspended == isSuspended) return;
        clock.Discontinuity();
        suspended = isSuspended;
        Freeze();
        if (suspended)
            timing = SessionTiming.Suspended;
        else if (!recovery.ValidateInstallation(Launch))
            LoseInstallation();
        else
            await SampleAsync(recovery).ConfigureAwait(false);
        await SaveAsync().ConfigureAwait(false);
    }

    private void LoseInstallation()
    {
        installationUnverified = true;
        if (fullMonitor)
            timing = SessionTiming.AwaitHandoff;
        else
            Finish(SessionReason.IdentityLost);
    }

    internal async Task SampleAsync(SessionResumption recovery)
    {
        if (Native.Lifecycle != SessionLifecycle.Open || Durable is null || error is not null || suspended) return;
        if (installationUnverified)
        {
            Freeze();
            if (!recovery.ValidateInstallation(Launch))
            {
                LoseInstallation();
                if (Native.IsTerminal) await SaveAsync().ConfigureAwait(false);
                return;
            }
            installationUnverified = false;
        }

        // Only the interval between consecutive confirmed observations is counted.
        // Never count time spent querying Windows or waiting for the writer.
        var before = clock.Read();
        var observation = Query();
        var after = clock.Read();
        if (time.Baseline is { } prior && prior.SuspendEpoch != before.SuspendEpoch)
        {
            Freeze();
            installationUnverified = !recovery.ValidateInstallation(Launch);
            await SaveAsync().ConfigureAwait(false);
            if (installationUnverified || observation.State == ProcessTrackingState.Exited)
                await ProcessGoneAsync().ConfigureAwait(false);
            return;
        }

        if (observation.State == ProcessTrackingState.Exited)
        {
            await ProcessGoneAsync().ConfigureAwait(false);
            return;
        }
        if (!observation.IsRunning())
        {
            var changed = timing != SessionTiming.Unverified;
            LoseTracking();
            if (changed) await SaveAsync().ConfigureAwait(false);
            return;
        }

        tracking = Scope;
        time.Observe(before, after, !Native.UserPaused);
        timing = Native.UserPaused ? SessionTiming.Stopped
            : time.AtLimit ? SessionTiming.PersistenceBlocked : SessionTiming.Running;
        SyncDuration();
        if (time.AtCapacity)
        {
            await SaveAsync().ConfigureAwait(false);
            time.Freeze();
            timing = SessionTiming.PersistenceBlocked;
            error ??= UiText.Get("此会话已达到历史格式的时长上限，计时已冻结；原记录保留。");
        }
        else if (time.Accumulated - time.Durable >= SessionAccumulator.CheckpointTicks
            || Durable.Native!.AwaitingRecordingMinimum && !Native.AwaitingRecordingMinimum)
            await SaveAsync().ConfigureAwait(false);
    }

    private async Task ProcessGoneAsync()
    {
        if (!fullMonitor)
        {
            Finish(Native.Recovery.Count > 0 ? SessionReason.RecoveredProcessEnded : SessionReason.ProcessGone);
            await SaveAsync().ConfigureAwait(false);
            return;
        }

        // Only the launch monitor can prove a handoff. Keep the last baseline
        // across this checkpoint but discard it on a pause or uncertainty.
        handoffStart ??= time.Baseline;
        time.Freeze();
        if (timing == SessionTiming.AwaitHandoff) return;
        timing = SessionTiming.AwaitHandoff;
        await SaveAsync().ConfigureAwait(false);
        if (error is null) timing = SessionTiming.AwaitHandoff;
    }

    private void Freeze()
    {
        time.Freeze();
        handoffStart = null;
        timing = SessionTiming.Unverified;
        if (!Native.IsTerminal) Update(Native with { AccountingCutoffAtUtc = Utc(clock) });
    }

    private void SyncDuration() => Update(Native with
    {
        Accumulated100ns = time.Accumulated,
        AccountingCutoffAtUtc = Utc(clock),
        AwaitingRecordingMinimum = Native.StillAwaitingMinimum(time.Accumulated)
    });

    internal Task PrepareExitAsync(SessionReason reason, bool stopTiming)
    {
        if (!Native.IsTerminal)
        {
            tracking = SessionTracking.Detached;
            if (stopTiming)
                Finish(reason);
            else
            {
                Freeze();
                PrepareRecovery(reason);
            }
        }
        return SaveAsync();
    }

    private void PrepareRecovery(SessionReason reason)
    {
        SyncDuration();
        Update(Native with
        {
            Lifecycle = Native.RecoveryToken is null ? SessionLifecycle.Incomplete : SessionLifecycle.RecoveryPending,
            Reason = Native.RecoveryToken is null ? SessionReason.RecoveryUnavailable : reason
        });
    }

    internal void Finish(SessionReason reason, DateTimeOffset? confirmedExit = null)
    {
        Freeze();
        SyncDuration();
        Update(Native with
        {
            Lifecycle = confirmedExit is null ? SessionLifecycle.Incomplete : SessionLifecycle.Completed,
            Reason = reason,
            EndedAtUtc = confirmedExit,
            RecoveryToken = null
        });
        timing = SessionTiming.Stopped;
        ReleaseProcess();
    }

    internal async Task SaveAsync()
    {
        if (Native.IsTerminal && Native == Durable?.Native)
        {
            error = null;
            return;
        }

        // Final cutoff and exit time survive retries. Never extrapolate across a blocked writer.
        if (!Native.IsTerminal) SyncDuration();
        time.Freeze();
        var next = Native with
        {
            Revision = Durable is null ? 0 : checked(Durable.Native!.Revision + 1),
            RecoveryToken = Native.IsTerminal ? null : Native.RecoveryToken
        };

        try
        {
            var saved = next.Project(Id);
            if (Durable is null && next.IsTerminal && next.AwaitingRecordingMinimum)
                await library.ReleaseUnrecordedLaunchAsync(Launch).ConfigureAwait(false);
            else
                saved = (await library.CommitSessionAsync(Launch.Game, saved, create: Durable is null)
                    .ConfigureAwait(false)).Value;

            Native = saved.Native!;
            Durable = saved;
            time.Acknowledge(Native.Accumulated100ns);
            error = null;
            if (Native.IsTerminal) timing = SessionTiming.Stopped;
            else if (!suspended) timing = Native.UserPaused ? SessionTiming.Stopped : SessionTiming.Unverified;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
            InvalidOperationException or OverflowException)
        {
            Block(UiText.Format($"游戏状态保留，记录未保存（{e.GetType().Name}）；请重试。"));
        }
    }

    internal void Block(string message)
    {
        Freeze();
        timing = SessionTiming.PersistenceBlocked;
        error = message;
    }

    private void ReleaseProcess()
    {
        observed?.Dispose();
        observed = null;
    }

    public void Dispose() => ReleaseProcess();

    internal static DateTimeOffset Utc(ISessionClock clock)
    {
        try { return clock.Read().Utc; }
        catch { return DateTimeOffset.UtcNow; }
    }

    internal static DateTimeOffset? CreationUtc(ProcessIdentity? identity)
    {
        try { return identity is null ? null : DateTimeOffset.FromFileTime(identity.CreationFileTime); }
        catch (ArgumentOutOfRangeException) { return null; }
    }
}
