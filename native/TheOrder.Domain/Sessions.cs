using System.Globalization;

namespace TheOrder.Domain;

public sealed record PlaySession(string Id, string StartedAt, string EndedAt, long Seconds,
    NativeSession? Native = null)
{
    // A live session can own an installation before it counts as history.
    public bool IsRecorded() => Native?.AwaitingRecordingMinimum != true;
}

public enum SessionLifecycle { Open, RecoveryPending, Completed, Incomplete, LegacyUnknown }

public enum SessionTracking { LaunchScope, CurrentProcessOnly, Unknown, Detached }

public enum SessionTiming { Running, AwaitHandoff, Suspended, Unverified, PersistenceBlocked, Stopped }

public enum SessionReason
{
    ExitConfirmed, ManagerExit, SystemShutdown, ObserverDetached, UserStoppedObservation,
    IdentityLost, ProcessGone, RecoveredProcessEnded, BootChanged, RecoveryUnavailable,
    RecoveryInvalid, BackupRecovery, ImportedSnapshot, LegacyUnspecified
}

public sealed record SessionRecovery(long Count, Guid? LastAttemptId)
{
    internal bool IsValid() => Count switch
    {
        0 => LastAttemptId == null,
        > 0 and <= 9_007_199_254_740_991 => LastAttemptId != null && LastAttemptId != Guid.Empty,
        _ => false
    };
}

public sealed record NativeSession(int Version, string GameId, string InstallationId,
    DateTimeOffset? StartedAtUtc, DateTimeOffset CreatedObservedAtUtc, DateTimeOffset? EndedAtUtc,
    DateTimeOffset? AccountingCutoffAtUtc, long Accumulated100ns, SessionLifecycle Lifecycle,
    SessionReason? Reason, bool UserPaused, long Revision, Guid WriterOwner,
    SessionRecovery Recovery, string? RecoveryToken)
{
    public const long TicksPerSecond = 10_000_000;
    public const long MinimumRecordedTicks = 300 * TicksPerSecond;
    public const long MaximumTicks = 366L * 86400 * TicksPerSecond;

    // Recovery checkpoints for new launches stay private to the timer until eligible.
    public bool AwaitingRecordingMinimum { get; init; }
    public bool IsTerminal => Lifecycle is SessionLifecycle.Completed or SessionLifecycle.Incomplete or
        SessionLifecycle.LegacyUnknown;

    // The first observed process can predate the confirmed start time.
    public bool SameLaunch(NativeSession other)
        => GameId == other.GameId && InstallationId == other.InstallationId &&
            CreatedObservedAtUtc == other.CreatedObservedAtUtc;

    public PlaySession Project(string id)
    {
        Validate();
        var start = StartedAtUtc ?? CreatedObservedAtUtc;
        var end = EndedAtUtc ?? AccountingCutoffAtUtc ?? start;
        if (end < start) end = start;
        return new(id, Format(start), Format(end), Accumulated100ns / TicksPerSecond, this);
    }

    public static string Format(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    // Once counted, even a legacy short session stays in history. Only new
    // launches start below the threshold. The timer and writer share this rule.
    public bool StillAwaitingMinimum(long elapsedTicks)
        => AwaitingRecordingMinimum && elapsedTicks < MinimumRecordedTicks;

    public void Validate()
    {
        bool validIdentity = Version == 1 && !string.IsNullOrWhiteSpace(GameId) && GameId.Length <= 200 &&
            !string.IsNullOrWhiteSpace(InstallationId) && InstallationId.Length <= 200 && WriterOwner != Guid.Empty;
        bool validDuration = Accumulated100ns is >= 0 and <= MaximumTicks &&
            AwaitingRecordingMinimum == StillAwaitingMinimum(Accumulated100ns);
        bool validRecovery = Revision is >= 0 and <= 9_007_199_254_740_991 && Recovery?.IsValid() == true &&
            (RecoveryToken == null || !IsTerminal && RecoveryToken.Length <= 32768);

        if (!validIdentity || !validDuration || !validRecovery || !ValidLifecycle())
            throw new InvalidDataException("Session 记录不符合 v1 契约。");
    }

    private bool ValidLifecycle()
    {
        // Only an observed exit may set an end time. A cutoff merely bounds the
        // last accounted interval and must not be treated as a verified exit.
        if (Reason is { } reason && !Enum.IsDefined(reason)) return false;
        return Lifecycle switch
        {
            SessionLifecycle.Open => Reason == null && EndedAtUtc == null,
            SessionLifecycle.Completed => Reason == SessionReason.ExitConfirmed && EndedAtUtc != null,
            SessionLifecycle.Incomplete or SessionLifecycle.RecoveryPending or SessionLifecycle.LegacyUnknown =>
                Reason != null && Reason != SessionReason.ExitConfirmed && EndedAtUtc == null,
            _ => false
        };
    }
}
