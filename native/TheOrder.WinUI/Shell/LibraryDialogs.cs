using TheOrder.Platform.Windows;
using TheOrder.Presentation;
using TheOrder.WinUI.Views;

namespace TheOrder.WinUI;

// Folder discovery and game tools share one modal slot. Closing the dialog
// cancels its reads, but shutdown must also wait for an edit already committing.
internal sealed class LibraryDialogs(MainWindow shell, FrameworkElement viewport,
    OfflineLibraryClient library, MetadataSourceClient metadataSources, WindowsLocalResources resources,
    WindowsWalkthroughSessions guides, Func<long> authGeneration)
{
    private GameToolsView? gameTools;
    private GuideLaunchNotice? shownGuideNotice;
    internal ViewCommand Panel { get; } = new();
    internal Task PendingEdit => edit;
    internal Task DrainAsync() => Task.WhenAll(Panel.Pending, edit);

    private Task edit = Task.CompletedTask;

    internal async Task RunEditAsync(TextBlock notice, Func<Task> action, CancellationToken cancellation)
    {
        if (shell.Stopping) return;
        if (!edit.IsCompleted)
        {
            notice.Text = "上一项操作尚未完成，请稍后再试。";
            return;
        }
        async Task Run()
        {
            try
            {
                notice.Text = "正在处理…";
                cancellation.ThrowIfCancellationRequested();
                await action();
            }
            catch (OperationCanceledException)
            {
                notice.Text = "已取消，已开始保存的修改会完成保存。";
            }
            catch (InvalidDataException e)
            {
                notice.Text = e.Message;
            }
            catch (Exception)
            {
                notice.Text = "未能完成，请检查路径或网络后重试。原书架保留。";
            }
        }
        await ViewCommand.Track(ref edit, Run);
    }

    // Own the asynchronous preparation as well as the visible dialog. Shutdown
    // must join both, even if cancelled while reading a directory or game.
    internal Task OpenAsync(Func<CancellationToken, Task> show)
    {
        if (shell.Stopping || !shell.CanNavigate || Panel.Busy) return Task.CompletedTask;
        return Panel.Run(async token =>
        {
            try
            {
                await show(token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        });
    }

    internal Task OpenGameToolsAsync(string id, bool showAssistant = false) =>
        OpenAsync(token => ShowGameToolsAsync(id, showAssistant, token));

    private async Task ShowGameToolsAsync(string id, bool showAssistant, CancellationToken token)
    {
        var origin = (shell.ViewModel.Page, shell.ViewModel.SelectedId);
        var details = await library.DetailsAsync(id, token);
        using var workspace = new GameToolsView(shell, details, token, library, metadataSources, resources,
            guides, authGeneration);
        await workspace.InitializeAsync(showAssistant);
        if (!shell.CanNavigate || token.IsCancellationRequested || origin != (shell.ViewModel.Page, shell.ViewModel.SelectedId))
            return;
        gameTools = workspace;
        try
        {
            await workspace.ShowDialogAsync(viewport, Panel.Cancel);
        }
        finally
        {
            gameTools = null;
        }
        if (workspace.OpenAssistantSettings && !shell.Stopping)
        {
            await shell.Navigate(WorkspacePage.Settings);
            if (shell.ViewModel.Page == WorkspacePage.Settings) shell.SettingsView.RevealGameAssistant();
        }
    }

    internal void RefreshGuideStatus()
    {
        gameTools?.RefreshAssistant();
        var current = guides.Notice;
        if (ReferenceEquals(current, shownGuideNotice)) return;
        shownGuideNotice = current;
        if (current?.Warning == true)
            shell.StatusView.Post(new(current.Title + " · 游戏内助手", current.Message, InfoBarSeverity.Warning,
                new("游戏工具", () => OpenGuideNoticeToolsAsync(current.GameId), "GuideNoticeOpenGameTools"),
                RequiresAction: current.Action == GuideLaunchAction.ChangeShortcut));
    }

    private async Task OpenGuideNoticeToolsAsync(string gameId)
    {
        if (shell.Stopping || shell.CommandsBlocked || shell.ActiveDialog is not null
            || library.CurrentSnapshot?.Find(gameId) is null
            || !await shell.ResolveUnsavedAsync())
            return;
        if (!shell.Stopping && !shell.CommandsBlocked && shell.ActiveDialog is null)
            await OpenGameToolsAsync(gameId, showAssistant: true);
    }
}
