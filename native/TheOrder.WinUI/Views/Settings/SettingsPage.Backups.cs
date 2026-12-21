using System.Collections.Immutable;
using TheOrder.Application.Migrations;
using TheOrder.Infrastructure.Migration;
using Microsoft.Windows.Storage.Pickers;

using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

public sealed partial class SettingsPage
{
    // Only one picker/preview can own the shell's dialog slot. An OS picker may
    // outlive this page even if the user returns to the same page instance.
    private CancellationTokenSource? transfer;
    private ContentDialog? transferDialog;

    internal void CancelTransfer()
    {
        transfer?.Cancel();
        transferDialog?.Hide();
        Migration.Cancel();
    }

    private async void RunTransfer(bool allowed, Func<CancellationToken, Task> action)
    {
        if (!allowed || transfer is not null || !IsLoaded) return;
        using var owner = new CancellationTokenSource();
        transfer = owner;
        SynchronizeMigration();
        try
        {
            if (await shell.ResolveUnsavedAsync() && !owner.IsCancellationRequested)
                await action(owner.Token);
        }
        catch (OperationCanceledException) when (owner.IsCancellationRequested) { }
        catch
        {
            ViewModel.ReportUnexpected();
        }
        finally
        {
            owner.Cancel();
            transfer = null;
            SynchronizeMigration();
        }
    }

    private async Task<ContentDialogResult> ShowTransferAsync(ContentDialog dialog)
    {
        transferDialog = dialog;
        try
        {
            return await dialog.ShowInShellAsync();
        }
        finally
        {
            transferDialog = null;
        }
    }

    private async void OnAutomaticBackup(object sender, RoutedEventArgs e)
    {
        var backups = Settings.Backups;
        if (backups.CanChangeAutomatic && AutomaticBackup.IsOn != backups.Automatic)
            await backups.SetAutomaticAsync(AutomaticBackup.IsOn);
    }

    private void OnExportBackup(object sender, RoutedEventArgs e) =>
        RunTransfer(Settings.Backups.CanOperate, async token =>
        {
            if (await PickBackupDestination() is { } path && !token.IsCancellationRequested)
                await Settings.Backups.ExportAsync(path);
        });

    private void OnRestoreBackup(object sender, RoutedEventArgs e) =>
        RunTransfer(Settings.Backups.CanOperate, async token =>
        {
            if (await shell.PickFile(".json") is { } path && !token.IsCancellationRequested)
                await ShowRestorePreview(path, false, token);
        });

    private void OnRestoreAutomaticBackup(object sender, RoutedEventArgs e) =>
        RunTransfer(Settings.Backups.CanRestoreAutomatic, async token =>
        {
            var list = new ListView { SelectionMode = ListViewSelectionMode.Single, MaxHeight = 320 };
            foreach (var record in Settings.Backups.Records)
                list.Items.Add(new ListViewItem
                {
                    Content = $"{record.CreatedAt
                        .ToLocalTime():yyyy-MM-dd HH:mm:ss} · {record.Entries} 部 · {record.Reason}",
                    Tag = record.Id
                });
            list.SelectedIndex = 0;
            var dialog = this.Confirmation("自动备份", list, "预览恢复");
            if (await ShowTransferAsync(dialog) == ContentDialogResult.Primary && !token.IsCancellationRequested
                && list.SelectedItem is ListViewItem { Tag: string id })
                await ShowRestorePreview(id, true, token);
        });

    private async Task ShowRestorePreview(string source, bool savedSnapshot, CancellationToken token)
    {
        LibraryRestorePreview? selected = null;
        var choice = new SelectedFirstComboBox { Header = "恢复方式", HorizontalAlignment = HorizontalAlignment.Stretch };
        choice.Options.Add(new ComboBoxItem { Content = "添加缺失条目（保留现有作品及个人记录）" });
        choice.Options.Add(new ComboBoxItem { Content = "恢复整份书架（覆盖当前书架及个人记录）" });
        choice.OptionIndex = 0;
        var description = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var scope = new TextBlock
        {
            Text = "备份包含作品资料、个人记录、安装位置和本地封面。不包含游戏文件、游戏存档、登录凭据、设置或自选横幅。恢复前会另存当前书架，自动云端同步会暂停。",
            TextWrapping = TextWrapping.Wrap
        };
        var content = new StackPanel { Spacing = 16, MaxWidth = 520 };
        content.Children.Add(choice);
        content.Children.Add(description);
        content.Children.Add(scope);
        var dialog = this.Confirmation("恢复书架", content, "确认恢复");
        async Task Preview()
        {
            selected = null;
            choice.IsEnabled = false;
            dialog.IsPrimaryButtonEnabled = false;
            description.Text = "正在校验备份…";
            var result = await Settings.Backups.PreviewAsync(source, savedSnapshot,
                (LibraryRestoreMode)choice.OptionIndex);
            if (token.IsCancellationRequested) return;
            if (result is { } preview && preview.Mode == (LibraryRestoreMode)choice.OptionIndex)
            {
                description.Text = preview.Mode == LibraryRestoreMode.AddMissing
                    ? $"当前 {preview.CurrentCount} 部；备份 {preview.BackupCount} 部。将添加 {preview.Added} 部，跳过 {preview.Skipped} 部重复作品。"
                    : $"当前 {preview.CurrentCount} 部将恢复为备份中的 {preview.BackupCount} 部，个人记录一并恢复到备份时的状态。";
                description.Text += "\n\n" + string.Join("、",
                    preview.Names) + (preview.BackupCount > preview.Names.Length
                    ? "…"
                    : "");
                selected = preview;
                dialog.IsPrimaryButtonEnabled = true;
            }
            else description.Text = Settings.Backups.Message;
            choice.IsEnabled = true;
        }
        await Preview();
        if (token.IsCancellationRequested) return;
        choice.OptionChanged += async (_, _) =>
        {
            try
            {
                await Preview();
            }
            catch
            {
                dialog.IsPrimaryButtonEnabled = false;
                ViewModel.ReportUnexpected();
            }
        };
        if (await ShowTransferAsync(dialog) == ContentDialogResult.Primary && !token.IsCancellationRequested &&
            selected is { } confirmed)
            await ApplyLibraryAsync(ct => Settings.Backups.RestoreAsync(confirmed, ct), confirmed.Mode, token);
    }

    private async Task<ManagerExportPackage> PrepareManagerExportAsync(string manager, CancellationToken token)
    {
        var snapshot = await library.ExportBackupAsync(token);
        return await ManagerArchiveWriter.CreateAsync(manager, snapshot.Entries, token);
    }

    private async Task<string?> PickBackupDestination(string? manager = null)
    {
        var extension = manager is null ? ".json" : ".zip";
        var picker = new FileSavePicker(shell.AppWindow.Id)
        {
            SuggestedFileName = $"The-Order-{manager ?? "Backup"}-{DateTime.Now:yyyyMMdd-HHmmss}"
                + (manager == "potatovn" ? ".pvnExport" : ""),
            DefaultFileExtension = extension,
            ShowOverwritePrompt = true
        };
        picker.FileTypeChoices.Add(manager is null ? "JSON 书架备份" : "ZIP 兼容备份", [extension]);
        return (await picker.PickSaveFileAsync())?.Path;
    }

    private async Task<ClientResult> ApplyLibraryAsync(Func<CancellationToken, Task<ClientResult>> commit,
        LibraryRestoreMode? restore, CancellationToken cancellation)
    {
        if (shell.CommandsBlocked || !ViewModel.CanEdit || !await shell.ResolveUnsavedAsync())
            return new(ClientOutcome.ReadOnly, "请先处理未保存的修改或等待当前操作完成。");
        cancellation.ThrowIfCancellationRequested();
        Recognition.CancelAll();
        Settings.NextMoe.PauseCommands(true);
        shell.Collections.Cancel();
        var resumeSync = true;
        try
        {
            await Task.WhenAll(Settings.NextMoe.DrainAsync(), shell.Collections.DrainAsync());
            var previous = restore == LibraryRestoreMode.ReplaceLibrary ? library.CurrentSnapshot : null;
            cancellation.ThrowIfCancellationRequested();
            var result = await ViewModel.ApplyLibraryChangeAsync(async token =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancellation);
                return await commit(linked.Token);
            });
            if (result.IsCommitted)
            {
                if (restore == LibraryRestoreMode.ReplaceLibrary)
                {
                    try
                    {
                        await Recognition
                            .ForgetRemovedAsync(previous?.Entries.Select(e => e.Id).ToImmutableArray() ?? []);
                    }
                    catch
                    {
                        resumeSync = false;
                        shell.ShowLifecycleError("书架已恢复，但旧识别队列清理未完成。请退出后重试，不要重复恢复。自动云端同步已暂停。");
                    }
                }
                await Settings.Backups.ReloadAfterRestoreAsync();
                if (restore.HasValue) await shell.Navigate(WorkspacePage.Library);
            }
            return result;
        }
        finally
        {
            Settings.NextMoe.PauseCommands(shell.CommandsBlocked || !resumeSync);
        }
    }
}
