namespace TheOrder.Application;

public enum LibrarySourceKind { Folder, Steam }

public enum SourceScanReason { Startup, WatchChange, Periodic, Manual }

public sealed record LibrarySource(string Id, LibrarySourceKind Kind, PathObservation Root, bool Watch = true)
{
    public bool ShowUnconfirmedSteam { get; init; }
    public ImmutableArray<string> IgnoredCandidates { get; init; } = [];
}

public sealed record SourceScan(string SourceId, ScanStatus Status, string Message,
    ImmutableArray<ScanCandidate> Candidates);

public interface ILibrarySourcesStore
{
    Task<ImmutableArray<LibrarySource>> LoadAsync(CancellationToken cancellation);

    Task SaveAsync(ImmutableArray<LibrarySource> sources, CancellationToken cancellation);
}

public interface ISteamLibraryScanner
{
    Task<ScanResult> ScanAsync(PathObservation root, IEnumerable<ExistingInstallation> existing,
        CancellationToken cancellation);
}

public sealed class LibrarySourcesService(ILibrarySourcesStore store, IFilesystemIdentity identity,
    IScanFilesystem filesystem,
    BoundedScanner scanner, ISteamLibraryScanner steam, OfflineLibraryClient library) : IAsyncDisposable
{
    private readonly SemaphoreSlim queue = new(1);
    private readonly CancellationTokenSource lifetime = new();
    private readonly object gate = new();
    private ImmutableArray<LibrarySource> sources = [];
    private ImmutableArray<SourceScan> scans = [];
    private readonly Dictionary<string, DateTimeOffset> dirty = new(StringComparer.Ordinal);
    private bool loaded, closing;

    public ImmutableArray<LibrarySource> Sources { get { lock (gate) return sources; } }

    public ImmutableArray<SourceScan> Scans { get { lock (gate) return scans; } }

    // The status timer and source dialog read the same preview. Its three inputs are
    // immutable. Do not retain an old library or treat the preview as import authority.
    private (ImmutableArray<LibrarySource> Roots, ImmutableArray<SourceScan> Scans,
        WeakReference<LibrarySnapshot>? Library, ImmutableArray<ScanCandidate> Rows) preview;

    public ImmutableArray<ScanCandidate> Candidates
    {
        get
        {
            lock (gate)
            {
                if (scans.IsEmpty)
                {
                    preview = default;
                    return [];
                }
                var current = library.CurrentSnapshot;
                if (preview.Scans == scans && preview.Roots == sources && preview.Library is { } previous
                    && previous.TryGetTarget(out var saved) && ReferenceEquals(current, saved))
                    return preview.Rows;
                var rows = Visible(current?.Entries ?? []);
                preview = (sources, scans, current is null ? null : new(current), rows);
                return rows;
            }
        }
    }

    private ImmutableArray<ScanCandidate> Visible(ImmutableArray<LibraryEntry> games)
    {
        if (!scans.Any(scan => scan.Candidates.Any(c => c.Preflight.CanAttach))) return [];
        var known = games.SelectMany(e => e.Installations).Select(i => CanonicalPath(i.Folder))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        IEnumerable<ScanCandidate> Pending(SourceScan scan)
        {
            var root = sources.First(s => s.Id == scan.SourceId);
            var ignored = root.IgnoredCandidates.IsEmpty
                ? null
                : root.IgnoredCandidates.ToHashSet(StringComparer.Ordinal);
            return scan.Candidates.Where(c => c.Preflight.CanAttach
                && (root.Kind != LibrarySourceKind.Steam || root.ShowUnconfirmedSteam || c.SteamCatalogMatch)
                && !known.Contains(CanonicalPath(c.Folder.StoredPath)) &&
                !known.Contains(CanonicalPath(c.Folder.FinalPath))
                && ignored?.Contains(CandidateKey(root, c)) != true);
        }
        return [.. scans.SelectMany(Pending).DistinctBy(c => c.Folder.Identity).Take(ScanLimits.ImportCapacity)];
    }

    private static string CanonicalPath(string path)
    {
        var value = ScanDirectoryPolicy.DosPath(path);
        try
        {
            return Path.GetFullPath(value).Replace('/', '\\').TrimEnd('\\');
        }
        catch (ArgumentException)
        {
            return value.Replace('/', '\\').TrimEnd('\\');
        }
    }

    public async Task InitializeAsync(CancellationToken cancellation = default)
    {
        using var queueLease = await SemaphoreLease.EnterAsync(queue, cancellation).ConfigureAwait(false);
        if (closing || loaded) return;
        var result = await store.LoadAsync(cancellation).ConfigureAwait(false);
        Validate(result);
        lock (gate)
        {
            sources = result;
            loaded = true;
            foreach (var root in sources) dirty[root.Id] = DateTimeOffset.MinValue;
        }
    }

    public void Changed(string id, bool reconnected = false)
    {
        lock (gate)
        {
            if (closing || !sources.Any(x => x.Id == id && x.Watch)) return;
            // Check the gap while disconnected without resetting a real file event's debounce.
            if (reconnected)
                dirty.TryAdd(id, DateTimeOffset.MinValue);
            else dirty[id] = DateTimeOffset.UtcNow;
        }
    }

    public async Task AddAsync(string path, LibrarySourceKind kind, CancellationToken cancellation = default)
    {
        await InitializeAsync(cancellation).ConfigureAwait(false);
        using var queueLease = await SemaphoreLease.EnterAsync(queue, cancellation).ConfigureAwait(false);
        if (closing) throw new OperationCanceledException();
        var root = await Task.Run(() => identity.Inspect(path), cancellation).ConfigureAwait(false);
        if (!root.IsValid || root.Observation!.ViaReparsePoint || filesystem.IsForbiddenRoot(root.Observation))
            throw new InvalidDataException(UiText.Get("请选择可读取的库目录或数据盘，不能使用系统盘根目录、系统目录、网络共享根目录或目录链接。"));
        var prior = Sources;
        if (prior.Any(x => x.Root.Identity == root.Observation.Identity))
            throw new InvalidDataException("这个库目录已经添加。");
        // A whole data volume can be checked explicitly, but never watched recursively in the background.
        var next = prior.Add(new(Guid.NewGuid().ToString("D"), kind, root.Observation,
            !ScanDirectoryPolicy.IsDriveRoot(root.Observation)));
        Validate(next);
        await store.SaveAsync(next, cancellation).ConfigureAwait(false);
        lock (gate)
        {
            sources = next;
            dirty[next[^1].Id] = DateTimeOffset.MinValue;
        }
    }

    public async Task ConfigureAsync(string id, bool? watch, CancellationToken cancellation = default)
    {
        using var queueLease = await SemaphoreLease.EnterAsync(queue, cancellation).ConfigureAwait(false);
        if (closing || !loaded) throw new OperationCanceledException();
        var prior = Sources;
        var root = prior.FirstOrDefault(x => x.Id == id) ?? throw new InvalidDataException("库目录不存在。");
        if (watch == true && ScanDirectoryPolicy.IsDriveRoot(root.Root))
            throw new InvalidDataException(UiText.Get("数据盘根目录仅支持手动检查；自动检查请选择具体游戏库文件夹。"));
        var next = watch is null ? prior.Remove(root) : prior.Replace(root, root with { Watch = watch.Value });
        await store.SaveAsync(next, cancellation).ConfigureAwait(false);
        lock (gate)
        {
            sources = next;
            dirty.Remove(id);
            scans = scans.RemoveAll(x => x.SourceId == id);
            if (watch == true) dirty[id] = DateTimeOffset.MinValue;
        }
    }

    private static string CandidateKey(LibrarySource source, ScanCandidate candidate)
        => Sha256Hex.Json(new[] { source.Id,
            CanonicalPath(candidate.Folder.FinalPath).ToUpperInvariant(), candidate.Folder.Identity.Volume,
            candidate.Folder.Identity.FileId, candidate.SteamAppId ?? "" });

    public async Task IgnoreAsync(ImmutableArray<ScanCandidate> selected, CancellationToken cancellation = default)
    {
        if (selected.IsDefaultOrEmpty || selected.Length > ScanLimits.ImportCapacity)
            throw new InvalidDataException("请选择要忽略的新安装。");
        using var queueLease = await SemaphoreLease.EnterAsync(queue, cancellation).ConfigureAwait(false);
        if (closing || !loaded) throw new OperationCanceledException();
        var available = Candidates.ToHashSet();
        if (selected.Select(c => c.Id).Distinct().Count() != selected.Length
            || selected.Any(c => !available.Contains(c)))
            throw new InvalidDataException("新安装列表已变化，请重新检查后选择。");
        var selectedFolders = selected.Select(c => c.Folder.Identity).ToHashSet();
        var prior = Sources;
        var next = prior;
        foreach (var source in prior)
        {
            var inSource = Scans.FirstOrDefault(s => s.SourceId == source.Id)?.Candidates ?? [];
            // One visible installation may have been discovered by overlapping roots.
            // Persist each source's own key so its duplicate cannot reappear after dismissal.
            var ignored = inSource.Where(c => selectedFolders.Contains(c.Folder.Identity)).ToImmutableArray();
            if (ignored.IsEmpty) continue;
            await Task.Run(() =>
            {
                identity.Revalidate(source.Root);
                foreach (var candidate in ignored)
                {
                    cancellation.ThrowIfCancellationRequested();
                    identity.Revalidate(candidate.Folder);
                }
            }, cancellation).ConfigureAwait(false);
            next = next.Replace(source, source with
            {
                IgnoredCandidates = [.. source.IgnoredCandidates.Concat(ignored.Select(c => CandidateKey(source, c)))
                    .Distinct(StringComparer.Ordinal)]
            });
        }
        await SaveDiscoveryAsync(next, cancellation).ConfigureAwait(false);
    }

    public async Task ConfigureDiscoveryAsync(string id, bool? showUnconfirmedSteam = null,
        bool restoreIgnored = false, CancellationToken cancellation = default)
    {
        using var queueLease = await SemaphoreLease.EnterAsync(queue, cancellation).ConfigureAwait(false);
        if (closing || !loaded) throw new OperationCanceledException();
        var prior = Sources;
        var source = prior.FirstOrDefault(s => s.Id == id) ?? throw new InvalidDataException("库目录不存在。");
        if (showUnconfirmedSteam is not null && source.Kind != LibrarySourceKind.Steam)
            throw new InvalidDataException("仅 Steam 库支持作品类型筛选。");
        var next = prior.Replace(source, source with
        {
            ShowUnconfirmedSteam = showUnconfirmedSteam ?? source.ShowUnconfirmedSteam,
            IgnoredCandidates = restoreIgnored ? [] : source.IgnoredCandidates
        });
        await SaveDiscoveryAsync(next, cancellation).ConfigureAwait(false);
    }

    // Ignoring a candidate or changing a Steam filter only reprojects completed scans.
    private async Task SaveDiscoveryAsync(ImmutableArray<LibrarySource> next, CancellationToken cancellation)
    {
        Validate(next);
        await store.SaveAsync(next, cancellation).ConfigureAwait(false);
        lock (gate) sources = next;
    }

    // Only a manual check should queue behind a running scan. A skipped periodic
    // check must not advance the shell's last-completed timestamp.
    public async Task<bool> ScanAsync(SourceScanReason reason, CancellationToken cancellation = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cancellation);
        using var turn = reason == SourceScanReason.Manual
            ? await SemaphoreLease.EnterAsync(queue, linked.Token).ConfigureAwait(false)
            : SemaphoreLease.TryEnter(queue, linked.Token);
        if (turn is null || closing || !loaded) return false;

        foreach (var source in Sources)
        {
            if (!source.Watch && reason is SourceScanReason.WatchChange or SourceScanReason.Periodic) continue;
            // Take only work known at the start. A file event or reconnect during
            // I/O must stay queued even if it has the same timestamp.
            DateTimeOffset stamp;
            bool changed;
            lock (gate)
            {
                changed = dirty.TryGetValue(source.Id, out stamp);
                if (reason == SourceScanReason.WatchChange &&
                    (!changed || DateTimeOffset.UtcNow - stamp < TimeSpan.FromSeconds(3))) continue;
                dirty.Remove(source.Id);
            }

            try
            {
                var result = await ScanSourceAsync(source, linked.Token).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                lock (gate) scans = scans.RemoveAll(x => x.SourceId == source.Id).Add(result);
            }
            catch
            {
                // Preserve an interrupted check without overwriting a newer event.
                lock (gate)
                    if (changed) dirty.TryAdd(source.Id, stamp);
                throw;
            }
        }
        return true;
    }

    private async Task<SourceScan> ScanSourceAsync(LibrarySource source, CancellationToken token)
    {
        var existing = TransactionalLibrary.Existing(library.CurrentSnapshot?.Entries ?? []);
        var probe = await Task.Run(() => identity.Inspect(source.Root.StoredPath), token).ConfigureAwait(false);
        if (!probe.IsValid)
            return new(source.Id, ScanStatus.Failed, "库目录离线或无权访问；已有书架保留。", []);
        if (!probe.Matches(source.Root))
            return new(source.Id, ScanStatus.Failed, "库目录身份已改变；请移除后重新选择此目录。", []);

        var scan = source.Kind == LibrarySourceKind.Steam
            ? await steam.ScanAsync(source.Root, existing, token).ConfigureAwait(false)
            : await Task.Run(() => scanner.ScanSource(source.Root, new InstallationSurvey(identity, existing, token),
                ScanLimits.Default, token), token).ConfigureAwait(false);

        var message = scan.Message;
        if (source.Kind == LibrarySourceKind.Steam && scan.Status is ScanStatus.Completed or ScanStatus.NoCandidates)
        {
            var matched = scan.Candidates.Count(c => c.SteamCatalogMatch);
            message = $"目录已收录 {matched} 个，作品类型未确认 {scan.Candidates.Length - matched} 个。";
        }
        if (scan.IsPartial) message += " 部分项目未能检查。";
        return new(source.Id, scan.Status, message, scan.Candidates);
    }

    public static void Validate(ImmutableArray<LibrarySource> value)
    {
        if (value.IsDefault || value.Length > 16 || value.Any(x => x is null || x.Root is null) ||
            value.Select(x => x.Id).Distinct().Count() != value.Length ||
            value.Select(x => x.Root.Identity).Distinct().Count() != value.Length)
            throw new InvalidDataException("最多管理 16 个不同的库目录。");
        if (value.Any(x => x.IgnoredCandidates.IsDefault) || value.Sum(x => x.IgnoredCandidates.Length) > 2000)
            throw new InvalidDataException("忽略记录最多保存 2000 项，请先恢复部分记录。");
        foreach (var x in value)
            if (!Guid.TryParseExact(x.Id, "D", out _) || !Enum.IsDefined(x.Kind) || x.Root is null ||
                !x.Root.IsDirectory || x.Root.ViaReparsePoint || x.Root.StoredPath.Length > 32768 ||
                x.Root.Identity is null
                || x.Kind != LibrarySourceKind.Steam && x.ShowUnconfirmedSteam ||
                x.Watch && ScanDirectoryPolicy.IsDriveRoot(x.Root)
                || x.IgnoredCandidates.Distinct(StringComparer.Ordinal).Count() != x.IgnoredCandidates.Length
                || x.IgnoredCandidates.Any(k => !Sha256Hex.IsUpper(k)))
                throw new InvalidDataException("库目录记录无效。");
    }

    private Task? disposal;

    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposal is not null) return new(disposal);
            closing = true;
            lifetime.Cancel();
            return new(disposal = Drain());
        }
        async Task Drain()
        {
            await queue.WaitAsync().ConfigureAwait(false);
            queue.Release();
            lifetime.Dispose();
        }
    }
}
