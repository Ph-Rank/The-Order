using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Windows.System;
using TheOrder.Domain;
using TheOrder.Presentation;
using static TheOrder.WinUI.ShellDialog;

namespace TheOrder.WinUI.Views;

// One review owns its lookup. Only the entry, accounts and optional retry shown
// together in the last valid preview can be confirmed.
internal sealed class CollectionBindingDialog(MainWindow shell, CollectionSite site,
    CollectionBindingClient collectionBinding, Func<CollectionTargets> captureTargets,
    Func<CollectionTargets, CollectionWriteBatch[], Task> enqueue, CancellationToken cancellation)
{
    private readonly string siteName = CollectionUpdate.SiteName(site);
    private readonly ListView list = new() { SelectionMode = ListViewSelectionMode.Single };
    private readonly TextBox identifier = new() { MaxLength = 2048, MinWidth = 0 };
    private readonly Button read = new() { Content = "读取预览", VerticalAlignment = VerticalAlignment.Bottom };
    private readonly TextBlock notice = Label("");
    private readonly PageRequest lookup = new();
    private readonly ContentDialog dialog = new()
    {
        PrimaryButtonText = "确认绑定",
        CloseButtonText = "关闭",
        DefaultButton = ContentDialogButton.None,
        IsPrimaryButtonEnabled = false
    };

    private (CollectionBindingPreview Entry, CollectionTargets Accounts, CollectionUpdate? Retry)? preview;
    private bool saving;

    public async Task ShowAsync(XamlRoot root, IReadOnlyList<CollectionProblem> problems, bool fromLibrary)
    {
        Configure(root, problems, fromLibrary);
        try
        {
            await dialog.ShowInShellAsync(cancellation);
        }
        finally
        {
            lookup.Cancel(close: true);
            preview = null;
        }
    }

    private void Configure(XamlRoot root, IReadOnlyList<CollectionProblem> problems, bool fromLibrary)
    {
        list.MaxHeight = Math.Clamp(root.Size.Height / 3, 72, 260);
        AutomationProperties.SetName(list, "未完成作品");
        AutomationProperties.SetAutomationId(list, "CollectionProblemList");
        foreach (var problem in problems)
        {
            var row = Label($"{problem.Name}\n{problem.Reason}");
            row.Tag = problem;
            list.Items.Add(row);
        }

        identifier.Header = $"{siteName} 作品编号或链接";
        identifier.PlaceholderText = site == CollectionSite.Vndb ? "例如 v1234" : "例如 1234";
        AutomationProperties.SetName(identifier, $"{siteName} 作品编号或链接");
        AutomationProperties.SetAutomationId(identifier, "CollectionBindingIdentifier");
        AutomationProperties.SetAutomationId(read, "CollectionBindingRead");
        read.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["AccentButtonStyle"];
        var fields = new Grid { ColumnSpacing = 12 };
        fields.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        fields.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        Grid.SetColumn(read, 1);
        fields.Children.Add(identifier);
        fields.Children.Add(read);
        AutomationProperties.SetAutomationId(notice, "CollectionBindingNotice");
        AutomationProperties.SetLiveSetting(notice, AutomationLiveSetting.Polite);
        var scroll = new ScrollViewer
        {
            Content = Panel(list, DialogSection(fields, notice)),
            Width = Math.Clamp(root.Size.Width - 120, 244, 620),
            MaxHeight = Math.Clamp(root.Size.Height - 200, 148, 500),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        dialog.XamlRoot = root;
        dialog.RequestedTheme = shell.DialogOwner.ActualTheme;
        dialog.Title = fromLibrary ? $"{siteName}个人库 · 核对关联" : $"{siteName}同步 · 未完成作品";
        dialog.Resources["ContentDialogMaxWidth"] = 672d;
        dialog.Content = scroll;
        AutomationProperties.SetAutomationId(dialog, "CollectionBindingDialog");
        list.SelectionChanged += (_, _) => SelectProblem();
        identifier.TextChanged += (_, _) => Reset();
        read.Click += async (_, _) => await ReadPreviewAsync();
        identifier.KeyDown += async (_, args) =>
        {
            if (args.Key != VirtualKey.Enter) return;
            args.Handled = true;
            await ReadPreviewAsync();
        };
        dialog.Closing += (_, args) =>
        {
            if (saving) args.Cancel = true;
        };
        dialog.PrimaryButtonClick += OnConfirmBinding;
        list.SelectedIndex = 0;
        dialog.Opened += (_, _) =>
        {
            identifier.Focus(FocusState.Programmatic);
            identifier.SelectAll();
        };
    }

    private void UpdateButtons()
    {
        var selected = list.SelectedItem is TextBlock { Tag: CollectionProblem };
        identifier.IsEnabled = selected && !saving;
        read.IsEnabled = identifier.IsEnabled && lookup.Idle && !string.IsNullOrWhiteSpace(identifier.Text);
        dialog.IsPrimaryButtonEnabled = selected && preview is not null && !saving;
        dialog.PrimaryButtonText = preview?.Retry is not null ? "绑定并重试"
            : list.SelectedItem is TextBlock { Tag: CollectionProblem { CatalogAssociation: true } }
                ? "更新关联"
                : "确认绑定";
    }

    private void Reset()
    {
        lookup.Cancel();
        preview = null;
        notice.Text = "";
        UpdateButtons();
    }

    private void SelectProblem()
    {
        var problem = (list.SelectedItem as TextBlock)?.Tag as CollectionProblem;
        var entry = shell.CurrentLibrary?.Find(problem?.EntryId);
        identifier.Text = entry is null ? "" : problem?.SuggestedId ?? (problem?.CatalogAssociation == true
            ? entry.Metadata?.Id : CollectionIdentity.Resolve(entry, site)) ?? "";
        Reset();
        if (problem is not null && entry is null) notice.Text = "这部作品已从书架移除。";
    }

    private Task ReadPreviewAsync()
    {
        if (!read.IsEnabled || list.SelectedItem is not TextBlock { Tag: CollectionProblem problem })
            return Task.CompletedTask;
        Reset();
        return lookup.RunAsync(async token =>
        {
            UpdateButtons();
            notice.Text = "正在读取作品…";
            var found = await collectionBinding.ReadAsync(problem.EntryId, site, identifier.Text,
                shell.Settings.Browsing.ShowNsfw, token);
            if (token.IsCancellationRequested) return;
            var targets = captureTargets();
            var retry = targets.Includes(site) ? found.UpdateFor(problem.Fields) : null;
            preview = (found, targets, retry);
            var date = found.ReleaseDate is { Length: > 0 } released ? $" · {released}" : "";
            notice.Text = $"{found.Title}（{found.WorkId}）{date}";
            if (retry is not null)
            {
                var record = retry.Status is null ? "评分" : retry.Rating is null ? "游玩状态" : "游玩状态与评分";
                notice.Text += $"\n将重试写入{record}。";
                if (site == CollectionSite.NextMoe && retry.Rating.HasValue)
                    notice.Text += "NextMoe 评分会公开显示。";
            }
        }, error =>
        {
            if (error is not null && !cancellation.IsCancellationRequested)
                notice.Text = error is InvalidDataException or OnlineException or BangumiRelationsException
                    ? error.Message : "读取作品失败，请重新读取预览。";
            UpdateButtons();
        }, cancellation);
    }

    private async void OnConfirmBinding(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true;
        if (saving || shell.CommandsBlocked || cancellation.IsCancellationRequested ||
            preview is not { } confirmed ||
            list.SelectedItem is not TextBlock { Tag: CollectionProblem problem } row)
            return;
        if (!shell.ViewModel.CanEdit || shell.ViewModel.IsDirty)
        {
            notice.Text = "当前无法保存，请等待书架操作完成后重试。";
            return;
        }

        var deferral = args.GetDeferral();
        var (selected, target, update) = confirmed;
        saving = true;
        list.IsEnabled = false;
        UpdateButtons();
        try
        {
            var result = await shell.ViewModel.ApplyLibraryChangeAsync(async token =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, cancellation);
                return await target.ConfirmBindingAsync(collectionBinding, selected, problem, linked.Token);
            }, preserveSelection: true);
            if (!result.IsCommitted)
            {
                if (result.Outcome == ClientOutcome.Conflict) Reset();
                notice.Text = result.Outcome == ClientOutcome.Conflict ? "作品关联已变化，请重新读取预览。" : result.Message;
                return;
            }

            if (!shell.Stopping && !cancellation.IsCancellationRequested)
            {
                if (update is not null)
                    _ = enqueue(target,
                        [new(site, [new(problem.EntryId, problem.Name, update, problem.Fields)], [], [])]);
                else if (problem.CatalogAssociation)
                    _ = shell.Settings.NextMoe.AutomaticAsync(force: true);
                else
                    shell.StatusView.Post(new($"{siteName}同步", $"已保存《{problem.Name}》的同步编号 {selected.WorkId}。",
                        InfoBarSeverity.Success));
            }

            var index = list.SelectedIndex;
            list.Items.Remove(row);
            if (list.Items.Count == 0)
                args.Cancel = false;
            else list.SelectedIndex = Math.Min(index, list.Items.Count - 1);
        }
        catch (Exception)
        {
            notice.Text = "保存同步编号时发生错误，请核对后重试。";
        }
        finally
        {
            saving = false;
            list.IsEnabled = true;
            UpdateButtons();
            // Closing is vetoed during a save. Honor a revocation/exit
            // that arrived while the atomic write was finishing.
            if (cancellation.IsCancellationRequested) args.Cancel = false;
            deferral.Complete();
        }
    }
}
