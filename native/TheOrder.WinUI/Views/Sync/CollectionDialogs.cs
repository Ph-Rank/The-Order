using System.Collections.Immutable;
using Microsoft.UI.Xaml.Automation;
using TheOrder.Domain;
using TheOrder.Presentation;
using static TheOrder.WinUI.ShellDialog;

namespace TheOrder.WinUI.Views;

internal sealed partial class CollectionDialogs(MainWindow shell, CollectionBindingClient collectionBinding,
    SiteLibraryReadback siteLibraryReadback, Func<CollectionTargets> captureTargets)
{
    private Task writes = Task.CompletedTask;
    private Task previewTask = Task.CompletedTask;
    private CancellationTokenSource? lifetime;

    private CancellationToken Token =>
        (lifetime ??= CancellationTokenSource.CreateLinkedTokenSource(shell.Lifetime)).Token;

    internal bool Writing => !writes.IsCompleted;

    internal Task DrainAsync() => Task.WhenAll(writes, previewTask);

    internal void Cancel()
    {
        var pending = lifetime;
        lifetime = null;
        pending?.Cancel();
        pending?.Dispose();
    }

    internal Task PreviewCurrentCollectionAsync() => PreviewCollection(ShowCollectionSyncAsync);

    internal Task PreviewSiteLibraryAsync(CollectionSite site) =>
        PreviewCollection(() => ShowSiteLibraryAsync(site));

    internal Task WriteLibraryCollectionsAsync() => WriteCollectionEditsAsync(
        shell.CurrentLibrary?.Entries.Select(entry => new CollectionEdit(entry, CollectionFields.All))
            .ToImmutableArray() ?? [],
        requested: true);

    private Task PreviewCollection(Func<Task> show)
        => previewTask.IsCompleted ? ViewCommand.Track(ref previewTask, show) : previewTask;

    internal Task OpenNextMoeSyncIssues() => OpenCollectionProblems(CollectionSite.NextMoe,
        shell.Settings.NextMoe.AssociationIssues.Where(issue => issue.EntryId is not null)
            .Select(issue => new CollectionProblem(issue.EntryId!, issue.Title, issue.Reason, CollectionFields.None,
                issue.WorkId, issue.SuggestedId, CatalogAssociation: true)).ToArray());

    internal async Task WriteCollectionEditsAsync(ImmutableArray<CollectionEdit> edits, bool requested)
    {
        if (shell.CommandsBlocked || shell.Stopping || requested && !shell.ViewModel.CanEdit)
            return;
        try
        {
            if (edits.IsDefaultOrEmpty)
            {
                if (requested) shell.StatusView.Post(new("写入状态与评分", "书架中暂无作品。"));
                return;
            }

            var targets = captureTargets();
            var batches = Enum.GetValues<CollectionSite>().Select(site => targets.Prepare(site, edits)).ToArray();
            await QueueCollectionWrites(targets, batches);
        }
        catch (Exception)
        {
            if (!shell.Stopping)
                shell.StatusView.Post(new("写入状态与评分", "网站写入未完成，可在设置中重新写入。", InfoBarSeverity.Error));
        }
    }

    private Task QueueCollectionWrites(CollectionTargets targets, CollectionWriteBatch[] batches)
    {
        // A status update can re-enter the window before the first await. Publish
        // this batch before starting it so the next batch sees the right predecessor.
        Task previous = writes;
        var cancellation = Token;
        return ViewCommand.Track(ref writes, () => WriteCollectionAfterAsync(previous, targets, batches, cancellation));
    }

    private async Task WriteCollectionAfterAsync(Task previous, CollectionTargets targets,
        CollectionWriteBatch[] batches, CancellationToken queued)
    {
        await previous;
        if (queued.IsCancellationRequested || shell.Stopping) return;
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(queued);
        var cancellation = scope.Token;
        var cancel = new TaskCancellation("取消写入", scope.Cancel, "CancelCollectionWrite");
        int processed = 0;
        var total = batches.Sum(batch => batch.Writes.Length);
        try
        {
            if (total > 0) ShowProgress(processed);
            foreach (var batch in batches)
            {
                cancellation.ThrowIfCancellationRequested();
                var site = batch.Site;
                var title = CollectionUpdate.SiteName(site) + "同步";
                if (batch.Unavailable is { } unavailable)
                {
                    shell.StatusView.Post(new(title, unavailable));
                    continue;
                }
                var (message, failed, needsReview, problems) =
                    await targets.SubmitAsync(batch, position => ShowProgress(processed + position), cancellation);
                processed += batch.Writes.Length;
                if (batch.Writes.Length > 0) ShowProgress(processed);
                var severity = failed ? InfoBarSeverity.Error : needsReview ? InfoBarSeverity.Warning
                    : batch.Completed > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Informational;
                shell.StatusView.Post(new(title, message, severity, problems.Count > 0
                    ? new("查看未完成作品", () => OpenCollectionProblems(site, problems), $"CollectionIssues{site}")
                    : null,
                    RequiresAction: needsReview));
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (!queued.IsCancellationRequested && !shell.Stopping)
                shell.StatusView.Post(new("写入状态与评分", $"已停止写入，已完成 {batches.Sum(batch => batch.Completed)} 项。",
                    InfoBarSeverity.Informational));
        }
        catch (Exception)
        {
            if (!shell.Stopping)
                shell.StatusView.Post(new("写入状态与评分", "网站写入未完成，可在设置中重新写入。", InfoBarSeverity.Error));
        }
        finally
        {
            shell.StatusView.ClearTask("collection-sync");
        }

        void ShowProgress(int count) => shell.StatusView.SetTask("collection-sync", "写入状态与评分",
            $"已处理 {count} / {total} 项", 100d * count / total, cancel);
    }

    internal async Task<bool> ConfirmCatalogRedirectAsync(LibraryEntry entry, WorkMetadata canonical,
        CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (shell.Stopping || shell.DialogOwner.XamlRoot is null || shell.ViewModel.SelectedId != entry.Id)
            return false;
        var preview = Panel(Label(entry.Name),
            Label($"NextMoe 已将 #{entry.Metadata!.Id} 合并到 #{canonical.Id} · {canonical.Title}"),
            Label("更新在线关联和目录资料，保留书架名称、个人封面、安装与游玩记录。"));
        var dialog = shell.DialogOwner.Confirmation("确认更新 NextMoe 关联", preview, "更新关联");
        return await dialog.ShowInShellAsync(cancellation) == ContentDialogResult.Primary;
    }

    private Task OpenCollectionProblems(CollectionSite site, IReadOnlyList<CollectionProblem> problems)
        => PreviewCollection(() => ShowCollectionProblemsAsync(site, problems));

    private async Task ShowCollectionProblemsAsync(CollectionSite site, IReadOnlyList<CollectionProblem> problems,
        CancellationToken consent = default)
    {
        if (problems.Count == 0 || shell.CommandsBlocked || shell.Stopping || shell.ActiveDialog is not null ||
            shell.DialogOwner.XamlRoot is not { } root)
            return;
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(Token, consent);
        scope.Token.ThrowIfCancellationRequested();
        var review = new CollectionBindingDialog(shell, site, collectionBinding, captureTargets,
            QueueCollectionWrites, scope.Token);
        try
        {
            await review.ShowAsync(root, problems, fromLibrary: consent.CanBeCanceled);
        }
        finally
        {
            scope.Cancel();
        }
    }

    private async Task ShowCollectionSyncAsync()
    {
        if (shell.CommandsBlocked || shell.Stopping || shell.ViewModel.SelectedId is not { } id)
            return;
        var cancellation = Token;
        try
        {
            if (!await shell.ResolveUnsavedAsync() || shell.ViewModel.SelectedId != id
                || shell.CurrentLibrary?.Find(id) is not { } entry)
                return;
            await shell.Settings.Bangumi.RefreshIfDueAsync();
            cancellation.ThrowIfCancellationRequested();
            if (shell.ViewModel.SelectedId != id || shell.ViewModel.Page != WorkspacePage.Details)
                return;
            var targets = captureTargets();
            var sites = Enum.GetValues<CollectionSite>()
                .Select(site => (Site: site, Update: CollectionUpdate.From(entry, site))).ToArray();
            var connect = sites.FirstOrDefault(item => item.Update is not null &&
                !targets.Includes(item.Site)).Update?.Site;
            var options = new List<(CollectionUpdate Update, CheckBox Check)>();
            var panel = new StackPanel { Spacing = 12 };
            if (sites.All(item => item.Update is null) && entry.Status == GameProgress.Default &&
                entry.PersonalRating is null or 0)
                panel.Children.Add(new TextBlock
                {
                    Text = "请先设置游玩状态或 1 至 10 分的评分。",
                    TextWrapping = TextWrapping.Wrap
                });
            else
            {
                panel.Children.Add(DialogHeading(entry.Name));
                panel.Children.Add(Label("将本机记录写入勾选的网站。"));
                foreach (var (site, update) in sites) AddSite(update, site);
                if (options.Any(item => item.Update is { Site: CollectionSite.NextMoe, Rating: not null }))
                    panel.Children.Add(new InfoBar
                    {
                        IsOpen = true,
                        IsClosable = false,
                        Severity = InfoBarSeverity.Warning,
                        Message = "同步的 NextMoe 评分会公开显示。"
                    });
            }
            var dialog = new ContentDialog
            {
                Title = "同步状态与评分",
                XamlRoot = shell.DialogOwner.XamlRoot,
                RequestedTheme = shell.DialogOwner.ActualTheme,
                Content = panel,
                CloseButtonText = "关闭",
                PrimaryButtonText = options.Count == 0 ? "" : "确认同步",
                SecondaryButtonText = connect is null ? "" : "账号设置",
                DefaultButton = ContentDialogButton.Close
            };
            AutomationProperties.SetAutomationId(dialog, "SyncWorkCollection");
            foreach (var option in options)
            {
                option.Check.Checked += (_, _) => dialog.IsPrimaryButtonEnabled = true;
                option.Check.Unchecked += (_, _) => dialog.IsPrimaryButtonEnabled = options
                    .Any(item => item.Check.IsChecked == true);
            }
            cancellation.ThrowIfCancellationRequested();
            var answer = await dialog.ShowInShellAsync(cancellation);
            cancellation.ThrowIfCancellationRequested();
            if (answer == ContentDialogResult.Secondary)
            {
                await shell.Navigate(WorkspacePage.Settings);
                if (shell.ViewModel.Page == WorkspacePage.Settings)
                {
                    if (connect == CollectionSite.Vndb)
                        shell.SettingsView.RevealVndb();
                    else if (connect == CollectionSite.Bangumi)
                        shell.SettingsView.RevealBangumi();
                    else shell.SettingsView.RevealSources();
                }
                return;
            }
            if (answer != ContentDialogResult.Primary || shell.Stopping || shell.CommandsBlocked)
                return;
            var batches = options.Where(option => option.Check.IsChecked == true)
                .Select(option => new CollectionWriteBatch(option.Update.Site,
                    [new(id, entry.Name, option.Update)], [], [])).ToArray();
            if (batches.Length > 0)
                await QueueCollectionWrites(targets, batches);

            void AddSite(CollectionUpdate? update, CollectionSite site)
            {
                var name = CollectionUpdate.SiteName(site);
                var authorized = targets.Includes(site);
                if (!authorized || update is null)
                {
                    var reason = Label(!authorized ? "请先连接账号" : "缺少可同步的作品关联或记录");
                    reason.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SecondaryTextStyle"];
                    var line = new TagFlowPanel { HorizontalSpacing = 12, VerticalSpacing = 4, MaximumItemWidth = 416 };
                    line.Children.Add(Label(name));
                    line.Children.Add(reason);
                    panel.Children.Add(line);
                    return;
                }
                var check = new CheckBox
                {
                    Content = new TextBlock
                    {
                        Text = update.Summary(entry.Status, entry.PersonalRating),
                        TextWrapping = TextWrapping.Wrap
                    },
                    IsChecked = true
                };
                AutomationProperties.SetAutomationId(check, $"{site}CollectionSync");
                panel.Children.Add(DialogSection(check));
                options.Add((update, check));
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception)
        {
            shell.StatusView.Post(new("同步状态与评分", "无法打开同步，请稍后重试。", InfoBarSeverity.Error));
        }
    }

    internal async Task ImportNextMoeRatingsAsync()
    {
        if (shell.CommandsBlocked || shell.Stopping || !shell.Settings.NextMoe.CanImportRatings)
            return;
        shell.StatusView.SetTask("nextmoe-ratings", "读入 NextMoe 评分", "正在读取评分。",
            cancel: new("取消读入", shell.Settings.NextMoe.Cancel, "CancelNextMoeRatingImport"));
        try
        {
            if (await shell.Settings.NextMoe.ImportRatingsAsync() is { } count)
                shell.StatusView.Post(new("NextMoe", $"已读入 {count} 部书架作品的评分。", InfoBarSeverity.Success));
        }
        finally
        {
            shell.StatusView.ClearTask("nextmoe-ratings");
        }
    }
}
