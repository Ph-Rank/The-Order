namespace TheOrder.Application;

public enum PreflightStatus
{
    Valid, NotFound, AccessDenied, FileInsteadOfDirectory, UnsupportedReparseCase,
    DuplicateExistingInstall, SameTargetViaAlias, BrokenLink, IdentityUnavailable, OtherIOError, DuplicateIndeterminate
}

// An observation of this machine/volume, never a portable identifier persisted in legacy JSON.
public sealed record FilesystemIdentity(string Volume, string FileId);

public sealed record PathObservation(string StoredPath, string DisplayPath, string FinalPath,
    FilesystemIdentity Identity, bool IsDirectory, bool ViaReparsePoint, uint ReparseTag)
{
    public ImmutableArray<string> ReparsePaths { get; init; } = [];

    internal bool SameLinks(PathObservation other) => ViaReparsePoint == other.ViaReparsePoint &&
        ReparseTag == other.ReparseTag
        && ReparsePaths.SequenceEqual(other.ReparsePaths, StringComparer.OrdinalIgnoreCase);

    public static bool Within(string child, string parent)
    {
        ArgumentNullException.ThrowIfNull(parent);
        var prefix = parent.AsSpan().TrimEnd('\\');
        return child.Length > prefix.Length && child[prefix.Length] == '\\'
            && child.AsSpan().StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static bool SameObservation(PathObservation original, PathObservation current) =>
        original.Identity == current.Identity && string.Equals(original.FinalPath, current.FinalPath,
            StringComparison.OrdinalIgnoreCase)
        && original.IsDirectory == current.IsDirectory && original.SameLinks(current);

    // The user can explicitly select an alias, never a new link below it.
    internal bool AllowsScan(PathObservation target, bool allowRoot = false) =>
        Identity.Volume == target.Identity.Volume
        && (allowRoot && Identity == target.Identity || Within(target.FinalPath, FinalPath))
        && SameLinks(target);
}

public sealed record PathPreflight(PreflightStatus Status, PathObservation? Observation, string Message,
    int NativeError = 0)
{
    public bool IsValid => Status == PreflightStatus.Valid && Observation is not null;

    public bool Matches(PathObservation expected) => IsValid && PathObservation.SameObservation(expected, Observation!);

    public bool MissingUnderObservedDirectory { get; init; }
}

public interface IFilesystemIdentity
{
    // Blocking OS calls: Application invokes this only on background workers, including the transaction queue.
    PathPreflight Inspect(string storedPath, bool requireDirectory = true);
}

public sealed record ExistingInstallation(string GameId, string GameName, string InstallationId, string Folder);

public sealed record ObservedInstallation(ExistingInstallation Installation, PathPreflight Path)
{
    // Unreachable drives reserve the same saved path for every candidate of this scan.
    private readonly string? reserved = Path.IsValid ? null : Normalize(Installation.Folder);

    internal string SavedPath => reserved ?? Normalize(Installation.Folder);

    private static string Normalize(string path)
    {
        try
        {
            return System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }
}

public enum DuplicateStatus { NotChecked, ConfirmedUnique, ConfirmedDuplicate, Indeterminate }

public sealed class CandidateStaleException() : Exception(UiText.Get("候选身份在核对后已变化，请重新扫描或重新核对；未提交任何安装。"));

public sealed record InstallationPreflight(PathPreflight Path, ExistingInstallation? Duplicate = null,
    bool Overlap = false)
{
    public ImmutableArray<ObservedInstallation> Unresolved { get; init; } = [];

    public DuplicateStatus DuplicateStatus => Duplicate is not null ? DuplicateStatus.ConfirmedDuplicate
        : Path.Status == PreflightStatus.DuplicateIndeterminate ? DuplicateStatus.Indeterminate
        : Path.IsValid ? DuplicateStatus.ConfirmedUnique : DuplicateStatus.NotChecked;

    public bool CanAttach => Path.IsValid && DuplicateStatus == DuplicateStatus.ConfirmedUnique;
}

public static class InstallationChecks
{
    public static PathPreflight Revalidate(this IFilesystemIdentity filesystem, PathObservation snapshot,
        bool reviewedCandidate = false)
    {
        var actual = filesystem.Inspect(snapshot.StoredPath, snapshot.IsDirectory);
        if (actual.Matches(snapshot)) return actual;
        if (reviewedCandidate) throw new CandidateStaleException();
        throw new InvalidDataException(UiText.Get("目录在检查后发生变化，未提交安装关系。请重新扫描或选择。"));
    }
}

// One observation per historical installation per pass. The import writer builds a fresh
// survey before committing and adds each admitted candidate to its own duplicate checks.
public sealed class InstallationSurvey
{
    private readonly List<ObservedInstallation> entries = [];
    private readonly ImmutableArray<ObservedInstallation> unresolved;
    private readonly string? notice;

    public InstallationSurvey(IFilesystemIdentity filesystem, IEnumerable<ExistingInstallation> existing,
        CancellationToken cancellation)
    {
        foreach (var known in existing)
        {
            cancellation.ThrowIfCancellationRequested();
            entries.Add(new(known, filesystem.Inspect(known.Folder)));
        }
        unresolved = [.. entries.Where(row => !row.Path.IsValid && !row.Path.MissingUnderObservedDirectory)];
        if (!unresolved.IsEmpty)
            notice = UiText.Get("无法确认是否重复，未允许自动导入。请恢复以下历史安装的访问后重新检查：\n") +
                string.Join("\n", unresolved.Take(3).Select(r => $"{r.Installation.Folder} · {r.Path.Message}")) +
                (unresolved.Length > 3 ? UiText.Format($"\n另有 {unresolved.Length - 3} 个无法确认的安装。") : "");
    }

    internal void Admit(ExistingInstallation candidate, PathPreflight verified)
    {
        if (!verified.IsValid) throw new InvalidDataException(verified.Message);
        entries.Add(new(candidate, verified));
    }

    public InstallationPreflight Compare(PathPreflight candidate, CancellationToken cancellation)
    {
        if (!candidate.IsValid) return new(candidate);
        var target = candidate.Observation!;
        foreach (var record in entries)
        {
            cancellation.ThrowIfCancellationRequested();
            var (known, other) = record;
            // The normal case needs only the observed identity and the final path.
            if (other.IsValid && other.Observation!.Identity != target.Identity)
            {
                if (Overlaps(target.FinalPath, other.Observation.FinalPath))
                    return new(candidate with
                    {
                        Status = PreflightStatus.DuplicateExistingInstall,
                        Message = UiText.Format($"目录与「{known.GameName}」的安装范围重叠。")
                    }, known, true);
                continue;
            }

            // Same identity, or no identity. A missing folder still reserves its saved path.
            var saved = record.SavedPath;
            var same = string.Equals(target.DisplayPath, saved, StringComparison.OrdinalIgnoreCase);
            if (same || other.IsValid)
                return new(candidate with
                {
                    Status = same ? PreflightStatus.DuplicateExistingInstall : PreflightStatus.SameTargetViaAlias,
                    Message = UiText.Format($"此目录已属于「{known.GameName}」，请核对已有安装。")
                }, known);
            if (other.MissingUnderObservedDirectory && Overlaps(target.DisplayPath, saved))
                return new(candidate with
                {
                    Status = PreflightStatus.DuplicateExistingInstall,
                    Message = UiText.Format($"目录与「{known.GameName}」保留的安装范围重叠。请先更新已有安装的位置。")
                }, known, true);
        }
        return notice is null ? new(candidate) : new(candidate with
        {
            Status = PreflightStatus.DuplicateIndeterminate,
            Message = notice
        })
        { Unresolved = unresolved };
    }

    private static bool Overlaps(string a, string b) => PathObservation.Within(a, b) || PathObservation.Within(b, a);
}
