using System.Collections.Immutable;
using TheOrder.Infrastructure.Online;
using TheOrder.Application.Playground;
using TheOrder.Domain;
using TheOrder.Infrastructure.PlaygroundProviders;
using TheOrder.Platform.Windows;
using TheOrder.Presentation;
using TheOrder.WinUI.Views;

namespace TheOrder.WinUI;

// In-game chat and the workbench share one service. Opening the window alone
// must never read chat history, credentials or provider metadata.
internal sealed class PlaygroundWorkspace(MainWindow shell, NativeConfiguration configuration,
    RailNavigationItem navigation)
{
    private readonly WindowsPlaygroundNavigation? preferences =
        configuration.Profile is null ? null : new(configuration);
    private PlaygroundService? service;
    private PlaygroundView? view;
    private WindowsPlaygroundAttachments? attachments;
    private HttpClient? http;
    private IChatGptAccounts? accounts;
    private bool navigationVisible = true;
    internal PlaygroundFixture? Fixture { get; private set; }
    internal Task Opening { get; private set; } = Task.CompletedTask;

    internal void FollowTheme(bool? highContrast)
    {
        if (highContrast.HasValue) PlaygroundAppearance.SetHighContrast(highContrast.Value);
        view?.FollowWindowTheme(shell.DialogOwner.ActualTheme);
    }

    internal async Task LoadVisibilityAsync()
    {
        if (preferences is null) return;
        try
        {
            navigationVisible = await preferences.ReadVisibleAsync();
            ApplyVisibility();
        }
        catch
        {
            ApplyVisibility("对话入口设置未能读取，原文件已保留；其他功能可继续使用。");
        }
    }

    private void ApplyVisibility(string? notice = null)
    {
        navigation.Visibility = navigationVisible ? Visibility.Visible : Visibility.Collapsed;
        shell.SettingsView?.ShowPlaygroundVisibility(navigationVisible, notice);
    }

    internal async Task SetVisibleAsync(bool visible)
    {
        try
        {
            if (preferences is null) return;
            await preferences.SetVisibleAsync(visible);
            navigationVisible = visible;
            if (!visible && shell.ViewModel.Page == WorkspacePage.Playground)
                await shell.Navigate(WorkspacePage.Library);
            ApplyVisibility();
        }
        catch
        {
            ApplyVisibility("入口设置未能保存，原设置已保留。请稍后重试。");
        }
    }

    internal void Cancel() => service?.Stop();

    private PlaygroundService EnsureService()
    {
        if (service is not null) return service;
        if (configuration.Profile is null) throw new InvalidOperationException("Playground 环境尚未就绪。");
        Fixture = PlaygroundFixture.Create(configuration, shell);
        if (Fixture?.Accounts is { } offlineAccounts)
        {
            accounts = offlineAccounts;
            return service = Fixture.Chat;
        }

        // The account picker can also be exercised independently of the chat fixture.
        http = OnlineClients.CreatePlayground();
        var credentials = new ChatGptAccountsService(new WindowsChatGptAccountStore(configuration),
            new WindowsChatGptSignIn(new WindowsChatGptSystemBrowser()), new ChatGptOAuthClient(http),
            new WindowsPlaygroundCredentials(configuration));
        accounts = credentials;
        return service = Fixture?.Chat ?? new PlaygroundService(new WindowsPlaygroundStore(configuration),
            credentials, PlaygroundProviderRegistry.Create(http, credentials), () => shell.CurrentLibrary, CurrentSession);
    }

    internal Task<PlaygroundService> GameChatServiceAsync(CancellationToken cancellation)
    {
        var ready = new TaskCompletionSource<PlaygroundService>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!shell.DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                cancellation.ThrowIfCancellationRequested();
                var chat = EnsureService();
                await chat.InitializeAsync(cancellation);
                ready.TrySetResult(chat);
            }
            catch (Exception error)
            {
                ready.TrySetException(error);
            }
        }))
            ready.TrySetException(new InvalidOperationException("窗口已关闭。"));
        return ready.Task.WaitAsync(cancellation);
    }

    internal PlaygroundView OpenView()
    {
        if (view is not null)
        {
            view.FollowWindowTheme(shell.DialogOwner.ActualTheme);
            return view;
        }
        var chat = EnsureService();
        view = new(chat, accounts)
        {
            ReportNotice = (message, severity) => shell.StatusView.Post(new("对话", message, severity)),
            PickAttachments = PickAttachmentsAsync,
            OpenSource = OpenSourceAsync
        };
        Opening = InitializeViewAsync(view);
        return view;
    }

    private async Task<ImmutableArray<PlaygroundAttachment>> PickAttachmentsAsync(
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        // Only an explicit native picker selection grants this read. No directory
        // scan, background import or provider file-upload API is involved.
        string? path = await shell.PickFile(".png", ".jpg", ".jpeg", ".webp", ".txt", ".md", ".rtf", ".doc",
            ".docx", ".xls", ".xlsx");
        cancellation.ThrowIfCancellationRequested();
        if (path is null) return [];
        attachments ??= new(new WindowsFilesystemIdentity(),
            new TheOrder.Infrastructure.LocalDocumentParser());
        return await attachments.ReadAsync([path], cancellation);
    }

    private async Task InitializeViewAsync(PlaygroundView workbench)
    {
        await workbench.InitializeAsync();
        if (Program.IsTest && shell.TestOutput is { } output)
            await output.WriteAsync("playground-ready.json", new
            {
                pid = Environment.ProcessId,
                ready = true,
                at = DateTimeOffset.UtcNow
            });
    }

    private PlaygroundActiveSession? CurrentSession()
    {
        var value = shell.Sessions.Session;
        return value?.Session?.Native is { IsTerminal: false } native
            ? new(native.GameId, value.Timing.ToString(), value.Durable100ns / NativeSession.TicksPerSecond,
                DateTimeOffset.UtcNow)
            : null;
    }

    private async Task OpenSourceAsync(PlaygroundSource source)
    {
        if (source.Kind == PlaygroundSourceKind.LocalRecord)
        {
            var entry = shell.CurrentLibrary?.Find(source.TargetId);
            if (entry is null || PlaygroundWork.WorkKeyFor(entry) != source.WorkKey)
            {
                shell.ViewModel.ReportUnexpected();
                return;
            }
            await shell.Navigate(WorkspacePage.Details, entry.Id, WorkspacePage.Playground);
        }
        else if (source.Kind == PlaygroundSourceKind.Web && PlaygroundEndpointPolicy.SafePublicUrl(source.Url))
            await Windows.System.Launcher.LaunchUriAsync(new Uri(source.Url!));
    }

    internal async Task DisposeAsync()
    {
        service?.Stop();
        try
        {
            await Opening;
        }
        catch { /* The page displays the initialization failure. */ }
        view?.Dispose();
        if (service is not null) await service.DisposeAsync();
        http?.Dispose();
    }
}
