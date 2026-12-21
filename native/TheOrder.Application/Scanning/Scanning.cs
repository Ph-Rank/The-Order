namespace TheOrder.Application;

public sealed record ScanLimits(int MaxDepth = 6, int MaxDirectories = 5000, int MaxEntries = 50000,
    int MaxCandidates = ScanLimits.ImportCapacity)
{
    // Import selection, discovery and the pending auto-recognition batch must agree.
    public const int ImportCapacity = 2000;

    // A caller can narrow any bound, but cannot enlarge the default scan.
    internal static readonly ScanLimits Default = new();

    internal void Validate()
    {
        if (MaxDepth < 0 || MaxDepth > Default.MaxDepth ||
            MaxDirectories < 1 || MaxDirectories > Default.MaxDirectories ||
            MaxEntries < 1 || MaxEntries > Default.MaxEntries ||
            MaxCandidates < 1 || MaxCandidates > Default.MaxCandidates)
            throw new InvalidDataException(UiText.Get("扫描上限不在允许范围内。"));
    }
}

public enum ScanStatus { Completed, NoCandidates, Cancelled, Failed }

public enum ScanTruncation { None, DepthLimit }

public sealed record DirectoryItem(string Path, string Name, bool IsDirectory, bool IsReparsePoint);

public interface IScanFilesystem
{
    IEnumerable<DirectoryItem> Enumerate(string directory);

    // OS adapters can hold a short-lived read lease while validating and enumerating this observation.
    IEnumerable<DirectoryItem> Enumerate(PathObservation directory, PathObservation authorizedRoot) =>
        Enumerate(directory.StoredPath);

    bool IsForbiddenRoot(PathObservation root);
}

public sealed record ScanProgress(int Directories, int Entries, int Candidates, string CurrentDirectory);

public sealed record ScanCandidate(string Id, string Name, PathObservation Folder, ImmutableArray<string> Executables,
    string Evidence, InstallationPreflight Preflight)
{
    public string? SteamAppId { get; init; }
    public bool SteamCatalogMatch { get; init; }

    public override string ToString() => $"{Name} · {Preflight.Path.Message}";
}

public sealed record ScanResult(ScanStatus Status, ImmutableArray<ScanCandidate> Candidates,
    ScanProgress Progress, ImmutableArray<string> Warnings, string Message)
{
    public ScanTruncation Truncation { get; init; }
    public bool IsPartial => Truncation != ScanTruncation.None || !Warnings.IsEmpty;
}

public sealed class BoundedScanner(IFilesystemIdentity identity, IScanFilesystem filesystem)
{
    public Task<ScanResult> ScanAsync(string root, IEnumerable<ExistingInstallation> existing,
        ScanLimits? limits = null,
        IProgress<ScanProgress>? progress = null, CancellationToken cancellation = default)
        => Task.Run(() => new Walk(identity, filesystem, limits ?? ScanLimits.Default, cancellation)
            .Run(root, null, () => new InstallationSurvey(identity, existing, cancellation), progress));

    // A source has already authorized this particular folder. Multiple manifests can
    // share the installed-path snapshot for preview. Import always observes it again.
    public ScanResult ScanSource(PathObservation folder, InstallationSurvey existing, ScanLimits limits,
        CancellationToken cancellation)
        => new Walk(identity, filesystem, limits, cancellation).Run(folder.StoredPath, folder, () => existing, null);

    // The scanner can be shared. Budgets, queued identities and partial results belong to one walk.
    private sealed class Walk(IFilesystemIdentity identity, IScanFilesystem filesystem, ScanLimits limits,
        CancellationToken cancellation)
    {
        private readonly Queue<(PathObservation Folder, int Depth)> pending = new();
        private readonly HashSet<FilesystemIdentity> visited = [];
        private readonly ImmutableArray<ScanCandidate>.Builder candidates = ImmutableArray.CreateBuilder<ScanCandidate>();
        private readonly ImmutableArray<string>.Builder warnings = ImmutableArray.CreateBuilder<string>();
        private int directories;
        private int entries;
        private string currentDirectory = "";
        private ScanTruncation truncation;

        public ScanResult Run(string root, PathObservation? expected, Func<InstallationSurvey> observeExisting,
            IProgress<ScanProgress>? progress)
        {
            currentDirectory = root;
            var lastReport = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                limits.Validate();
                var authorized = Authorize(root, expected);
                pending.Enqueue((authorized, 0));
                var existing = observeExisting();

                while (pending.TryDequeue(out var next))
                {
                    cancellation.ThrowIfCancellationRequested();
                    currentDirectory = next.Folder.StoredPath;
                    if (++directories > limits.MaxDirectories || candidates.Count >= limits.MaxCandidates)
                        throw LimitExceeded();

                    if (!ScanFolder(authorized, next.Folder, next.Depth, existing)) continue;
                    if (directories == 1 || lastReport.ElapsedMilliseconds >= 50)
                    {
                        progress?.Report(Progress());
                        lastReport.Restart();
                    }
                }

                cancellation.ThrowIfCancellationRequested();
                RequireCurrentRoot(authorized);
                var status = candidates.Count == 0 ? ScanStatus.NoCandidates : ScanStatus.Completed;
                var message = truncation == ScanTruncation.DepthLimit
                    ? UiText.Get("扫描已完成，但因深度限制可能未检查全部目录。请缩小扫描范围后重试。")
                    : candidates.Count == 0 ? UiText.Get("未发现候选游戏。") : UiText.Get("扫描完成，请核对并选择要导入的候选。");
                return Result(status, message);
            }
            catch (OperationCanceledException)
            {
                return Result(ScanStatus.Cancelled, UiText.Get("扫描已取消，未导入任何候选。"));
            }
            catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                return Result(ScanStatus.Failed, e.Message);
            }
        }

        private PathObservation Authorize(string root, PathObservation? expected)
        {
            var probe = identity.Inspect(root);
            if (!probe.IsValid) throw new InvalidDataException(probe.Message);
            var actual = probe.Observation!;
            if (filesystem.IsForbiddenRoot(actual) || ScanDirectoryPolicy.IsPatchOrBackup(actual))
                throw new InvalidDataException(UiText.Get("请选择游戏目录或数据盘；不能扫描系统盘根目录、系统目录、网络共享根目录或补丁备份目录。"));

            // A previously authorized root must keep its original identity throughout the scan.
            if (expected is null) return actual;
            RequireCurrentRoot(expected, probe);
            return expected;
        }

        private void RequireCurrentRoot(PathObservation root, PathPreflight? current = null)
        {
            current ??= identity.Inspect(root.StoredPath);
            if (!current.Matches(root))
                throw new InvalidDataException(UiText.Get("扫描根目录的身份或目标已变化，扫描已停止。请重新选择目录。"));
        }

        private bool ScanFolder(PathObservation root, PathObservation folder, int depth, InstallationSurvey existing)
        {
            RequireCurrentRoot(root);
            var before = identity.Inspect(folder.StoredPath);
            if (!before.IsValid) return Skip(before.Message);
            if (!before.Matches(folder) || !before.Observation!.IsDirectory ||
                !root.AllowsScan(before.Observation, allowRoot: true))
                return Skip(UiText.Get("排队目录的身份、链接或授权范围已变化，已跳过。请重新扫描。"));
            if (!visited.Add(before.Observation.Identity)) return false;

            var evidence = new DirectoryLaunchEvidence();
            var launchFiles = new List<string>();
            var children = new List<PathObservation>();
            var depthLimit = false;
            try
            {
                foreach (var entry in filesystem.Enumerate(folder, root))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (++entries > limits.MaxEntries) throw LimitExceeded();
                    if (entry.IsReparsePoint) continue;
                    evidence.Observe(entry);
                    if (!entry.IsDirectory)
                    {
                        if (LaunchFileRules.IsLaunchFile(entry.Name)) launchFiles.Add(entry.Path);
                        continue;
                    }
                    if (ScanDirectoryPolicy.SkipChild(folder, entry.Name)) continue;
                    if (depth == limits.MaxDepth) depthLimit = true;
                    else InspectChild(root, entry.Path, children);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (depth == 0)
                    throw new InvalidDataException(UiText.Get("无法读取所选目录，请检查驱动器连接和目录权限后重试。"), e);
                return Skip(UiText.Get("有目录无法读取或已消失，已跳过。"));
            }

            // Nothing discovered above can be used until the root and folder are rechecked.
            RequireCurrentRoot(root);
            var after = identity.Inspect(folder.StoredPath);
            if (!after.Matches(folder))
                return Skip(UiText.Get("枚举期间目录发生变化，本目录结果已丢弃。请重新扫描。"));

            // A launcher-only folder is also importable. No script is interpreted or executed.
            var name = launchFiles.Count == 0 ? "" : ScanDirectoryPolicy.CandidateName(before.Observation, root);
            var sorted = evidence.ScanChoices(launchFiles, name);
            if (!sorted.IsEmpty)
            {
                candidates.Add(new(Guid.NewGuid().ToString(), name, before.Observation, sorted,
                    UiText.Format($"根目录发现 {sorted.Length} 个候选启动文件；未执行、未识别作品资料。"),
                    existing.Compare(after, cancellation)));
                return true;
            }

            // Descend only when this directory was not itself a candidate.
            if (depthLimit) truncation = ScanTruncation.DepthLimit;
            foreach (var child in children)
            {
                if (pending.Count + directories >= limits.MaxDirectories) throw LimitExceeded();
                pending.Enqueue((child, depth + 1));
            }
            return true;
        }

        private void InspectChild(PathObservation root, string path, List<PathObservation> children)
        {
            var child = identity.Inspect(path);
            if (!child.IsValid || !child.Observation!.IsDirectory || !root.AllowsScan(child.Observation, allowRoot: true))
            {
                Skip(UiText.Get("子目录不可读取或包含不支持的链接，已跳过。"));
                return;
            }
            if (!filesystem.IsForbiddenRoot(child.Observation)) children.Add(child.Observation);
        }

        private bool Skip(string message)
        {
            if (warnings.Count < 100) warnings.Add(message);
            return false;
        }

        private ScanProgress Progress() => new(directories, entries, candidates.Count, currentDirectory);

        private ScanResult Result(ScanStatus status, string message) =>
            new(status, status == ScanStatus.Completed ? candidates.ToImmutable() : [],
                Progress(), warnings.ToImmutable(), message) { Truncation = truncation };

        private static InvalidDataException LimitExceeded() =>
            new(UiText.Get("扫描范围达到上限，请选择更具体的目录。"));
    }
}
