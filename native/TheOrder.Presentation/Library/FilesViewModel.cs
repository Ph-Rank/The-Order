using System.Collections.Immutable;
using TheOrder.Domain;

namespace TheOrder.Presentation;

public enum ImportStage { Idle, Scanning, Review, NoCandidates, Cancelled, Failed, Completed }

public sealed class FilesViewModel(IOfflineFilesClient client, WorkspaceViewModel workspace) : ObservableState,
    IAsyncDisposable
{
    public Func<string, Task>? InstallationsCommitted { get; set; }
    private CancellationTokenSource? scanCancellation;
    private readonly ViewOperations operations = new();
    private Task mutation = Task.CompletedTask;
    private long detailGeneration;

    public ImportStage Stage { get; private set; }
    public string ScanMessage { get; private set; } = "";
    public ScanProgress? Progress { get; private set; }
    public string? ScanRoot { get; private set; }
    public IReadOnlyList<ScanCandidate> Candidates { get; private set; } = Array.Empty<ScanCandidate>();
    public bool IsScanning => Stage == ImportStage.Scanning;
    private ImmutableArray<ScanCandidate> importSelection = [];

    public ImmutableArray<ScanCandidate> SelectedImportCandidates => importSelection;
    public int SelectedImportCount => importSelection.Length;
    public bool CanImportSelection => Stage == ImportStage.Review && !importSelection.IsEmpty;
    public bool CanSelectImportItems => Stage == ImportStage.Review &&
        Candidates.Any(c => c.Preflight?.CanAttach == true);
    public bool HasScanRoot => !string.IsNullOrEmpty(ScanRoot);
    public bool CanRetryScan => HasScanRoot && !IsScanning;
    public bool HasImportResult => Stage == ImportStage.Completed;
    public bool HasCandidates => Candidates.Count > 0;
    public bool IsSourceDiscovery => ScanRoot is null && Stage == ImportStage.Review;
    public InstallationView? Installations { get; private set; }
    public string? GameId { get; private set; }
    public InstallationDraft? Draft { get; private set; }
    public bool HasDraft => Draft is not null;
    public string InstallationMessage { get; private set; } = "";
    public string LastPreflight { get; private set; } = "";
    public Func<ImmutableArray<string>, Task>? RecognizeImported { get; set; }

    public Task ScanAsync(string root)
    {
        if (operations.Stopped || IsScanning || !workspace.CanEdit) return Task.CompletedTask;
        scanCancellation?.Dispose();
        scanCancellation = CancellationTokenSource.CreateLinkedTokenSource(operations.Token);
        return operations.Run(() => ScanCore(root, scanCancellation.Token));
    }

    private async Task ScanCore(string root, CancellationToken cancellation)
    {
        ScanRoot = root;
        Progress = null;
        Stage = ImportStage.Scanning;
        Candidates = Array.Empty<ScanCandidate>();
        importSelection = [];
        workspace.SetScanning(true);
        ScanMessage = UiText.Get("正在扫描…可以取消。");
        NotifyScan();
        try
        {
            var progress = new Progress<ScanProgress>(p =>
            {
                if (operations.Stopped || !IsScanning || scanCancellation?.Token != cancellation) return;
                Progress = p;
                ScanMessage = UiText.Format($"已检查 {p.Directories} 个文件夹，找到 {p.Candidates} 个含启动文件的文件夹。");
                Changed(nameof(Progress));
                Changed(nameof(ScanMessage));
            });
            var result = await client.ScanAsync(root, progress, cancellation);
            if (operations.Stopped) return;
            Stage = result.Status switch
            {
                ScanStatus.Completed => ImportStage.Review,
                ScanStatus.NoCandidates => ImportStage.NoCandidates,
                ScanStatus.Cancelled => ImportStage.Cancelled,
                _ => ImportStage.Failed
            };
            Candidates = Stage == ImportStage.Review ? result.Candidates : Array.Empty<ScanCandidate>();
            Progress = result.Progress;
            ScanMessage = result.Status switch
            {
                ScanStatus.Completed when !result.IsPartial =>
                    UiText.Format($"找到 {Candidates.Count} 个含启动文件的文件夹，请勾选要加入书架的游戏。"),
                ScanStatus.NoCandidates when !result.IsPartial =>
                    UiText.Get("没有找到可导入的游戏。请选择包含游戏 exe、cmd 或 bat 的文件夹；压缩包需先解压。"),
                ScanStatus.Cancelled => UiText.Get("扫描已取消，尚未加入任何游戏。可以重新扫描或选择其他文件夹。"),
                _ => result.Message
            };
            if (!result.Warnings.IsEmpty) ScanMessage += UiText.Get(" 部分文件夹无法读取，可检查权限后重新扫描。");
        }
        catch (OperationCanceledException)
        {
            Stage = ImportStage.Cancelled;
            ScanMessage = UiText.Get("扫描已取消，尚未加入任何游戏。可以重新扫描或选择其他文件夹。");
        }
        catch (Exception)
        {
            Stage = ImportStage.Failed;
            ScanMessage = UiText.Get("扫描未完成，请检查目录权限后重试。");
        }
        finally
        {
            workspace.SetScanning(false);
            NotifyScan();
        }
    }

    private void NotifyScan()
    {
        Changed(nameof(Stage));
        Changed(nameof(ScanMessage));
        Changed(nameof(Progress));
        Changed(nameof(Candidates));
        Changed(nameof(IsScanning));
        Changed(nameof(IsSourceDiscovery));
        Changed(nameof(ScanRoot));
        Changed(nameof(HasScanRoot));
        Changed(nameof(CanRetryScan));
        Changed(nameof(HasImportResult));
        Changed(nameof(HasCandidates));
        Changed(nameof(CanSelectImportItems));
        NotifyImportSelection();
    }

    public void SelectForImport(IEnumerable<ScanCandidate> selected)
    {
        var requested = selected.ToHashSet();
        importSelection = Stage == ImportStage.Review
            ? [.. Candidates.Where(c => c.Preflight?.CanAttach == true && requested.Contains(c))]
            : [];
        NotifyImportSelection();
    }

    private void NotifyImportSelection()
    {
        Changed(nameof(SelectedImportCandidates));
        Changed(nameof(SelectedImportCount));
        Changed(nameof(CanImportSelection));
    }

    public void CancelScan() => scanCancellation?.Cancel();

    public void ReviewDiscovered(ImmutableArray<ScanCandidate> candidates)
    {
        if (operations.Stopped || IsScanning || !workspace.CanEdit) return;
        ScanRoot = null;
        Stage = candidates.IsEmpty ? ImportStage.NoCandidates : ImportStage.Review;
        Candidates = candidates;
        importSelection = [];
        Progress = null;
        ScanMessage = candidates.IsEmpty
            ? "当前没有待导入的游戏。已忽略的游戏可在“自动发现游戏”中恢复提醒。"
            : $"发现 {candidates.Length} 个尚未加入书架的游戏，请勾选要导入的项目。";
        NotifyScan();
    }

    public Task RetryScanAsync() => ScanRoot is { } root ? ScanAsync(root) : Task.CompletedTask;

    private Task Track(Func<Task> action) => mutation.IsCompleted
        ? ViewCommand.Track(ref mutation, () => operations.Run(action)) : mutation;

    public Task WaitForMutationAsync() => mutation;

    public Task ImportAsync(ImmutableArray<ScanCandidate> selected) => Track(() => ImportCore(selected));

    private async Task ImportCore(ImmutableArray<ScanCandidate> selected)
    {
        if (Stage != ImportStage.Review || selected.IsEmpty) return;
        var result = await workspace.ApplyLibraryChangeAsync(token => client.ImportAsync(selected, token));
        ScanMessage = result.Message;
        if (result.IsCommitted)
        {
            Stage = ImportStage.Completed;
            Candidates = Array.Empty<ScanCandidate>();
            importSelection = [];
        }
        NotifyScan();
        if (result.IsCommitted && !result.ImportedGameIds.IsDefaultOrEmpty && !operations.Stopped &&
            RecognizeImported is { } recognize)
        {
            try
            {
                await recognize(result.ImportedGameIds);
            }
            catch (Exception)
            {
                ScanMessage += UiText.Get(" 导入已保存，但自动识别未能启动，请在作品详情中重新识别，或在设置中补全缺失资料。");
                NotifyScan();
            }
        }
    }

    // A launch from Details may resolve a missing executable without opening
    // the folder editor. Keep the current default if it belongs to another folder.
    public Task<ClientResult> ChooseExecutableAsync(GameDetails details, Installation folder, string path)
    {
        var preferred = details.Entry.PreferredInstallationId;
        var input = new InstallationInput(folder with { Executable = path },
            preferred is null || preferred == folder.Id);
        return workspace.ApplyLibraryChangeAsync(token => client.SaveAsync(details, input, token),
            details.Id, preserveSelection: true);
    }

    public Task<ClientResult> ChangeCoverAsync(GameDetails details, string? path) =>
        workspace.ApplyLibraryChangeAsync(token => client.CoverAsync(details, path, token), details.Id);

    public Task LoadInstallationsAsync(string id) => operations.Run(() => ReadInstallationsAsync(id, null));

    private async Task ReadInstallationsAsync(string id, string? committed)
    {
        var generation = ++detailGeneration;
        GameId = id;
        Draft = null;
        Installations = null;
        InstallationMessage = committed ?? "";
        if (committed is null) NotifyInstallations();
        try
        {
            var result = await client.InstallationsAsync(id, operations.Token);
            if (operations.Stopped || generation != detailGeneration) return;
            Installations = result;
            if (committed is not null && InstallationsCommitted is { } refreshLaunch)
                await refreshLaunch(id);
        }
        catch (Exception)
        {
            if (operations.Stopped || generation != detailGeneration) return;
            InstallationMessage = committed is null ? UiText.Get("安装信息未能读取，请重新打开。")
                : committed + UiText.Get(" 已保存，但安装界面刷新失败，请重新打开；不要重复提交。");
        }
        if (!operations.Stopped && generation == detailGeneration) NotifyInstallations();
    }

    public void Edit(InstallationRow? row)
    {
        if (!workspace.CanEdit || Draft is not null) return;
        Draft = new(row);
        NotifyInstallations();
    }

    public void CancelDraft()
    {
        Draft = null;
        NotifyInstallations();
    }

    public Task SaveAsync() => Track(() => Draft is { } draft
        ? CommitAsync(draft, client.SaveAsync, draft.Input) : Task.CompletedTask);

    public Task RemoveAsync(InstallationRow row) =>
        Track(() => CommitAsync(null, client.RemoveAsync, row.Installation.Id));

    public Task PreferAsync(InstallationRow row) =>
        Track(() => CommitAsync(null, client.PreferAsync, row.Installation.Id));

    private async Task CommitAsync<T>(InstallationDraft? draft,
        Func<GameDetails, T, CancellationToken, Task<ClientResult>> write, T input)
    {
        if (Installations is not { } view || draft != Draft) return;
        var generation = detailGeneration;
        var result = await workspace.ApplyLibraryChangeAsync(token => write(view.Details, input, token));
        if (operations.Stopped || generation != detailGeneration || draft != Draft) return;
        if (draft is not null) LastPreflight = result.Outcome.ToString();
        if (result.IsCommitted)
            await ReadInstallationsAsync(view.Details.Id, result.Message);
        else
        {
            InstallationMessage = result.Message;
            NotifyInstallations();
        }
    }

    private void NotifyInstallations()
    {
        Changed(nameof(Installations));
        Changed(nameof(Draft));
        Changed(nameof(HasDraft));
        Changed(nameof(InstallationMessage));
        Changed(nameof(LastPreflight));
    }

    public async ValueTask DisposeAsync()
    {
        if (operations.Stopped) return;
        await operations.DisposeAsync();
        scanCancellation?.Dispose();
    }
}
