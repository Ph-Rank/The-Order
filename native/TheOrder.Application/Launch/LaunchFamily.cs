using System.Diagnostics;

namespace TheOrder.Application;

// A retained handle names one process generation. Only this monitor thread owns
// these handles. The launch reservation retains the kernel scope beyond them.
internal sealed class LaunchFamily(IGameProcessPlatform platform, IProcessLifetimeScope? scope,
    LaunchTrackingOptions options, string folder, IObservedProcess initial) : IDisposable
{
    private readonly List<IObservedProcess> handles = [initial];
    private readonly Dictionary<int, ProcessObservation> samples = [];
    private readonly HashSet<ProcessIdentity> unresolved = [], observedBirths = [];
    private ProcessLifetimeObservation? membership;
    private uint? verifiedBirthCount;
    private bool ambiguous, incomplete, adoptedWhileWaiting;
    private int polls;
    private (ProcessIdentity Identity, TimeSpan Since)? candidate;

    private bool Uncertain => ambiguous || incomplete || unresolved.Count != 0;

    public int Current { get; private set; } = initial.Pid;
    public bool HasUncoveredMember => membership is { Complete: true } &&
        membership.ActivePids.Any(pid => !samples.ContainsKey(pid));

    public ProcessObservation Poll()
    {
        Sample();
        verifiedBirthCount = Checkpoint() ?? verifiedBirthCount;
        return samples[Current];
    }

    private void Sample()
    {
        // Check each exact handle *after* the scope snapshot. Never combine a
        // recycled PID with evidence from a different polling interval.
        membership = scope?.Query();
        foreach (var handle in handles)
        {
            var observation = handle.Query();
            samples[handle.Pid] = observation;
            if (observation is { State: ProcessTrackingState.RunningConfirmed, Identity: { } id }
                && membership is { Complete: true } && membership.ActivePids.Contains(handle.Pid)
                && observedBirths.Count < options.MaximumCandidates)
                observedBirths.Add(id);
        }
    }

    public void Expand(bool checkingHandoff)
    {
        if (++polls > options.MaximumTreePolls)
        {
            ambiguous = true;
            return;
        }
        int previousCount = handles.Count;
        var tree = platform.Descendants([.. samples.Values], options.MaximumProcesses,
            options.MaximumCandidates, scope);
        foreach (var item in tree.Candidates)
        {
            if (item.Observation.Identity is not { } id || samples.ContainsKey(id.Pid)) continue;
            if (handles.Count >= options.MaximumCandidates)
            {
                ambiguous = true;
                break;
            }
            if (platform.Attach(id) is { } child)
            {
                handles.Add(child);
                samples.Add(child.Pid, item.Observation);
                unresolved.Remove(id);
            }
            else if (GameWindow(item.Observation) || unresolved.Count >= options.MaximumCandidates)
                ambiguous = true;
            else unresolved.Add(id);
        }

        // Tree enumeration can race a birth or death. Refresh before deciding
        // a handoff, covering a new lease or clearing a previous uncertainty.
        incomplete |= !tree.Complete;
        if (!checkingHandoff && !incomplete && unresolved.Count == 0 && handles.Count == previousCount)
            return;
        Sample();
        if (!tree.Complete || membership is not { Complete: true } || !membership.ActivePids.All(samples.ContainsKey))
            return;
        incomplete = false;
        unresolved.RemoveWhere(id => platform.RevalidateExternal(id) == ProcessPresence.Inactive);
    }

    private bool GameWindow(ProcessObservation candidate) => candidate is { HasWindow: true, Identity: { } id }
        && LaunchFileRules.IsContinuationExecutable(Path.GetFileName(id.ImagePath))
        && PathObservation.Within(id.ImagePath, folder);

    private bool AllRunning => membership is { Complete: true } && membership.ActivePids.All(pid =>
        samples.TryGetValue(pid, out var sample) && sample.State == ProcessTrackingState.RunningConfirmed);

    private ProcessIdentity? Candidate(bool waiting)
    {
        ProcessIdentity? unique = null;
        foreach (var (pid, sample) in samples)
        {
            if (pid == Current || sample.State != ProcessTrackingState.RunningConfirmed || !GameWindow(sample))
                continue;
            if (unique is not null)
            {
                ambiguous = true;
                return null;
            }
            unique = sample.Identity;
        }
        if (Uncertain || unique is null) return null;
        if (waiting && (!AllRunning || membership?.ActivePids.Contains(unique.Pid) != true))
            return null;
        return unique;
    }

    // The same unique process generation must remain eligible for the settle
    // interval. A missing or competing window restarts that interval.
    public ProcessIdentity? TryAdopt(bool waiting, Stopwatch clock)
    {
        if (Candidate(waiting) is not { } next)
        {
            candidate = null;
            return null;
        }
        if (candidate?.Identity != next) candidate = (next, clock.Elapsed);
        if (clock.Elapsed - candidate.Value.Since < options.CandidateSettle) return null;

        candidate = null;
        Current = next.Pid;
        adoptedWhileWaiting |= waiting;
        verifiedBirthCount = Checkpoint();
        return next;
    }

    private uint? Checkpoint()
    {
        if (samples[Current] is not
            {
                State: ProcessTrackingState.RunningConfirmed, HasWindow: true,
                Identity: not null
            }
            || membership is not { Complete: true } || !membership.ActivePids.Contains(Current))
            return null;
        if (membership.ActiveProcesses == 1 && membership.ActivePids.Length == 1)
            return membership.TotalProcesses;
        // A launcher may wait for its child. Every birth must then be accounted
        // for by a verified generation, including any members that already exited.
        return adoptedWhileWaiting && membership.TotalProcesses == observedBirths.Count && AllRunning
            ? membership.TotalProcesses : null;
    }

    // A successful enumeration alone cannot exclude a short-lived intermediary.
    // Require the final empty scope to have exactly the last verified birth count.
    public bool ConfirmedExit() => !Uncertain && verifiedBirthCount is { } count
        && samples.Values.All(p => p.State == ProcessTrackingState.Exited)
        && scope?.Query() is { Complete: true, ActiveProcesses: 0 } final && final.TotalProcesses == count;

    public void Dispose()
    {
        foreach (var process in handles) process.Dispose();
    }
}
