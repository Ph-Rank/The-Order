namespace TheOrder.Application;

public enum LaunchOutcome
{
    Ready, PositionReviewRequired, Starting, Started, AlreadyLaunching, AlreadyRunning,
    StartedButTrackingLimited, InstallationMissing, ExecutableMissing, WorkingDirectoryInvalid,
    AccessDenied, LaunchFailed, StaleInstallation, Cancelled, Closed
}

public enum ProcessTrackingState
{
    None,
    Attaching,
    RunningConfirmed,
    RunningLimited,
    ObservingHandoff,
    Exited,
    Unknown,
    Detached
}

public enum ProcessEventKind
{
    ProcessStarted,
    ProcessTrackingAttached,
    ProcessHandoff,
    ProcessExited,
    TrackingLimited,
    Detached
}

// An option edit retires prepared launches. Running play owns the installation
// incarnation until it ends, including retries of its first checkpoint.
public sealed record GameLaunchIdentity(Guid Epoch, long Incarnation, string GameId, long OptionsRevision = 0);

public sealed record LaunchEntry(GameLaunchIdentity Identity, ImmutableArray<Installation> Installations,
    string? Preferred);

public readonly record struct LaunchRequest(string GameId, string? Installation = null,
    bool SuppressLegacyScaling = false)
{
    internal OpenGameGuide? OpenGuide { get; init; }
}

public sealed record LaunchSnapshot(Guid OperationId, long Generation, GameLaunchIdentity Game,
    Installation Installation,
    string? Preferred, PathObservation Folder, PathObservation Executable, PathObservation WorkingDirectory,
    bool ExplicitWorkingDirectory)
{
    public PathObservation? LocaleTool { get; init; }
    public PathObservation? ScalingTool { get; init; }
    public long? PolicyRevision { get; init; }
    public bool SuppressLegacyScaling { get; init; }
}

public sealed record LaunchPosition(string GameId, string InstallationId, string Folder, string Executable,
    string WorkingDirectory,
    PathObservation FolderObservation, PathObservation ExecutableObservation, PathObservation WorkingObservation)
{
    public LaunchCompatibility? Compatibility { get; init; }
    public string? SteamAppId { get; init; }
    public PathObservation? LocaleTool { get; init; }
    public PathObservation? ScalingTool { get; init; }
}

public sealed record LaunchPreparation(LaunchOutcome Outcome, LaunchSnapshot? Snapshot, string Message);

public sealed record ProcessIdentity(int Pid, long CreationFileTime, string ImagePath,
    FilesystemIdentity? ImageIdentity);

public sealed record ProcessObservation(ProcessIdentity? Identity, ProcessTrackingState State,
    long? ExitFileTime = null, bool HasWindow = false, int? ParentPid = null)
{
    public bool IsRunning() => State is ProcessTrackingState.RunningConfirmed or ProcessTrackingState.RunningLimited;
}

public sealed record ProcessTreeCandidate(int ParentPid, ProcessObservation Observation);

public sealed record ProcessTreeObservation(ImmutableArray<ProcessTreeCandidate> Candidates, bool Complete);

public sealed record ProcessEvent(ProcessEventKind Kind, Guid OperationId, ProcessIdentity? Previous,
    ProcessIdentity? Current, DateTimeOffset ObservedAtUtc,
    DateTimeOffset? OccurredAtUtc = null, DateTimeOffset? ExitOccurredAtUtc = null);

public sealed record LaunchStatus(LaunchOutcome Outcome, ProcessTrackingState Tracking, LaunchSnapshot? Snapshot,
    ProcessIdentity? Initial, ProcessIdentity? Current, string Message, double? StartMilliseconds = null,
    double? AttachMilliseconds = null, double? HandoffMilliseconds = null,
    DateTimeOffset? ExitOccurredAtUtc = null)
{
    public bool ProcessCreated => Outcome is LaunchOutcome.Started or LaunchOutcome.StartedButTrackingLimited;
}

// A retained OS handle owns observation resources, never the lifetime of the game.
public interface IObservedProcess : IDisposable
{
    int Pid { get; }
    long? StartTimestamp => null;
    string? AuxiliaryNotice => null;

    ProcessObservation Query();

    // A separate owned lease survives stopped observation for bounded admission revalidation.
    IProcessLifetimeScope? RetainLifetimeScope() => null;
}

public sealed record ProcessLifetimeObservation(bool Complete, uint ActiveProcesses, uint TotalProcesses)
{
    public ImmutableArray<int> ActivePids { get; init; } = [];
}

public interface IProcessLifetimeScope : IDisposable
{
    ProcessLifetimeObservation Query();
}

public enum ProcessPresence { Inactive, Active, Unknown }

public interface IGameProcessPlatform
{
    // Runs final filesystem validation with pinned paths immediately before Process.Start.
    IObservedProcess Start(LaunchSnapshot snapshot, CancellationToken cancellation, OpenGameGuide? openGuide = null);

    IObservedProcess? Attach(ProcessIdentity identity);

    ProcessTreeObservation Descendants(ImmutableArray<ProcessObservation> ancestors, int maximumProcesses,
        int maximumCandidates, IProcessLifetimeScope? launchScope = null);

    ImmutableArray<ProcessIdentity> FindExisting(PathObservation executable, int maximumProcesses);

    ProcessPresence RevalidateExternal(ProcessIdentity identity) => ProcessPresence.Unknown;
}

public interface ILaunchPositionStore
{
    Task<ImmutableArray<LaunchPosition>> ReadAsync(CancellationToken cancellation);

    Task WriteAsync(ImmutableArray<LaunchPosition> positions, CancellationToken cancellation);
}

public interface ILaunchLibrary
{
    Task<LaunchEntry> CaptureLaunchAsync(string id, CancellationToken cancellation);

    // The short synchronous creation step is serialized against delete/reimport/merge.
    Task<T> WithLaunchAdmissionAsync<T>(LaunchSnapshot snapshot, Func<T> create, CancellationToken cancellation);
}

public sealed class LaunchValidationException(LaunchOutcome outcome, string message) : Exception(message)
{
    public LaunchOutcome Outcome { get; } = outcome;
}

public static class LaunchSelection
{
    public static Installation? Select(LaunchEntry entry, string? explicitId = null) => explicitId is not null
        ? entry.Installations.FirstOrDefault(i => i.Id == explicitId)
        : Preferred(entry.Installations, entry.Preferred);

    public static Installation? Preferred(ImmutableArray<Installation> installations, string? preferred)
    {
        if (installations.Length == 1) return installations[0];
        foreach (var item in installations)
            if (item.Id == preferred) return item;
        return null;
    }

    internal static bool ValidExecutable(PathObservation folder, PathObservation file) =>
        !file.IsDirectory && LaunchFileRules.IsLaunchFile(Path.GetFileName(file.StoredPath))
        && PathObservation.Within(file.FinalPath, folder.FinalPath);

    internal static bool ValidWorkingDirectory(PathObservation folder, PathObservation working) =>
        working.IsDirectory && (working.Identity == folder.Identity ||
            PathObservation.Within(working.FinalPath, folder.FinalPath));

    internal static bool ValidArguments(ImmutableArray<string> arguments) =>
        !arguments.IsDefault && arguments.Length <= 100 &&
            arguments.All(a => a is not null && a.Length <= 8192 && !a.Contains('\0'));

    public static string WorkingDirectory(Installation installation) => installation.WorkingDirectory ??
        Path.GetDirectoryName(installation.Executable!)!;

    private static LaunchCompatibility? WithoutScaling(LaunchCompatibility? options)
    {
        if (options is null) return null;
        var reduced = options with { ScalingTool = null };
        return reduced == new LaunchCompatibility() ? null : reduced;
    }

    public static LaunchPosition Position(LaunchSnapshot snapshot) =>
        new(snapshot.Game.GameId, snapshot.Installation.Id,
        snapshot.Installation.Folder, snapshot.Installation.Executable!, snapshot.WorkingDirectory.StoredPath,
        snapshot.Folder, snapshot.Executable, snapshot.WorkingDirectory)
        {
            Compatibility = snapshot.Installation.Compatibility,
            SteamAppId = snapshot.Installation.SteamAppId,
            LocaleTool = snapshot.LocaleTool,
            ScalingTool = snapshot.ScalingTool
        };

    public static bool Matches(LaunchPosition saved, LaunchSnapshot current) => saved.GameId == current.Game.GameId
        && saved.InstallationId == current.Installation.Id && saved.Folder == current.Installation.Folder
        && saved.Executable == current.Installation.Executable &&
        saved.WorkingDirectory == current.WorkingDirectory.StoredPath
        && (current.SuppressLegacyScaling
            ? WithoutScaling(saved.Compatibility) == WithoutScaling(current.Installation.Compatibility)
            : saved.Compatibility == current.Installation.Compatibility)
        && saved.SteamAppId == current.Installation.SteamAppId && SameTool(saved.LocaleTool, current.LocaleTool)
        && (current.SuppressLegacyScaling || SameTool(saved.ScalingTool, current.ScalingTool))
        && PathObservation.SameObservation(saved.FolderObservation, current.Folder)
        && PathObservation.SameObservation(saved.ExecutableObservation, current.Executable)
        && PathObservation.SameObservation(saved.WorkingObservation, current.WorkingDirectory);

    private static bool SameTool(PathObservation? a, PathObservation? b) => a is null && b is null ||
        a is not null && b is not null && PathObservation.SameObservation(a, b);
}
