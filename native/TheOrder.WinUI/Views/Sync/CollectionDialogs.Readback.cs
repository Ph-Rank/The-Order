using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using TheOrder.Domain;
using TheOrder.Presentation;
using static TheOrder.WinUI.ShellDialog;

namespace TheOrder.WinUI.Views;

internal sealed partial class CollectionDialogs
{
    private async Task ShowSiteLibraryAsync(CollectionSite site)
    {
        if (shell.CommandsBlocked || shell.Stopping || shell.ActiveDialog is not null ||
            shell.DialogOwner.XamlRoot is not { } root)
            return;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        using var loading = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var message = Label("正在验证账号并读取个人库…");
        AutomationProperties.SetAutomationId(message, "CollectionReadbackStatus");
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        var list = new ListView
        {
            SelectionMode = ListViewSelectionMode.Single,
            DisplayMemberPath = nameof(SiteLibraryRow.Summary)
        };
        AutomationProperties.SetAutomationId(list, "CollectionReadbackList");
        var detail = Label("");
        AutomationProperties.SetAutomationId(detail, "CollectionReadbackDetail");
        detail.LineHeight = 23;
        var facts = new ScrollViewer
        {
            Content = detail,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        };
        var reading = new ProgressRing { IsActive = true, Width = 30, Height = 30 };
        var comparison = new Grid { ColumnSpacing = 16, RowSpacing = 12, Visibility = Visibility.Collapsed };
        comparison.DefineColumns(ResponsiveGrid.Star, ResponsiveGrid.Star);
        comparison.DefineRows(GridLength.Auto, GridLength.Auto);
        var right = DialogSection(DialogHeading("本地与远程"), facts);
        comparison.Children.Add(list);
        comparison.Children.Add(right);
        void LayoutComparison(double width)
        {
            bool stacked = width < 616;
            right.StackTrailing(stacked, spanBoth: true);
            Grid.SetColumnSpan(list, stacked ? 2 : 1);
            list.Height = Math.Clamp(root.Size.Height * (stacked ? .28 : .51), 130, stacked ? 210 : 420);
            facts.MaxHeight = stacked ? 160 : list.Height - 76;
        }
        var panel = Panel(message, reading, comparison);
        panel.Width = Math.Clamp(root.Size.Width - 120, 244, 844);
        LayoutComparison(panel.Width);
        comparison.SizeChanged += (_, args) => LayoutComparison(args.NewSize.Width);
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = shell.DialogOwner.ActualTheme,
            Title = CollectionUpdate.SiteName(site) + " · 个人库预览",
            Content = panel,
            CloseButtonText = "关闭",
            PrimaryButtonText = "核对关联",
            IsPrimaryButtonEnabled = false
        };
        dialog.Resources["ContentDialogMaxWidth"] = 896d;
        AutomationProperties.SetAutomationId(dialog, "CollectionReadbackDialog");
        AutomationProperties.SetName(list, "个人库作品与关联状态");
        list.SelectionChanged += (_, _) =>
        {
            var row = list.SelectedItem as SiteLibraryRow;
            detail.Text = row is null ? "" : DescribeCollectionRow(row, site);
            dialog.IsPrimaryButtonEnabled = row is { Local.Length: > 0, Match: not SiteLibraryMatch.Both }
                && row.Remote is not { SubjectType: not 4 } && shell.ViewModel.CanEdit && !shell.ViewModel.IsDirty;
        };
        CancellationTokenRegistration consent = default;
        Task read = Task.CompletedTask;
        async Task LoadAsync()
        {
            try
            {
                var preview = await siteLibraryReadback.ReadAsync(site, loading.Token);
                loading.Token.ThrowIfCancellationRequested();
                consent = preview.AuthorizationChanged.Register(lifetime.Cancel);
                if (preview.Expires is { } expiry)
                {
                    var left = expiry - DateTimeOffset.UtcNow;
                    if (left <= TimeSpan.Zero)
                        lifetime.Cancel();
                    else if (left.TotalMilliseconds <= uint.MaxValue - 1) lifetime.CancelAfter(left);
                }
                lifetime.Token.ThrowIfCancellationRequested();
                message.Text = $"{preview.Account} · 已读取 {preview.RemoteCount} 条"
                    + (preview.Unavailable > 0 ? $" · 另有 {preview.Unavailable} 条无法确认" : "")
                    + (preview.Rows.IsEmpty ? preview.Unavailable > 0 ? " · 无可展示条目" : " · 两边均无记录" : "。选择作品查看差异。");
                list.ItemsSource = preview.Rows;
                if (!preview.Rows.IsEmpty)
                {
                    list.SelectedIndex = 0;
                    comparison.Visibility = Visibility.Visible;
                }
            }
            catch (OperationCanceledException)
            {
                if (!loading.IsCancellationRequested) message.Text = "账号或授权已变化，请重新读取。";
            }
            catch (Exception error)
            {
                if (!loading.IsCancellationRequested)
                    message.Text = "个人库读取未完成。" + (error is CollectionSyncException or BangumiAuthorizationException
                        ? error.Message : "请稍后重新读取。");
            }
            finally
            {
                reading.IsActive = false;
                reading.Visibility = Visibility.Collapsed;
                shell.Settings.Vndb.RefreshState();
                shell.Settings.Bangumi.RefreshState();
            }
        }
        void OnUnload(object sender, RoutedEventArgs e) => lifetime.Cancel();
        using var hide = lifetime.Token.Register(() => shell.DispatcherQueue.TryEnqueue(() =>
        {
            if (shell.ActiveDialog == dialog)
            {
                list.ItemsSource = null;
                detail.Text = "";
                message.Text = "";
                dialog.Hide();
            }
        }));
        shell.SettingsView.Unloaded += OnUnload;
        try
        {
            ContentDialogResult result;
            SiteLibraryRow? selected;
            try
            {
                dialog.Opened += (_, _) => read = LoadAsync();
                dialog.Closing += (_, _) => loading.Cancel();
                result = await dialog.ShowInShellAsync();
                selected = list.SelectedItem as SiteLibraryRow;
            }
            finally
            {
                loading.Cancel();
                await read;
                list.ItemsSource = null;
                detail.Text = message.Text = "";
            }
            if (result == ContentDialogResult.Primary && selected is not null && !lifetime.IsCancellationRequested)
            {
                var problems = selected.Local
                    .Select(e => new CollectionProblem(e.Id, e.Name, selected.Reason, CollectionFields.None,
                    SuggestedId: selected.Remote?.WorkId)).ToArray();
                await ShowCollectionProblemsAsync(site, problems, lifetime.Token);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        finally
        {
            shell.SettingsView.Unloaded -= OnUnload;
            consent.Dispose();
        }
    }

    private static string DescribeCollectionRow(SiteLibraryRow row, CollectionSite site)
    {
        var lines = new List<string>();
        if (row.Remote is { } record)
        {
            var score = record.Rating.HasValue
                ? $"{CollectionUpdate.OutOfTen(site, record.Rating.Value):0.#} / 10"
                : "未评分";
            var medium = record.SubjectType switch
            {
                1 => "书籍",
                2 => "动画",
                3 => "音乐",
                4 => "游戏",
                6 => "三次元",
                _ => "其他媒介"
            };
            lines.Add($"远程 · {medium} {record.WorkId} · {record.StatusLabel} · {score}" +
                (record.IsPrivate is true ? " · 私人收藏" : ""));
            if (!record.Labels.IsEmpty)
                lines.Add("标签 · " + string.Join("、", record.Labels.Select(label => label.Name)));
            if (record.Episodes.HasValue) lines.Add($"章节进度 · {record.Episodes}");
            if (record.Volumes.HasValue) lines.Add($"卷数进度 · {record.Volumes}");
            if (record.Added.HasValue) lines.Add($"添加 · {record.Added.Value.ToLocalTime():g}");
            if (record.Updated.HasValue) lines.Add($"更新 · {record.Updated.Value.ToLocalTime():g}");
            if (record.Voted.HasValue) lines.Add($"评分时间 · {record.Voted.Value.ToLocalTime():g}");
            if (record.Started is { } started) lines.Add("开始 · " + started);
            if (record.Finished is { } finished) lines.Add("结束 · " + finished);
            foreach (var release in record.Releases)
                lines.Add($"发行版 {release.Id} · " + (release.Status switch
                {
                    1 => "待获取",
                    2 => "已持有",
                    3 => "已借出",
                    4 => "已删除",
                    _ => "状态未知"
                }));
            if (!string.IsNullOrEmpty(record.Notes)) lines.Add("远程备注 · " + record.Notes);
        }
        foreach (var entry in row.Local)
        {
            var score =
                entry.RatingAspects is { } aspects ? $"八维均分 {aspects.Average:0.###} / 10（本站折算 {aspects.Rounded} / 10）"
                : entry.PersonalRating.HasValue ? $"{entry.PersonalRating:0.###} / 10" : "未评分";
            lines.Add($"本地 · {entry.Name} · {GameProgress.Label(entry.Status)} · {score}");
        }
        if (row.Match == SiteLibraryMatch.RemoteOnly && row.Remote?.SubjectType == 4)
            lines.Add("若书架中已有这部作品，可从本地条目选择「核对关联」并输入此站点编号。");
        return string.Join("\n", lines);
    }
}
