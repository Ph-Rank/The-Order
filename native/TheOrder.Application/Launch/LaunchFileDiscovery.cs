namespace TheOrder.Application;

public sealed record LaunchFileChoice(string Path, string Label, PathObservation Observation)
{
    internal LaunchFileRank Rank { get; init; } = LaunchFileRank.Ordinary;
}

public sealed record LaunchFiles(ImmutableArray<LaunchFileChoice> Choices, bool Partial, string Message)
{
    public LaunchFileChoice? AutomaticChoice =>
        !Partial && !Choices.IsDefault && Choices is [var only] && only.Rank != LaunchFileRank.Support &&
        LaunchFileRules.CanAutoSelect(Path.GetFileName(only.Path)) ? only : null;
}

// Reads only the user-selected installation; no file is executed.
public sealed class LaunchFileDiscovery(IFilesystemIdentity identity, IScanFilesystem filesystem)
{
    public Task<LaunchFiles> ReadAsync(string folder, CancellationToken cancellation = default) =>
        Task.Run(() => Read(folder, cancellation), cancellation);

    private LaunchFiles Read(string folder, CancellationToken cancellation)
    {
        var root = identity.Inspect(folder);
        if (!root.IsValid) return new([], false, root.Message);
        var authorized = root.Observation!;
        if (filesystem.IsForbiddenRoot(authorized))
            return new([], true, UiText.Get("请选择游戏安装目录或数据盘，不能浏览系统盘根目录、系统目录或网络共享根目录。"));
        var stack = new Stack<(PathObservation Path, int Depth)>();
        stack.Push((authorized, 0));
        var seen = new HashSet<FilesystemIdentity>();
        var choices = new List<LaunchFileChoice>();
        int entries = 0, directories = 0;
        bool partial = false;
        while (stack.TryPop(out var next))
        {
            cancellation.ThrowIfCancellationRequested();
            if (!seen.Add(next.Path.Identity)) continue;
            if (++directories > 500)
            {
                partial = true;
                break;
            }
            if (!Current(authorized) || !Current(next.Path)) return Changed();
            var firstChoice = choices.Count;
            var evidence = new DirectoryLaunchEvidence();
            try
            {
                foreach (var item in filesystem.Enumerate(next.Path, authorized))
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (++entries > 5000)
                    {
                        partial = true;
                        break;
                    }
                    if (item.IsReparsePoint)
                    {
                        partial = true;
                        continue;
                    }
                    evidence.Observe(item);
                    if (item.IsDirectory)
                    {
                        if (ScanDirectoryPolicy.SkipChild(next.Path, item.Name)) continue;
                        if (next.Depth >= 6)
                        {
                            partial = true;
                            continue;
                        }
                        var directory = identity.Inspect(item.Path);
                        if (directory.IsValid && authorized.AllowsScan(directory.Observation!))
                        {
                            if (!filesystem.IsForbiddenRoot(directory.Observation!))
                                stack.Push((directory.Observation!, next.Depth + 1));
                        }
                        else partial = true;
                    }
                    else if (LaunchFileRules.IsLaunchFile(item.Name))
                    {
                        var file = identity.Inspect(item.Path, false);
                        if (!file.IsValid || !authorized.AllowsScan(file.Observation!))
                        {
                            partial = true;
                            continue;
                        }
                        choices.Add(new(item.Path, System.IO.Path.GetRelativePath(folder, item.Path),
                            file.Observation!));
                        if (choices.Count >= 200)
                        {
                            partial = true;
                            break;
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                partial = true;
            }
            if (!Current(authorized) || !Current(next.Path)) return Changed();
            if (choices.Count > firstChoice)
            {
                var title = DirectoryLaunchEvidence.Compact(ScanDirectoryPolicy.CandidateName(next.Path, authorized));
                for (var i = firstChoice; i < choices.Count; i++)
                    choices[i] = choices[i] with { Rank = evidence.Rank(choices[i].Path, title) };
            }
            if (entries > 5000 || choices.Count >= 200) break;
        }
        return new([.. choices.OrderByDescending(c => c.Rank).ThenBy(c => c.Label, StringComparer.OrdinalIgnoreCase)
            .DistinctBy(c => c.Observation.Identity)], partial,
            partial
                ? UiText.Get("部分目录未能读取或达到扫描上限。可从本安装目录继续浏览选择。")
                : choices.Count == 0 ? UiText.Get("本目录中没有可读取的 exe、cmd 或 bat 文件。") : "");
        bool Current(PathObservation expected)
        {
            var actual = identity.Inspect(expected.StoredPath);
            return actual.Matches(expected);
        }
        static LaunchFiles Changed() => new([], true, UiText.Get("安装目录在读取期间发生变化，请重新选择启动文件。"));
    }
}
