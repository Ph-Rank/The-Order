using System.Collections.Immutable;
using TheOrder.Platform.Windows;
using TheOrder.Presentation;
using TheOrder.WinUI.Views;

namespace TheOrder.WinUI;

internal sealed class LibraryFolders(MainWindow shell, LibrarySourcesService sources, FilesViewModel files)
{
    internal LibrarySourcesService Sources => sources;
    private readonly WindowsLibrarySourcesWatcher sourceWatcher = new(sources);
    internal Task Pending { get; private set; } = Task.CompletedTask;
    private DateTimeOffset lastFullSourceScan;
    private string? sourceError;

    internal async Task InitializeAsync()
    {
        if (shell.Stopping) return;
        try
        {
            await sources.InitializeAsync(shell.Lifetime);
            if (shell.Stopping) return;
            sourceWatcher.Refresh();
            if (!sources.Sources.IsEmpty) shell.StatusView.SetTask("source-scan", "检查游戏库目录", "");
            if (await sources.ScanAsync(SourceScanReason.Startup, shell.Lifetime))
                lastFullSourceScan = DateTimeOffset.UtcNow;
        }
        catch (OperationCanceledException) { }
        catch (Exception)
        {
            sourceError = "库目录配置无法读取，原文件已保留。";
        }
        finally
        {
            shell.StatusView.ClearTask("source-scan");
        }
        if (shell.Stopping) return;
        ShowSourceState();
        shell.Schedule(TimeSpan.FromSeconds(4), async (_, _) =>
        {
            if (!shell.Stopping && Pending.IsCompleted) await (Pending = CheckSourcesAsync());
        });
        shell.UpdateRecentGames();
    }

    private async Task CheckSourcesAsync()
    {
        try
        {
            sourceWatcher.Refresh();
            var reason = DateTimeOffset.UtcNow - lastFullSourceScan >= TimeSpan.FromMinutes(15)
                ? SourceScanReason.Periodic
                : SourceScanReason.WatchChange;
            if (await sources.ScanAsync(reason, shell.Lifetime) && reason == SourceScanReason.Periodic)
                lastFullSourceScan = DateTimeOffset.UtcNow;
            if (!shell.Stopping)
            {
                ShowSourceState();
                shell.UpdateRecentGames();
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            if (!shell.Stopping)
            {
                sourceError = "库目录检查未完成，已有书架保留。";
                ShowSourceState();
            }
        }
    }

    // A background scan can finish between rendering a notice and clicking "ignore".
    // Send the offered batch through the service's revalidation, never a newer batch.
    private ImmutableArray<ScanCandidate> announced = [];

    internal void ShowSourceState(bool clearError = false)
    {
        if (clearError) sourceError = null;
        announced = sources.Candidates;
        var count = announced.Length;
        shell.StatusView.SetNotice("source-discovery", count > 0
            ? new("自动发现游戏", $"发现 {count} 个可导入的新游戏。", InfoBarSeverity.Informational,
                new("选择要导入的游戏", ReviewDiscoveredGamesAsync, "ReviewStatusDiscovery"),
                new("忽略这批", IgnoreStatusDiscoveryAsync, "IgnoreStatusDiscovery"))
            : null);
        shell.StatusView.SetNotice("source-error", sourceError is null ? null
            : new("游戏文件夹检查", sourceError, InfoBarSeverity.Error, new("查看文件夹设置", OpenSourcesAsync)));
    }

    internal async Task ReviewDiscoveredGamesAsync()
    {
        if (shell.Stopping || shell.CommandsBlocked || shell.Navigating || !shell.ViewModel.CanEdit || !await shell.ResolveUnsavedAsync())
            return;
        if (shell.Stopping || shell.CommandsBlocked || shell.Navigating || sources.Candidates is not { IsEmpty: false } pending)
            return;
        files.ReviewDiscovered(pending);
        await shell.Navigate(WorkspacePage.Import);
    }

    internal Task IgnoreStatusDiscoveryAsync()
        => announced.IsEmpty ? Task.CompletedTask : IgnoreDiscoveredAsync(announced);

    internal async Task IgnoreDiscoveredAsync(ImmutableArray<ScanCandidate> candidates)
    {
        if (shell.Stopping || shell.CommandsBlocked) return;
        try
        {
            await sources.IgnoreAsync(candidates, shell.Lifetime);
            sourceError = null;
            if (shell.ViewModel.Page == WorkspacePage.Import && files.IsSourceDiscovery)
                files.ReviewDiscovered(sources.Candidates);
        }
        catch (Exception e) when (e is not (InvalidDataException or OperationCanceledException))
        {
            sourceError = "忽略记录未能保存，请重新检查库目录后重试。";
            throw;
        }
        finally
        {
            if (!shell.Stopping) ShowSourceState();
        }
    }

    internal Task OpenSourcesAsync() => shell.Dialogs.OpenAsync(ShowSourcesAsync);

    private async Task ShowSourcesAsync(CancellationToken token)
    {
        if (!await shell.ResolveUnsavedAsync() || token.IsCancellationRequested) return;
        var folders = new LibraryFolderDialog(shell, sources, sourceWatcher, token, sourceError);
        var dialog = shell.DialogOwner.ReadingDialog("自动发现游戏", folders.Content);
        dialog.Closing += (_, _) => shell.Dialogs.Panel.Cancel();
        try
        {
            await sources.InitializeAsync(token);
            folders.Refresh();
            if (!token.IsCancellationRequested) await dialog.ShowInShellAsync();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }
        catch (Exception)
        {
            sourceError = "库目录配置无法读取，原文件已保留。";
            ShowSourceState();
        }

        if (folders.RequestedImport && !shell.Stopping && !shell.CommandsBlocked)
        {
            files.ReviewDiscovered(sources.Candidates);
            await shell.Navigate(WorkspacePage.Import);
        }
    }

    internal ValueTask DisposeAsync()
    {
        sourceWatcher.Dispose();
        return sources.DisposeAsync();
    }
}
