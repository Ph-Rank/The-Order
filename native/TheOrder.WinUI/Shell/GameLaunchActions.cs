using TheOrder.Domain;
using TheOrder.Platform.Windows;
using TheOrder.Presentation;
using TheOrder.WinUI.Views;

namespace TheOrder.WinUI;

// Both shelf shortcuts and Details launch through this single selection and handoff.
internal sealed class GameLaunchActions(MainWindow shell, OfflineLibraryClient library, FilesViewModel files,
    LaunchFileDiscovery launchFiles, WindowsIllusoryBody illusoryBody, WindowsLocalResources resources)
{
    internal LaunchViewModel Launch { get; } = new(library.CaptureLaunchAsync, shell.Sessions, illusoryBody.EnabledAsync);
    internal InstallationNavigation Installations { get; } = new(files);
    internal Task PendingHandoff { get; private set; } = Task.CompletedTask;
    internal InfoBarSeverity? LastNotice { get; private set; }

    private bool activatingLaunch;
    private (Guid Operation, string Message)? lastLaunchTrackingNotice;

    // Library context menu / Ctrl+Enter. Uses the same LaunchViewModel readiness as Details: only a
    // prepared Ready installation launches; anything needing review or a choice opens Details instead.
    internal async Task QuickLaunchAsync(string id, string name)
    {
        if (shell.CommandsBlocked || shell.Navigating) return;
        try
        {
            if (!await Launch.OpenAsync(id) || shell.CommandsBlocked || shell.Navigating || Launch.GameId != id)
                return;
            if (!Launch.CanLaunch)
            {
                await shell.Navigate(WorkspacePage.Details, id);
                return;
            }
            await LaunchAndReportAsync(name);
        }
        catch (Exception)
        {
            shell.ViewModel.ReportUnexpected();
        }
    }

    private async Task LaunchAndReportAsync(string title)
    {
        var options = Launch.SelectedIllusoryBody;
        if (options is not null && !PendingHandoff.IsCompleted)
        {
            shell.StatusView.Post(new("Illusory Body", UiText.Get("上一项超分请求正在处理。"), InfoBarSeverity.Informational));
            return;
        }
        if (await Launch.LaunchAsync() is not { } result || shell.Stopping) return;
        LastNotice = result.Outcome switch
        {
            LaunchOutcome.Started => InfoBarSeverity.Success,
            LaunchOutcome.StartedButTrackingLimited or LaunchOutcome.AlreadyRunning or
                LaunchOutcome.AlreadyLaunching or LaunchOutcome.Cancelled => InfoBarSeverity.Warning,
            _ => InfoBarSeverity.Error
        };
        if (result.Outcome == LaunchOutcome.StartedButTrackingLimited)
            ReportTrackingNotice(result, title);
        else
            shell.StatusView.Post(new(title, result.Message, LastNotice.Value));
        if (options is not null && result.ProcessCreated && !shell.CommandsBlocked && PendingHandoff.IsCompleted)
            PendingHandoff = StartUpscalingAsync(result, options);
    }

    private async Task StartUpscalingAsync(LaunchStatus started, IllusoryBodyPreference options)
    {
        await Task.Yield(); // Publish the pending handoff before any UI callbacks.
        if (shell.Stopping) return;
        shell.StatusView.Post(new("Illusory Body", UiText.Get("游戏启动至少 5 秒后，等待窗口尺寸稳定再开始放大。"), InfoBarSeverity.Informational));
        try
        {
            var result = await illusoryBody.StartAsync(WinRT.Interop.WindowNative.GetWindowHandle(shell), started,
                () => Launch.Runtime, options, shell.DialogOwner.ActualTheme == ElementTheme.Dark, shell.Lifetime);
            if (shell.CommandsBlocked || shell.Stopping) return;
            var message = UiText.Get(result switch
            {
                IllusoryBodyResult.Presented => "Illusory Body 已开始放大游戏画面。",
                IllusoryBodyResult.CaptureDenied => "Windows 未授权 Illusory Body 捕获窗口，游戏继续运行。",
                IllusoryBodyResult.FileEnvironmentChanged => "Illusory Body 无法验证磁盘环境，请在插件页修复安装。",
                IllusoryBodyResult.TimedOut => "超分请求超时，游戏继续运行。",
                IllusoryBodyResult.GameUnavailable => "启动已取消或游戏进程已发生变化。",
                IllusoryBodyResult.WindowUnavailable => "未确认前台游戏窗口，游戏继续运行。",
                IllusoryBodyResult.Busy => "上一项超分请求正在处理。",
                _ => "Illusory Body 未能打开，游戏继续运行。"
            });
            shell.StatusView.Post(new("Illusory Body", message, result == IllusoryBodyResult.Presented
                ? InfoBarSeverity.Success : InfoBarSeverity.Warning));
        }
        catch (OperationCanceledException) when (shell.Stopping) { }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            if (!shell.CommandsBlocked)
                shell.StatusView.Post(new("Illusory Body", UiText.Get("超分交接失败，游戏继续运行。"), InfoBarSeverity.Warning));
        }
    }

    private void ReportTrackingNotice(LaunchStatus result, string title)
    {
        if (result.Snapshot is { } snapshot)
        {
            var notice = (snapshot.OperationId, result.Message);
            if (lastLaunchTrackingNotice == notice) return;
            lastLaunchTrackingNotice = notice;
        }
        shell.StatusView.Post(new(title, result.Message, InfoBarSeverity.Warning));
    }

    internal void RefreshTrackingStatus()
    {
        var runtime = Launch.Runtime;
        if (runtime is { Outcome: LaunchOutcome.StartedButTrackingLimited, Snapshot: { } snapshot })
            ReportTrackingNotice(runtime, library.CurrentSnapshot?.Find(snapshot.Game.GameId)?.Name ?? "游戏进程");
    }

    internal async Task ConfirmLaunchPositionAsync()
    {
        await Launch.ConfirmAsync();
        if (!Launch.CanLaunch && !string.IsNullOrWhiteSpace(Launch.DetailNotice))
            shell.StatusView.Post(new("启动位置", Launch.DetailNotice, InfoBarSeverity.Warning, RequiresAction: true));
    }

    internal async Task ActivateLaunchAsync()
    {
        if (activatingLaunch || shell.CommandsBlocked || !Launch.CanActivate || Launch.GameId is not { } game)
            return;
        activatingLaunch = true;
        try
        {
            if (!Launch.CanLaunch && !Launch.CanConfirm && !await ResolveExecutableAsync(game)) return;
            if (Launch.GameId != game || shell.CommandsBlocked) return;
            var selection = Launch.SelectionVersion;
            if (Launch.PositionChanged)
            {
                var confirm = new ContentDialog
                {
                    XamlRoot = shell.DialogOwner.XamlRoot,
                    Title = UiText.Get("启动位置已变化"),
                    Content = new TextBlock { Text = Launch.Position, TextWrapping = TextWrapping.Wrap },
                    PrimaryButtonText = UiText.Get("确认启动位置"),
                    CloseButtonText = UiText.Get("取消")
                };
                if (await confirm.ShowInShellAsync() != ContentDialogResult.Primary ||
                    selection != Launch.SelectionVersion || shell.CommandsBlocked)
                    return;
            }
            if (Launch.CanConfirm) await ConfirmLaunchPositionAsync();
            if (selection == Launch.SelectionVersion && Launch.GameId == game && !shell.CommandsBlocked && Launch.CanLaunch)
                await LaunchAndReportAsync(library.CurrentSnapshot?.Find(game)?.Name ?? "启动游戏");
        }
        catch (Exception)
        {
            shell.ViewModel.ReportUnexpected();
        }
        finally
        {
            activatingLaunch = false;
        }
    }

    private async Task<bool> ResolveExecutableAsync(string game)
    {
        if (!shell.ViewModel.CanEdit || !await shell.ResolveUnsavedAsync()) return false;
        var target = Launch.SelectionVersion;
        bool Moved() => shell.CommandsBlocked || Launch.SelectionVersion != target || shell.ViewModel.SelectedId != game;
        var details = await library.DetailsAsync(game, shell.Lifetime);
        if (Moved()) return false;
        var installation = await ChooseInstallationAsync(details.Entry.Installations,
            Launch.SelectedInstallationId, "从哪个游戏文件夹启动？");
        if (installation is null || Moved()) return false;

        var discovery = await launchFiles.ReadAsync(installation.Folder, shell.Lifetime);
        if (Moved()) return false;
        var path = discovery.AutomaticChoice?.Path ??
            await ChooseLaunchItemAsync(discovery.Choices.Select(c => (c.Label, c.Path)),
                UiText.Get("选择启动文件"), discovery.Message, installation.Folder);
        if (path is null || Moved()) return false;

        var saved = await files.ChooseExecutableAsync(details, installation, path);
        if (!saved.IsCommitted || Moved()) return false;
        return await Launch.OpenAsync(game, installation.Id) && Launch.SelectedInstallationId == installation.Id;
    }

    private async Task<Installation?> ChooseInstallationAsync(
        System.Collections.Immutable.ImmutableArray<Installation> items, string? selectedId, string title)
    {
        if (LaunchSelection.Preferred(items, selectedId) is { } selected) return selected;
        var id = await ChooseLaunchItemAsync(items.Select(i => (i.Folder, i.Id)), UiText.Get(title));
        return id is null ? null : items.First(i => i.Id == id);
    }

    private async Task<string?> ChooseLaunchItemAsync(IEnumerable<(string Label, string Value)> items,
        string title, string message = "", string? folder = null)
    {
        var list = new ListView { MaxHeight = 340, SelectionMode = ListViewSelectionMode.Single };
        foreach (var item in items)
            list.Items.Add(new TextBlock { Text = item.Label, TextWrapping = TextWrapping.Wrap, Tag = item.Value });
        var content = new StackPanel { Spacing = 12 };
        if (folder is not null)
            content.Children.Add(new TextBlock { Text = folder, TextWrapping = TextWrapping.Wrap, Opacity = .7 });
        if (message.Length > 0)
            content.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(list);
        var dialog = new ContentDialog
        {
            XamlRoot = shell.DialogOwner.XamlRoot,
            Title = title,
            Content = content,
            PrimaryButtonText = UiText.Get(folder is null ? "下一步" : "选择并启动"),
            SecondaryButtonText = folder is null ? "" : UiText.Get("浏览本目录"),
            CloseButtonText = UiText.Get("取消"),
            IsPrimaryButtonEnabled = false
        };
        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItem is not null;
        var result = await dialog.ShowInShellAsync();
        if (result == ContentDialogResult.Secondary && folder is not null)
            return await shell.PickFileInFolder(folder, ".exe", ".cmd", ".bat");
        return result == ContentDialogResult.Primary && list.SelectedItem is TextBlock { Tag: string chosen }
            ? chosen
            : null;
    }

    internal Task ManageInstallationsAsync() => shell.ViewModel.SelectedId is { } id
        ? Installations.OpenAsync(id, shell.ResolveUnsavedAsync, () => shell.Navigate(WorkspacePage.Installations))
        : Task.CompletedTask;

    internal async Task OpenLaunchSettingsAsync(string id)
    {
        if (shell.Stopping || shell.CommandsBlocked || shell.ActiveDialog is not null || !shell.ViewModel.CanEdit) return;
        await Installations.OpenAsync(id, shell.ResolveUnsavedAsync, async () =>
        {
            if (files.GameId != id || files.Installations is not { } installations) return;
            await shell.Navigate(WorkspacePage.Installations);
            var selected = installations.Rows.FirstOrDefault(r => r.Preferred) ?? installations.Rows.FirstOrDefault();
            if (selected is not null) files.Edit(selected);
            await shell.InstallationsPage.ShowLaunchHelpersAsync();
        });
    }

    internal async Task OpenGameDirectoryAsync(bool relocate)
    {
        if (shell.Stopping || shell.CommandsBlocked || shell.Navigating || shell.ActiveDialog is not null || shell.ViewModel.SelectedId is not { } id
            || library.CurrentSnapshot?.Find(id) is not { Installations.IsEmpty: false } game)
            return;
        var selectedId = Launch.GameId == id ? Launch.SelectedInstallationId : null;
        var installation = await ChooseInstallationAsync(game.Installations, selectedId ?? game.PreferredInstallationId,
            "选择游戏目录");
        if (installation is null || shell.ViewModel.SelectedId != id) return;

        if (!relocate)
        {
            try
            {
                await resources.OpenFolderAsync(installation.Folder);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or
                InvalidDataException or System.ComponentModel.Win32Exception)
            {
                var dialog = shell.DetailsPage.Confirmation(UiText.Get("无法打开游戏目录"),
                    UiText.Get("如果游戏已移动或改名，可以为这条书架记录重新选择目录。") + "\n\n" + installation.Folder,
                    shell.ViewModel.CanEdit ? UiText.Get("重新定位游戏目录") : "", UiText.Get("取消"), ContentDialogButton.None);
                if (await dialog.ShowInShellAsync() != ContentDialogResult.Primary) return;
            }
        }
        if (shell.Stopping || shell.CommandsBlocked || !shell.ViewModel.CanEdit || shell.ViewModel.SelectedId != id) return;
        await Installations.OpenAsync(id, shell.ResolveUnsavedAsync, async () =>
        {
            if (files.GameId != id || files.Installations?.Rows.FirstOrDefault(r => r.Installation.Id == installation.Id
                && r.Installation.Folder == installation.Folder) is not { } row)
                return;
            await shell.Navigate(WorkspacePage.Installations);
            if (shell.ViewModel.Page != WorkspacePage.Installations || files.GameId != id) return;
            files.Edit(row);
            await shell.InstallationsPage.ChooseNewLocationAsync();
        });
    }
}
