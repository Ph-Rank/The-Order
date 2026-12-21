using System.Collections.Immutable;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using TheOrder.Platform.Windows;
using static TheOrder.WinUI.ShellDialog;

namespace TheOrder.WinUI.Views;

internal sealed class LibraryFolderDialog
{
    private readonly MainWindow shell;
    private readonly LibrarySourcesService sources;
    private readonly WindowsLibrarySourcesWatcher watcher;
    private readonly CancellationToken token;
    private readonly TextBlock notice;
    private readonly StackPanel rows = Panel();
    private readonly Button scan, ignore, review;
    private ImmutableArray<ScanCandidate> presented = [];

    public StackPanel Content { get; }
    public bool RequestedImport { get; private set; }

    public LibraryFolderDialog(MainWindow shell, LibrarySourcesService sources,
        WindowsLibrarySourcesWatcher watcher, CancellationToken token, string? error)
    {
        this.shell = shell;
        this.sources = sources;
        this.watcher = watcher;
        this.token = token;
        notice = Label(error ?? "");
        notice.Visibility = string.IsNullOrWhiteSpace(notice.Text) ? Visibility.Collapsed : Visibility.Visible;
        notice.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) =>
            notice.Visibility = string.IsNullOrWhiteSpace(notice.Text) ? Visibility.Collapsed : Visibility.Visible);
        AutomationProperties.SetAutomationId(notice, "LibrarySourcesStatus");
        AutomationProperties.SetLiveSetting(notice, AutomationLiveSetting.Polite);

        var actions = new TagFlowPanel { HorizontalSpacing = 8, VerticalSpacing = 8 };
        var folder = ActionButton("添加游戏库文件夹", () => AddAsync(LibrarySourceKind.Folder), "AddFolderSource");
        folder.Content = SymbolLabel("\uE8B7", "添加游戏库文件夹");
        folder.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["AccentButtonStyle"];
        AutomationProperties.SetName(folder, "添加游戏库文件夹");
        actions.Children.Add(folder);
        actions.Children.Add(ActionButton("添加 Steam 库", () => AddAsync(LibrarySourceKind.Steam), "AddSteamSource"));
        scan = ActionButton("检查新游戏", () => Run(() => ScanAsync(added: false)), "ScanLibrarySources", () => !sources.Sources.IsEmpty);
        scan.Content = SymbolLabel("\uE72C", "检查新游戏");
        AutomationProperties.SetName(scan, "检查新游戏");

        ignore = ActionButton("不再提醒这批游戏", () => Run(IgnoreAsync), "IgnoreAllSourceCandidates", () => !presented.IsEmpty);
        review = ActionButton("选择要导入的游戏", () =>
        {
            RequestedImport = true;
            shell.ActiveDialog?.Hide();
            return Task.CompletedTask;
        }, "ReviewSourceImport", () => !presented.IsEmpty);
        review.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["AccentButtonStyle"];
        var reviewActions = new TagFlowPanel { HorizontalSpacing = 8, VerticalSpacing = 8 };
        reviewActions.Children.Add(review);
        reviewActions.Children.Add(ignore);

        Content = Panel(Label("新发现的游戏会先在书架提醒你，由你选择是否导入。"), actions,
            Label("选择存放游戏的文件夹。添加 Steam 库时，选择包含 steamapps 的文件夹。"),
            DialogSection(DialogHeading("已添加的游戏库"), rows, scan), notice, reviewActions);
    }

    public void Refresh(bool clearError = false)
    {
        rows.Children.Clear();
        if (sources.Sources.IsEmpty)
            rows.Children.Add(Label("还没有添加文件夹。"));
        foreach (var source in sources.Sources) rows.Children.Add(SourceCard(source));

        presented = sources.Candidates;
        scan.IsEnabled = !sources.Sources.IsEmpty;
        review.Visibility = ignore.Visibility = presented.IsEmpty ? Visibility.Collapsed : Visibility.Visible;
        ignore.IsEnabled = review.IsEnabled = !presented.IsEmpty;
        review.Content = presented.IsEmpty ? "暂无待导入游戏" : $"选择要导入的游戏（{presented.Length}）";
        shell.Folders.ShowSourceState(clearError);
    }

    private Task Run(Func<Task> work) => shell.Dialogs.RunEditAsync(notice, work, token);

    private Task AddAsync(LibrarySourceKind kind) => Run(async () =>
    {
        if (await shell.PickFolder() is not { } path)
        {
            notice.Text = "已取消选择。";
            return;
        }
        await sources.AddAsync(path, kind, token);
        watcher.Refresh();
        await ScanAsync(added: true);
    });

    private async Task ScanAsync(bool added)
    {
        if (!await sources.ScanAsync(SourceScanReason.Manual, token)) return;
        Refresh(clearError: true);
        int count = sources.Candidates.Length;
        notice.Text = (added, count) switch
        {
            (true, 0) => "文件夹已添加，本次没有发现可导入的新游戏。",
            (false, 0) => "检查完成，暂无待导入的新游戏。",
            (true, _) => $"文件夹已添加，发现 {count} 个新游戏。请继续选择要导入的游戏。",
            _ => $"发现 {count} 个新游戏，请选择要加入书架的游戏。"
        };
    }

    private async Task IgnoreAsync()
    {
        try
        {
            await shell.Folders.IgnoreDiscoveredAsync(presented);
            notice.Text = "这批游戏将不再提醒。可在对应文件夹中恢复提醒。";
        }
        finally
        {
            Refresh();
        }
    }

    private Border SourceCard(LibrarySource source)
    {
        var latest = sources.Scans.FirstOrDefault(x => x.SourceId == source.Id);
        var watch = SourceToggle(source, "发现新游戏时提醒我", s => s.Watch, async enabled =>
        {
            await sources.ConfigureAsync(source.Id, enabled, token);
            watcher.Refresh();
            Refresh();
            notice.Text = enabled ? "已开启自动发现。新游戏会先提醒，不会自动加入书架。" : "已暂停此文件夹的自动发现，仍可手动检查。";
        });
        watch.OnContent = "开启";
        watch.OffContent = "暂停";
        bool steam = source.Kind == LibrarySourceKind.Steam;
        var card = Panel(Label(steam ? "Steam 游戏库" : "游戏库文件夹", 16),
            Label(source.Root.StoredPath), Label(latest?.Message ?? "尚未检查，点击“检查新游戏”。"), watch);
        if (steam)
        {
            var showAll = SourceToggle(source, "显示类型未确认的 Steam 游戏", s => s.ShowUnconfirmedSteam, async enabled =>
            {
                await sources.ConfigureDiscoveryAsync(source.Id, enabled, cancellation: token);
                Refresh();
                notice.Text = enabled ? "已显示类型未确认的游戏，请在导入列表中挑选。" : "仅显示视觉小说目录已收录的作品。";
            });
            AutomationProperties.SetAutomationId(showAll, "ShowUnconfirmedSteam:" + source.Id);
            card.Children.Add(showAll);
            card.Children.Add(Label("默认只列出视觉小说目录已收录的游戏。找不到某款游戏时，可打开此选项。"));
        }
        if (!source.IgnoredCandidates.IsEmpty)
        {
            card.Children.Add(ActionButton($"恢复已忽略游戏的提醒（{source.IgnoredCandidates.Length}）", () => Run(async () =>
            {
                await sources.ConfigureDiscoveryAsync(source.Id, restoreIgnored: true, cancellation: token);
                Refresh();
                notice.Text = "已恢复提醒，可重新选择要导入的游戏。";
            }), "RestoreIgnored:" + source.Id));
        }
        card.Children.Add(ActionButton("从自动发现中移除此文件夹", () => Run(async () =>
        {
            await sources.ConfigureAsync(source.Id, null, token);
            watcher.Refresh();
            Refresh();
            notice.Text = "已停止检查此文件夹。书架中的游戏和磁盘文件均保留。";
        })));
        return new Border
        {
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SurfaceStyle"],
            Padding = new Thickness(16),
            Child = card
        };
    }

    private ToggleSwitch SourceToggle(LibrarySource source, string header, Func<LibrarySource, bool> read,
        Func<bool, Task> save)
    {
        var toggle = new ToggleSwitch { Header = header, IsOn = read(source) };
        bool synchronizing = false;
        toggle.Toggled += async (_, _) =>
        {
            if (synchronizing) return;
            var requested = toggle.IsOn;
            toggle.IsEnabled = false;
            try
            {
                await Run(() => save(requested));
            }
            finally
            {
                // A busy dialog can reject the operation, and persistence can fail.
                // Always display the committed value without creating another write.
                synchronizing = true;
                try
                {
                    var committed = sources.Sources.FirstOrDefault(s => s.Id == source.Id);
                    toggle.IsOn = committed is not null && read(committed);
                    toggle.IsEnabled = committed is not null && !shell.Stopping && !token.IsCancellationRequested;
                }
                finally
                {
                    synchronizing = false;
                }
            }
        };
        return toggle;
    }
}
