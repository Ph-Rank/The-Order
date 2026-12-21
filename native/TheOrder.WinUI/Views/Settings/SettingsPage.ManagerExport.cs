using TheOrder.Domain;

namespace TheOrder.WinUI.Views;

public sealed partial class SettingsPage
{
    private void OnExportManager(object sender, RoutedEventArgs e) =>
        RunTransfer(CanTransferManager, ExportManagerAsync);

    private async Task ExportManagerAsync(CancellationToken token)
    {
        try
        {
            var managers = MigrationFormats.Supported;
            var choice = new SelectedFirstComboBox
            {
                Header = "目标管理器",
                OptionsSource = managers.Select(f => f.Name).ToArray(),
                OptionIndex = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var body = new StackPanel { Spacing = 16, MaxWidth = 520 };
            body.Children.Add(choice);
            body.Children
                .Add(
                    Text(
                        "保留现有 The Order 备份功能。兼容 ZIP 只包含游戏库和个人记录，不含游戏文件、存档、账号、脚本或插件。\n\n恢复通常会替换目标管理器的游戏库，请先备份目标库；不同格式无法表达的字段会在下一步说明。"));
            if (await ShowTransferAsync(this.Confirmation("导出兼容 ZIP", body, "查看导出预览")) != ContentDialogResult.Primary
                || token.IsCancellationRequested)
                return;
            if ((uint)choice.OptionIndex >= (uint)managers.Length) return;
            var (manager, display, _) = managers[choice.OptionIndex];
            ManagerExportProgress.Visibility = Visibility.Visible;
            ManagerExportMessage.Visibility = Visibility.Visible;
            ManagerExportMessage.Text = "正在生成兼容备份…";
            var package = await PrepareManagerExportAsync(manager, token);
            if (token.IsCancellationRequested) return;
            var text = $"{display} · {package.Entries} 部作品\n\n"
                + (manager == "reinamanager" ? "ZIP 解压后，在 ReinaManager 中导入其中的 .db 文件。\n\n" : "在目标管理器的备份恢复中选择此 ZIP。\n\n")
                + string.Join("\n\n", package.Notices.Select(n => $"{n.Message}（{n.Count} 项）"))
                + "\n\n无法直接表示的记录保存在 ZIP 的补充文件中，目标管理器不会自动读取这些补充资料。完整还原 The Order 书架，请使用原有的书架备份。";
            ManagerExportProgress.Visibility = Visibility.Collapsed;
            var scope = new ScrollViewer
            {
                Content = Text(text),
                MaxHeight = 420,
                MaxWidth = 540,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            if (await ShowTransferAsync(this.Confirmation("确认导出范围", scope, "保存 ZIP")) != ContentDialogResult.Primary
                || token.IsCancellationRequested)
            {
                ManagerExportMessage.Text = "已取消，未保存导出文件。";
                return;
            }
            var path = await PickBackupDestination(manager);
            if (path is null || token.IsCancellationRequested)
            {
                ManagerExportMessage.Text = "已取消，未保存导出文件。";
                return;
            }
            ManagerExportProgress.Visibility = Visibility.Visible;
            var warning = await backups.WriteManagerExportAsync(path, package, token);
            if (!token.IsCancellationRequested)
                ManagerExportMessage.Text =
                    $"已导出 {package.Entries} 部作品，并校验 ZIP 完整性。" + (warning is null ? "" : "文件已保存，请检查磁盘状态。");
        }
        catch (OperationCanceledException)
        {
            if (IsLoaded) ManagerExportMessage.Text = "已取消导出。";
        }
        catch
        {
            if (IsLoaded) ManagerExportMessage.Text = "兼容导出未完成。请检查目标格式支持范围、文件占用及磁盘空间；书架未改动。";
        }
        finally
        {
            ManagerExportProgress.Visibility = Visibility.Collapsed;
        }
    }
}
