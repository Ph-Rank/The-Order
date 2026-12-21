using System.Diagnostics;

namespace TheOrder.Application;

public sealed record LaunchTrackingOptions
{
    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan RunningPollInterval { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan InitialTreeWindow { get; init; } = TimeSpan.FromSeconds(12);
    public TimeSpan HandoffWindow { get; init; } = TimeSpan.FromSeconds(6);
    public TimeSpan CandidateSettle { get; init; } = TimeSpan.FromMilliseconds(750);
    public int MaximumProcesses { get; init; } = 8192;
    public int MaximumCandidates { get; init; } = 32;
    public int MaximumTreePolls { get; init; } = 240;
}

// Single active launch admission, with no writable library/playtime dependency.
public sealed class GameLaunchService(ILaunchLibrary library, IFilesystemIdentity filesystem,
    IGameProcessPlatform platform,
    ILaunchPositionStore positions, LaunchTrackingOptions? trackingOptions = null, LaunchPolicy? policy = null)
    : ILaunchCommands, IAsyncDisposable
{
    private readonly object gate = new();
    private readonly SemaphoreSlim positionGate = new(1, 1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly LaunchTrackingOptions options = trackingOptions ?? new();
    private readonly LaunchPolicy effectivePolicy = policy ?? new();
    private Task? startTask, monitorTask;
    private bool starting, closing;
    private Reservation? reservation;

    // No reservation permits a new game. A reservation without a handle means
    // creation succeeded but its lifetime is unknown, so admission stays closed.
    private sealed record Reservation(IProcessLifetimeScope? Scope = null,
        ImmutableArray<ProcessIdentity> External = default);

    private long generation;
    private LaunchStatus status = new(LaunchOutcome.Ready, ProcessTrackingState.None, null, null,
        null, UiText.Get("尚未启动。"));

    public LaunchStatus Status => Volatile.Read(ref status);
    public event Action<LaunchStatus, ProcessEvent>? ProcessChanged;

    private void Publish(LaunchStatus value, ProcessEventKind? kind = null, ProcessIdentity? previous = null)
    {
        Volatile.Write(ref status, value);
        // Observers cannot turn a successful OS creation into a launch failure.
        if (kind is null || value.Snapshot is null) return;
        var occurred = kind == ProcessEventKind.ProcessStarted &&
            value.Current is { } started ? FileTime(started.CreationFileTime)
            : kind == ProcessEventKind.ProcessExited ? value.ExitOccurredAtUtc : null;
        var notification = new ProcessEvent(kind.Value, value.Snapshot.OperationId, previous,
            value.Current, DateTimeOffset.UtcNow, occurred,
            kind == ProcessEventKind.ProcessExited ? value.ExitOccurredAtUtc : null);
        foreach (Action<LaunchStatus, ProcessEvent> listener in ProcessChanged?.GetInvocationList() ?? [])
            try
            {
                listener(value, notification);
            }
            catch { }
    }

    public async Task<LaunchPreparation> PrepareAsync(LaunchRequest request, CancellationToken cancellation = default)
    {
        var (gameId, explicitInstallation, suppressLegacyScaling) = request;
        try
        {
            var entry = await library.CaptureLaunchAsync(gameId, cancellation).ConfigureAwait(false);
            var installation = LaunchSelection.Select(entry, explicitInstallation);
            if (installation is null)
                return new(LaunchOutcome.InstallationMissing, null, UiText.Get("请选择首选或明确的本地安装。"));
            var (resolved, revision) = effectivePolicy.Resolve(installation, suppressLegacyScaling);
            if (resolved.Executable is null)
                return new(LaunchOutcome.ExecutableMissing, null,
                    UiText.Get("点击启动，从本安装目录选择 exe、cmd 或 bat；选择后会记住启动位置。"));
            var snapshot = await Task.Run(
                () => Inspect(entry, resolved, suppressLegacyScaling, revision, cancellation),
                cancellation).ConfigureAwait(false);

            using var positionGateLease = await SemaphoreLease.EnterAsync(positionGate,
                cancellation).ConfigureAwait(false);
            var saved = (await positions.ReadAsync(cancellation).ConfigureAwait(false))
                .FirstOrDefault(p => p.GameId == gameId && p.InstallationId == installation.Id);
            if (saved is null)
                return new(LaunchOutcome.PositionReviewRequired, snapshot,
                    UiText.Get("首次使用此安装，请核对 exe 和工作目录后确认启动位置。"));
            return LaunchSelection.Matches(saved, snapshot)
                ? new(LaunchOutcome.Ready, snapshot, UiText.Get("启动位置已核对。"))
                : new(LaunchOutcome.StaleInstallation, snapshot, UiText.Get("安装目标与本机核对记录不同，未允许启动。请重新核对位置。"));
        }
        catch (LaunchValidationException error)
        {
            return new(error.Outcome, null, error.Message);
        }
        catch (OperationCanceledException)
        {
            return new(LaunchOutcome.Cancelled, null, UiText.Get("启动准备已取消。"));
        }
        catch (Exception error) when (error is IOException or InvalidDataException or
            UnauthorizedAccessException or InvalidOperationException)
        {
            return new(LaunchOutcome.StaleInstallation, null, UiText.Get("启动位置未能安全核对，未执行程序。请检查安装和本机核对记录。"));
        }
    }

    private LaunchSnapshot Inspect(LaunchEntry entry, Installation installation, bool suppressLegacyScaling,
        long revision, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        var folder = Require(installation.Folder, true, LaunchOutcome.InstallationMissing);
        var executable = Require(installation.Executable!, false, LaunchOutcome.ExecutableMissing);
        if (!LaunchSelection.ValidExecutable(folder, executable))
            throw new LaunchValidationException(LaunchOutcome.StaleInstallation,
                UiText.Get("启动文件不属于已选择的安装目录。"));

        var cwd = LaunchSelection.WorkingDirectory(installation);
        var working = Require(cwd, true, LaunchOutcome.WorkingDirectoryInvalid);
        if (!LaunchSelection.ValidWorkingDirectory(folder, working))
            throw new LaunchValidationException(LaunchOutcome.WorkingDirectoryInvalid,
                UiText.Get("工作目录必须位于安装目录内，不会自动更换目录。"));
        if (!LaunchSelection.ValidArguments(installation.Arguments))
            throw new LaunchValidationException(LaunchOutcome.LaunchFailed, UiText.Get("启动参数无效，请检查参数数组。"));

        var tools = installation.Compatibility;
        if (tools?.ConflictsWithSteam(installation.SteamAppId) == true)
            throw new LaunchValidationException(LaunchOutcome.LaunchFailed, "Steam 专用启动不能与转区、管理员或 DPI 辅助同时启用。");
        if (tools?.ConflictsWithDpi() == true)
            throw new LaunchValidationException(LaunchOutcome.LaunchFailed, "管理员启动与进程内 DPI 辅助不能同时启用，请选择其中一项。");
        if (tools?.LocaleEmulator is not null &&
            (!Path.GetExtension(installation.Executable!).Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
             working.Identity != Require(Path.GetDirectoryName(installation.Executable!)!, true,
                 LaunchOutcome.WorkingDirectoryInvalid).Identity))
            throw new LaunchValidationException(LaunchOutcome.LaunchFailed,
                "Locale Emulator 需要 exe，且工作目录须为该 exe 所在目录。");

        return new(Guid.NewGuid(), Interlocked.Increment(ref generation), entry.Identity, installation,
            entry.Preferred, folder, executable, working, installation.WorkingDirectory is not null)
        {
            LocaleTool = InspectTool(tools?.LocaleEmulator, LaunchCompatibility.EmulatorExecutable),
            ScalingTool = suppressLegacyScaling ? null : InspectTool(tools?.ScalingTool, LaunchCompatibility.ScalerExecutable),
            PolicyRevision = revision,
            SuppressLegacyScaling = suppressLegacyScaling
        };
    }

    private PathObservation? InspectTool(string? path, string name)
    {
        if (path is null) return null;
        var tool = Require(path, false, LaunchOutcome.ExecutableMissing);
        if (tool.ViaReparsePoint || !Path.GetFileName(path).Equals(name, StringComparison.OrdinalIgnoreCase))
            throw new LaunchValidationException(LaunchOutcome.LaunchFailed, "启动辅助工具路径无效，请重新选择。");
        return tool;
    }

    private PathObservation Require(string path, bool directory, LaunchOutcome missing)
    {
        var probe = filesystem.Inspect(path, directory);
        if (!probe.IsValid)
        {
            var message = probe.Status == PreflightStatus.NotFound ? missing switch
            {
                LaunchOutcome.ExecutableMissing => UiText.Get("启动文件不存在，请在安装设置中重新选择 exe。"),
                LaunchOutcome.WorkingDirectoryInvalid => UiText.Get("工作目录不存在，未启动程序，也不会自动更换目录。"),
                _ => UiText.Get("安装目录不存在，请检查本地安装位置。")
            } : probe.Message;
            throw new LaunchValidationException(probe.Status == PreflightStatus.AccessDenied
                ? LaunchOutcome.AccessDenied
                : missing, message);
        }
        return probe.Observation!;
    }

    public async Task ConfirmPositionAsync(LaunchSnapshot reviewed, CancellationToken cancellation = default)
    {
        using var positionGateLease = await SemaphoreLease.EnterAsync(positionGate, cancellation).ConfigureAwait(false);
        await library.WithLaunchAdmissionAsync(reviewed, () =>
        {
            if (reviewed.PolicyRevision is { } revision) effectivePolicy.Admit(revision, () => true);
            filesystem.Revalidate(reviewed.Folder);
            filesystem.Revalidate(reviewed.Executable);
            filesystem.Revalidate(reviewed.WorkingDirectory);
            if (reviewed.LocaleTool is not null) filesystem.Revalidate(reviewed.LocaleTool);
            if (reviewed.ScalingTool is not null) filesystem.Revalidate(reviewed.ScalingTool);
            return true;
        }, cancellation).ConfigureAwait(false);
        var existing = await positions.ReadAsync(cancellation).ConfigureAwait(false);
        var next = existing.Where(p => p.GameId != reviewed.Game.GameId || p.InstallationId != reviewed.Installation.Id)
            .Append(LaunchSelection.Position(reviewed)).ToImmutableArray();
        await positions.WriteAsync(next, cancellation).ConfigureAwait(false);
    }

    public Task<LaunchStatus> LaunchAsync(LaunchRequest request, CancellationToken cancellation = default)
    {
        lock (gate)
        {
            if (closing)
                return Task.FromResult(Status with
                {
                    Outcome = LaunchOutcome.Closed,
                    Message = UiText.Get("管理器正在关闭。")
                });
            if (starting)
                return Task.FromResult(Status with
                {
                    Outcome = LaunchOutcome.AlreadyLaunching,
                    Message = UiText.Get("已有启动操作正在进行，没有重复启动。")
                });
            if (reservation is not null && monitorTask is { IsCompleted: false }) return Task.FromResult(Occupied());
            starting = true;
            var task = StartCoreAsync(request, cancellation);
            startTask = task;
            return task;
        }
    }

    private async Task<LaunchStatus> StartCoreAsync(LaunchRequest request, CancellationToken cancellation)
    {
        IObservedProcess? process = null;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        LaunchSnapshot? snapshot = null;
        var clock = Stopwatch.StartNew();
        try
        {
            if (reservation is { } previous)
            {
                ProcessPresence presence;
                try
                {
                    presence = await Task.Run(() => RevalidateReservation(previous), stop.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return Status with
                    {
                        Outcome = LaunchOutcome.Cancelled,
                        Message = UiText.Get("已取消本次启动请求，原进程状态未改变。")
                    };
                }
                if (presence != ProcessPresence.Inactive)
                    return Occupied(presence == ProcessPresence.Unknown);
                ReleaseReservation();
                // Releasing admission does not manufacture an exit event/session boundary.
            }
            var preparation = await PrepareAsync(request, stop.Token).ConfigureAwait(false);
            snapshot = preparation.Snapshot;
            if (preparation.Outcome != LaunchOutcome.Ready || snapshot is null)
            {
                var rejected = new LaunchStatus(preparation.Outcome, ProcessTrackingState.None,
                    snapshot, null, null, preparation.Message);
                Publish(rejected);
                return rejected;
            }
            Publish(new(LaunchOutcome.Starting, ProcessTrackingState.Attaching, snapshot, null, null,
                UiText.Get("正在启动…")));
            var existing = await Task.Run(() => platform.FindExisting(snapshot.Executable, options.MaximumProcesses),
                stop.Token).ConfigureAwait(false);
            if (!existing.IsEmpty)
            {
                var already = new LaunchStatus(LaunchOutcome.AlreadyRunning, ProcessTrackingState.RunningLimited,
                    snapshot, existing[0], existing[0], UiText.Get("同一启动文件已有进程运行，没有再次启动；跨重启会话恢复尚未启用。"));
                lock (gate) reservation = new(External: existing);
                Publish(already);
                return already;
            }
            process = await library.WithLaunchAdmissionAsync(snapshot, () =>
            {
                IObservedProcess Create()
                {
                    clock.Restart();
                    return platform.Start(snapshot, stop.Token, request.OpenGuide);
                }
                return snapshot.PolicyRevision is { } revision ? effectivePolicy.Admit(revision, Create) : Create();
            }, stop.Token).ConfigureAwait(false);
            // From here onward every failure describes successful creation with limited observation.
            var scope = process.RetainLifetimeScope();
            lock (gate) reservation = new(scope);
            var created = CreatedStatus(snapshot, process, clock);
            Publish(created, ProcessEventKind.ProcessStarted);
            var owned = process;
            process = null;
            monitorTask = Task.Run(() => MonitorAsync(owned, scope, created, cancellation));
            return created;
        }
        catch (Exception error)
        {
            if (process is not null)
            {
                lock (gate) reservation ??= new();
                process.Dispose();
                var limited = new LaunchStatus(LaunchOutcome.StartedButTrackingLimited,
                    ProcessTrackingState.Unknown, snapshot, null, null, UiText.Get("程序已创建，追踪未完成；请勿重复启动。"));
                Publish(limited, ProcessEventKind.TrackingLimited);
                return limited;
            }
            var outcome = error switch
            {
                OperationCanceledException => LaunchOutcome.Cancelled,
                LaunchValidationException validation => validation.Outcome,
                UnauthorizedAccessException => LaunchOutcome.AccessDenied,
                _ => LaunchOutcome.LaunchFailed
            };
            var failure = new LaunchStatus(outcome, ProcessTrackingState.None, snapshot, null, null,
                error is LaunchValidationException known
                ? known.Message
                : outcome == LaunchOutcome.Cancelled
                    ? UiText.Get("创建进程前已取消。")
                    : UiText.Get("未创建游戏进程，请检查启动位置、权限和运行环境。"));
            Publish(failure);
            return failure;
        }
        finally
        {
            lock (gate) starting = false;
        }
    }

    private static LaunchStatus CreatedStatus(LaunchSnapshot snapshot, IObservedProcess process, Stopwatch clock)
    {
        ProcessIdentity? identity;
        try
        {
            identity = process.Query().Identity;
        }
        catch
        {
            // A failed first query is not a failed launch. Keep the reservation
            // and let the monitor try attaching on subsequent observations.
            identity = null;
        }

        var message = identity is null
            ? UiText.Get("程序已经启动，但无法取得完整进程身份；请勿重复启动。")
            : UiText.Get("程序已经启动，正在确认进程连续性。");
        if (process.AuxiliaryNotice is { } warning) message += " " + warning;
        var elapsed = process.StartTimestamp is { } timestamp ? Stopwatch.GetElapsedTime(timestamp) : clock.Elapsed;
        return new(identity is null ? LaunchOutcome.StartedButTrackingLimited : LaunchOutcome.Started,
            identity is null ? ProcessTrackingState.RunningLimited : ProcessTrackingState.Attaching,
            snapshot, identity, identity, message, elapsed.TotalMilliseconds);
    }

    private async Task MonitorAsync(IObservedProcess initial, IProcessLifetimeScope? scope, LaunchStatus created,
        CancellationToken requestedCancellation)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, requestedCancellation);
        var snapshot = created.Snapshot!;
        using var family = new LaunchFamily(platform, scope, options, snapshot.Folder.FinalPath, initial);
        var clock = Stopwatch.StartNew();
        bool hadWindow = false;
        bool commandLaunch = LaunchFileRules.IsCommandScript(snapshot.Executable.StoredPath);
        TimeSpan? exitedAt = null;
        try
        {
            while (true)
            {
                stop.Token.ThrowIfCancellationRequested();
                var root = family.Poll();
                hadWindow |= root.HasWindow;
                if (root.State is ProcessTrackingState.Unknown or ProcessTrackingState.RunningLimited ||
                    root.Identity is null)
                {
                    Limited(UiText.Get("程序已经启动，但无法可靠查询进程；没有把查询失败当作退出。"));
                    return;
                }
                bool exited = root.State == ProcessTrackingState.Exited;
                if (exited) exitedAt ??= clock.Elapsed;
                // Some EXE launchers wait headlessly for the game, just like a synchronous
                // command script. Look while both lifetimes are still observable.
                bool waitingLauncher = family.Current == initial.Pid && !exited && (commandLaunch || !hadWindow);
                bool observeTree = clock.Elapsed < options.InitialTreeWindow || exited
                    || waitingLauncher && (commandLaunch || family.HasUncoveredMember);
                if (observeTree) family.Expand(exited || waitingLauncher);
                if (exited || waitingLauncher)
                {
                    if (exited && Status.Tracking != ProcessTrackingState.ObservingHandoff)
                        Publish(Status with
                        {
                            Tracking = ProcessTrackingState.ObservingHandoff,
                            Message = UiText.Get("入口进程已退出，正在核对可能的游戏子进程。")
                        });
                    if (family.TryAdopt(waitingLauncher, clock) is { } next)
                    {
                        var previous = Status.Current;
                        var elapsed = clock.Elapsed;
                        hadWindow = true;
                        Publish(Status with
                        {
                            Current = next,
                            Tracking = ProcessTrackingState.RunningConfirmed,
                            AttachMilliseconds = created.StartMilliseconds + elapsed.TotalMilliseconds,
                            HandoffMilliseconds = (elapsed - (exitedAt ?? TimeSpan.Zero)).TotalMilliseconds,
                            Message = UiText.Get("已根据父子关系、创建时间和唯一游戏窗口接续追踪。")
                        }, ProcessEventKind.ProcessHandoff, previous);
                        exitedAt = null;
                    }
                    else if (exitedAt is { } ended && clock.Elapsed - ended >= options.HandoffWindow)
                    {
                        var actualExit = root.ExitFileTime is { } time ? FileTime(time) : null;
                        if (hadWindow && actualExit is not null && family.ConfirmedExit())
                            ConfirmExit(actualExit.Value);
                        else
                            Limited(UiText.Get("入口已退出，但未能确认唯一游戏接续进程；程序曾成功创建，请勿重复启动。"));
                        return;
                    }
                }
                if (!exited && Status.Tracking != ProcessTrackingState.RunningConfirmed)
                    Publish(Status with
                    {
                        Current = root.Identity,
                        Tracking = ProcessTrackingState.RunningConfirmed,
                        AttachMilliseconds = created.StartMilliseconds + clock.Elapsed.TotalMilliseconds,
                        Message = UiText.Get("游戏进程正在运行。")
                    }, ProcessEventKind.ProcessTrackingAttached);
                await Task.Delay(observeTree
                    ? options.PollInterval
                    : options.RunningPollInterval, stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            Publish(Status with
            {
                Outcome = LaunchOutcome.StartedButTrackingLimited,
                Tracking = ProcessTrackingState.Detached,
                Message = UiText.Get("观察已停止，已创建的游戏继续运行。")
            }, ProcessEventKind.Detached);
        }
        catch (Exception)
        {
            Limited(UiText.Get("程序已经启动，后续追踪受限；游戏未被结束，请勿重复启动。"));
        }
        void Limited(string message) => Publish(Status with
        {
            Outcome = LaunchOutcome.StartedButTrackingLimited,
            Tracking = ProcessTrackingState.RunningLimited,
            Message = message
        }, ProcessEventKind.TrackingLimited);
    }

    private void ConfirmExit(DateTimeOffset time)
    {
        Publish(Status with
        {
            Tracking = ProcessTrackingState.Exited,
            ExitOccurredAtUtc = time,
            Message = UiText.Get("已确认所追踪的游戏进程退出，所属进程范围已结束。")
        }, ProcessEventKind.ProcessExited);
        ReleaseReservation();
    }

    public async ValueTask DisposeAsync()
    {
        Task? start;
        lock (gate)
        {
            if (closing) return;
            closing = true;
            lifetime.Cancel();
            start = startTask;
        }
        if (start is not null) await start.ConfigureAwait(false);
        if (monitorTask is not null) await monitorTask.ConfigureAwait(false);
        ReleaseReservation();
    }

    private void ReleaseReservation()
    {
        lock (gate)
        {
            // Only observer handles are released. This must never terminate the game.
            reservation?.Scope?.Dispose();
            reservation = null;
        }
    }

    private LaunchStatus Occupied(bool unknown = false) => Status with
    {
        Outcome = LaunchOutcome.AlreadyRunning,
        Message = unknown ? UiText.Get("不能可靠确认原进程范围已结束，未重复启动；可稍后重试核对。") : UiText.Get("已有游戏运行或追踪尚未确认结束，没有再次启动。")
    };

    private ProcessPresence RevalidateReservation(Reservation previous)
    {
        try
        {
            if (!previous.External.IsDefaultOrEmpty)
            {
                var states = previous.External.Select(platform.RevalidateExternal).ToArray();
                return states.Contains(ProcessPresence.Active)
                    ? ProcessPresence.Active
                    : states.All(s => s == ProcessPresence.Inactive)
                        ? ProcessPresence.Inactive
                        : ProcessPresence.Unknown;
            }
            var scope = previous.Scope?.Query();
            return scope is not { Complete: true }
                ? ProcessPresence.Unknown
                : scope.ActiveProcesses == 0 ? ProcessPresence.Inactive : ProcessPresence.Active;
        }
        catch
        {
            return ProcessPresence.Unknown;
        }
    }

    private static DateTimeOffset? FileTime(long value)
    {
        try
        {
            return value > 0 ? DateTimeOffset.FromFileTime(value).ToUniversalTime() : null;
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}
