namespace TheOrder.Application;

public sealed record PreparedInstallation(Installation Value, PathObservation Folder,
    PathObservation? Executable, PathObservation? WorkingDirectory,
    PathObservation? ReviewedCandidate = null);

public sealed record LocalImportItem(string Name, PreparedInstallation Installation,
    ImmutableArray<PathObservation> Executables);

public sealed partial class TransactionalLibrary
{
    private void AssertInstallations(GameDetails details, LibraryEntry entry)
    {
        RequireVersion(entry.Id, details.Version);
        if (details.Entry.PreferredInstallationId != entry.PreferredInstallationId ||
            details.Entry.Installations.Length != entry.Installations.Length
            || !details.Entry.Installations.Zip(entry.Installations).All(p => p.First.SameFacts(p.Second)))
            throw new StaleLibraryRequestException();
    }

    public Task<CommitResult<LibraryEntry>> SaveInstallationAsync(GameDetails details, PreparedInstallation prepared,
        bool makePreferred, IFilesystemIdentity filesystem, CancellationToken cancellation = default)
    {
        void CheckFolder()
        {
            var existing = Existing(current.Entries, prepared.Value.Id, details.Id);
            var check = CheckInstallation(prepared, filesystem,
                new InstallationSurvey(filesystem, existing, cancellation), cancellation);
            if (!check.CanAttach) throw new InvalidDataException(check.Path.Message);
        }

        return MutateEntry(details.Id, entry =>
        {
            AssertInstallations(details, entry);
            CheckFolder();
            var old = entry.Installations.FirstOrDefault(i => i.Id == prepared.Value.Id);
            var items = old is null
                ? entry.Installations.Add(prepared.Value)
                : entry.Installations.Replace(old, prepared.Value);
            var preferred = makePreferred ||
                !items.Any(i => i.Id == entry.PreferredInstallationId && i.Executable is not null)
                ? prepared.Value.Id
                : entry.PreferredInstallationId;
            return entry with { Installations = items, PreferredInstallationId = preferred };
        }, cancellation, precommit: CheckFolder);
    }

    private static LibraryEntry WithoutInstallation(LibraryEntry entry, string id)
    {
        var old = entry.Installations.FirstOrDefault(i => i.Id == id) ??
            throw new InvalidDataException(UiText.Get("安装不存在。"));
        return entry with
        {
            Installations = entry.Installations.Remove(old),
            PreferredInstallationId = entry.PreferredInstallationId == id ? null : entry.PreferredInstallationId
        };
    }

    public Task<CommitResult<LibraryEntry>> RemoveInstallationAsync(GameDetails details,
        string installationId, CancellationToken cancellation = default)
        => MutateEntry(details.Id, entry =>
        {
            AssertInstallations(details, entry);
            return WithoutInstallation(entry, installationId);
        }, cancellation);

    public Task<CommitResult<LibraryEntry>> PreferInstallationAsync(GameDetails details,
        string installationId, CancellationToken cancellation = default)
        => MutateEntry(details.Id, entry =>
        {
            AssertInstallations(details, entry);
            if (!entry.Installations.Any(i => i.Id == installationId))
                throw new InvalidDataException(UiText.Get("安装不存在。"));
            return entry with { PreferredInstallationId = installationId };
        }, cancellation);

    public Task<CommitResult<(ImmutableArray<string> GameIds, int Skipped)>> ImportLocalAsync(
        ImmutableArray<LocalImportItem> items, IFilesystemIdentity filesystem, CancellationToken cancellation = default)
    {
        var accepted = new List<LocalImportItem>();
        return Mutate(games =>
        {
            if (items.Length is < 1 or > ScanLimits.ImportCapacity)
                throw new InvalidDataException(UiText.Format($"请选择 1 至 {ScanLimits.ImportCapacity} 个候选。"));
            var builder = games.ToBuilder();
            var added = ImmutableArray.CreateBuilder<string>(items.Length);
            var observed = ObserveLibrary();
            foreach (var item in items)
            {
                if (!Admit(item, observed, skipDuplicates: true)) continue;
                var location = item.Installation.Value;
                var id = newId();
                added.Add(id);
                builder.Add(new LibraryEntry(id, item.Name, now())
                {
                    Installations = [location],
                    PreferredInstallationId = location.Id
                });
                accepted.Add(item);
            }
            // The writer knows exactly which rows this operation added, even if another
            // transaction publishes a new snapshot before the caller resumes.
            return (builder.ToImmutable(), (added.ToImmutable(), items.Length - added.Count));
        }, cancellation, precommit: () =>
        {
            var observed = ObserveLibrary();
            foreach (var item in accepted) Admit(item, observed, skipDuplicates: false);
        });

        InstallationSurvey ObserveLibrary() => new(filesystem, Existing(current.Entries), cancellation);

        bool Admit(LocalImportItem item, InstallationSurvey observed, bool skipDuplicates)
        {
            cancellation.ThrowIfCancellationRequested();
            ValidateCandidate(item, filesystem);
            var check = CheckInstallation(item.Installation, filesystem, observed, cancellation,
                reviewedCandidate: true);
            if (skipDuplicates && !check.Overlap && check.Duplicate is not null) return false;
            if (!check.CanAttach) throw new InvalidDataException(check.Path.Message);
            var location = item.Installation.Value;
            observed.Admit(new("candidate", item.Name, location.Id, location.Folder), check.Path);
            return true;
        }
    }

    private static void ValidateCandidate(LocalImportItem item, IFilesystemIdentity filesystem)
    {
        if (item.Installation.ReviewedCandidate is not { } original ||
            !PathObservation.SameObservation(original, item.Installation.Folder))
            throw new CandidateStaleException();
        filesystem.Revalidate(original, reviewedCandidate: true);
        if (item.Executables.IsDefault || item.Executables.Length is < 1 or > 200)
            throw new InvalidDataException(UiText.Get("候选必须含有 1 至 200 个游戏 exe 或启动脚本（cmd、bat）。"));
        var expected = item.Executables.Length == 1 ? item.Executables[0].StoredPath : null;
        if (item.Installation.Value.Executable is not null && item.Installation.Value.Executable != expected)
            throw new InvalidDataException(UiText.Get("导入候选中的启动程序必须是唯一候选文件；也可留空，在首次启动时选择。"));
        foreach (var executable in item.Executables)
        {
            if (executable.IsDirectory ||
                !LaunchFileRules.CanImport(Path.GetFileName(executable.StoredPath)) ||
                !PathObservation.Within(executable.FinalPath, item.Installation.Folder.FinalPath)
                || !string.Equals(Path.GetDirectoryName(executable.FinalPath), item.Installation.Folder.FinalPath,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(UiText.Get("候选启动文件必须位于游戏根目录。"));
            filesystem.Revalidate(executable);
        }
    }

    // Capture the immutable revision at the call site. Enumerate it on the scan worker.
    public static IEnumerable<ExistingInstallation> Existing(ImmutableArray<LibraryEntry> games,
        string? exceptInstall = null, string? exceptGame = null)
    {
        foreach (var game in games)
            foreach (var install in game.Installations)
                if (install.Id != exceptInstall || game.Id != exceptGame)
                    yield return new(game.Id, game.Name, install.Id, install.Folder);
    }

    private static InstallationPreflight CheckInstallation(PreparedInstallation item, IFilesystemIdentity filesystem,
        InstallationSurvey existing, CancellationToken cancellation, bool reviewedCandidate = false)
    {
        if (item.Value.Folder != item.Folder.StoredPath || !item.Folder.IsDirectory ||
            item.Value.Executable != item.Executable?.StoredPath
            || item.Value.WorkingDirectory != item.WorkingDirectory?.StoredPath
            || item.Executable is not null && !LaunchSelection.ValidExecutable(item.Folder, item.Executable)
            || item.WorkingDirectory is not null &&
                !LaunchSelection.ValidWorkingDirectory(item.Folder, item.WorkingDirectory))
            throw new InvalidDataException(UiText.Get("安装检查结果与待保存路径不一致。"));
        if (item.Executable is not null) filesystem.Revalidate(item.Executable);
        if (item.WorkingDirectory is not null) filesystem.Revalidate(item.WorkingDirectory);
        // Compare the exact observation we verified, without resolving the path again.
        var folder = filesystem.Revalidate(item.Folder, reviewedCandidate);
        return existing.Compare(folder, cancellation);
    }

    // Installation is an already-authorized value, never an instruction to scan/open/execute a path.
    public Task<CommitResult<LibraryEntry>> AddInstallationAsync(string id, Installation installation,
        RequestToken token, CancellationToken cancellation = default)
        => Mutate(games =>
        {
            AssertToken(id, token);
            var e = Find(id);
            var key = codec.InstallationKey(installation.Folder);
            foreach (var known in games.SelectMany(g => g.Installations).Select(i => codec.InstallationKey(i.Folder)))
                if (key == known || key.StartsWith(known.TrimEnd('\\') + "\\", StringComparison.Ordinal) ||
                    known.StartsWith(key.TrimEnd('\\') + "\\", StringComparison.Ordinal))
                    throw new InvalidDataException(UiText.Get("安装目录重复或范围重叠。"));
            var preferred = e.Installations.Any(i => i.Id == e.PreferredInstallationId && i.Executable is not null)
                ? e.PreferredInstallationId
                : installation.Id;
            var changed = e with
            {
                Installations = e.Installations.Add(installation),
                PreferredInstallationId = preferred
            };
            return (games.SetItem(EntryIndex(id), changed), changed);
        }, cancellation);

    // Removing an installation only changes the library. Game files are never deleted.
    public Task<CommitResult<LibraryEntry>> RemoveInstallationAsync(string id, string installationId,
        CancellationToken cancellation = default)
        => MutateEntry(id, entry => WithoutInstallation(entry, installationId), cancellation);
}
