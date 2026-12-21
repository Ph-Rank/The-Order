using Microsoft.UI.Xaml.Automation;
using TheOrder.Presentation;
using TheOrder.WinUI.Views;

namespace TheOrder.WinUI;

public sealed partial class MainWindow
{
    internal bool Navigating { get; private set; }
    internal bool CanNavigate => startupReady && !CommandsBlocked && ActiveDialog is null;

    private string? shownGameId;

    private void UpdateStatusBadge()
    {
        StatusBadge.Visibility = StatusView.HasUnreadAttention ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetName(StatusNavigation, StatusView.HasUnreadAttention ? "状态，有未读提醒" : "状态");
    }

    private void ShowPage()
    {
        FrameworkElement destination = ViewModel.Page switch
        {
            WorkspacePage.Playground => Playground.OpenView(),
            WorkspacePage.Statistics => statisticsPage,
            WorkspacePage.Online => OnlineView,
            WorkspacePage.Details => DetailsPage,
            WorkspacePage.Settings => SettingsView,
            WorkspacePage.Status => StatusView,
            WorkspacePage.Plugins => pluginsPage ??= new(illusoryBody),
            WorkspacePage.Import => ImportView,
            WorkspacePage.Installations => InstallationsPage,
            _ => LibraryView
        };
        Playground.FollowTheme(materialPolicy?.HighContrast);
        StatusView.SetViewing(ViewModel.Page == WorkspacePage.Status);
        var previous = PageContent.Content;
        var changed = !ReferenceEquals(previous, destination);
        var gameId = ReferenceEquals(destination, DetailsPage) ? ViewModel.SelectedId : null;
        var changedGame = shownGameId != gameId;
        shownGameId = gameId;
        if (changed)
        {
            testPanel?.Probe.LeaveGallery();
            if (ReferenceEquals(PageContent.Content, OnlineView)) catalog.Online.Leave();
            // Release the detail artwork while its graphics owner is still in the live tree.
            if (ViewModel.Page != WorkspacePage.Details) DetailsPage.ReleaseStageBeforeLeave();
            PageContent.Content = destination;
            PageSwapCount++;
        }
        rail.Select(ViewModel.Section);
        if (changed && ViewModel.Page == WorkspacePage.Statistics)
            _ = statisticsPage.RefreshAsync();
        RefreshBackNavigation();
        if (changed || changedGame)
        {
            AnimatePage(ViewModel.Page switch
            {
                WorkspacePage.Details when ReferenceEquals(previous, InstallationsPage) => PageMotion.Back,
                WorkspacePage.Details or WorkspacePage.Installations or WorkspacePage.Import => PageMotion.Forward,
                WorkspacePage.Library when ReferenceEquals(previous, DetailsPage) || ReferenceEquals(previous, ImportView)
                    || ReferenceEquals(previous, InstallationsPage) => PageMotion.Back,
                _ => PageMotion.Rise
            });
        }
    }

    internal async Task Navigate(WorkspacePage page, string? id = null, WorkspacePage returnTo = WorkspacePage.Library)
    {
        if (!CanNavigate) return;
        if (page == WorkspacePage.Recognition)
        {
            await OpenPendingReviewAsync();
            return;
        }
        Games.Installations.Invalidate();
        if (Navigating) return;
        Navigating = true;
        try
        {
            if (!await ResolveInstallationDraft() || !await ViewModel.NavigateAsync(page, id, ChooseUnsaved, returnTo))
                rail.Select(ViewModel.Section);
        }
        catch (Exception)
        {
            rail.Select(ViewModel.Section);
            ViewModel.ReportUnexpected();
        }
        finally
        {
            Navigating = false;
        }
    }

    private async void OnNavigationInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.InvokedItemContainer is not RailNavigationItem item) return;
        if (testPanel?.Probe.ShowTestPage(item.Tag) == true) return;
        var page = NavigationRail.Destination(item);
        if (page == ViewModel.Page && page == WorkspacePage.Library && ViewModel.CurrentFolder != null)
        {
            await LibraryView.ReturnHomeAsync();
            return;
        }
        if (page == ViewModel.Page && page is WorkspacePage.Settings or WorkspacePage.Plugins)
        {
            await GoBackAsync();
            return;
        }
        await Navigate(page);
    }

    private async void OnTitleBack(TitleBar sender, object args) => await GoBackAsync();

    private void RefreshBackNavigation()
    {
        var canGoBack = ViewModel.Page == WorkspacePage.Library && ViewModel.FolderName != null
            || ShellNavigationPolicy.CanGoBack(ViewModel.Page, OnlineView.IsBrowsing);
        AppTitleBar.IsBackButtonVisible = canGoBack;
        AppTitleBar.IsBackButtonEnabled = canGoBack && !CommandsBlocked;
        // The native title bar creates this part lazily. Keep the existing automation contract.
        if (canGoBack && VisualTree.Find<Button>(AppTitleBar, "PART_BackButton") is { } button)
        {
            AutomationProperties.SetAutomationId(button, "GoBack");
            AutomationProperties.SetName(button, UiText.Get("返回上一页"));
            ToolTipService.SetToolTip(button, UiText.Get("返回上一页"));
        }
    }

    internal async Task GoBackAsync()
    {
        if (!CanNavigate) return;
        if (ViewModel.Page == WorkspacePage.Library && ViewModel.FolderName != null)
        {
            await LibraryView.UpOneLevelAsync();
            return;
        }
        if (ViewModel.Page == WorkspacePage.Plugins)
        {
            pluginsPage?.TryGoBack();
            return;
        }
        if (ViewModel.Page == WorkspacePage.Settings)
        {
            SettingsView.TryGoBack();
            return;
        }
        if (!ShellNavigationPolicy.CanGoBack(ViewModel.Page, OnlineView.IsBrowsing)) return;
        if (ViewModel.Page == WorkspacePage.Details && await DetailsPage.GoBackCatalogAsync())
            return;
        if (ViewModel.Page == WorkspacePage.Online)
        {
            await OnlineView.GoBackAsync();
            return;
        }
        if (ShellNavigationPolicy.Parent(ViewModel.Page, ViewModel.Section) is { } parent)
            await Navigate(parent, parent == WorkspacePage.Details
                ? ShellNavigationPolicy.ParentGameId(ViewModel.Page, ViewModel.SelectedId, files.GameId)
                : null, ViewModel.Section);
    }

    private Task<UnsavedChoice> ChooseUnsaved()
        => AskBeforeLeaving(UiText.Get("保留尚未保存的修改？"), UiText.Get("离开前可以保存修改，或放弃草稿。"));

    private async Task<UnsavedChoice> AskBeforeLeaving(string title, string reason)
    {
        var dialog = Root.Confirmation(title, reason, UiText.Get("保存并继续"), UiText.Get("继续编辑"));
        dialog.SecondaryButtonText = UiText.Get("放弃草稿");
        return await dialog.ShowInShellAsync() switch
        {
            ContentDialogResult.Primary => UnsavedChoice.Save,
            ContentDialogResult.Secondary => UnsavedChoice.Discard,
            _ => UnsavedChoice.Stay
        };
    }

    public async Task<bool> ResolveUnsavedAsync()
    {
        if (Navigating) return false;
        var defaults = Settings.LaunchDefaults;
        if (defaults.HasChanges)
        {
            var dialog = Root.Confirmation("保留全局启动设置的修改？", "辅助工具的默认行为尚未保存。", "保存并继续", "继续编辑");
            dialog.SecondaryButtonText = "放弃修改";
            var choice = await dialog.ShowInShellAsync();
            if (choice == ContentDialogResult.Secondary)
                defaults.Cancel();
            else if (choice == ContentDialogResult.Primary)
            {
                await defaults.SaveAsync();
                if (defaults.HasChanges) return false;
            }
            else return false;
        }
        return await ResolveInstallationDraft() && await ViewModel.ResolveUnsavedAsync(ChooseUnsaved);
    }

    private async Task<bool> ResolveInstallationDraft()
    {
        await files.WaitForMutationAsync();
        if (files.Draft is not { } draft) return true;
        if (draft.HasChanges)
        {
            var choice = await AskBeforeLeaving(UiText.Get("保留安装草稿？"), UiText.Get("安装路径和参数尚未保存。"));
            if (choice == UnsavedChoice.Stay) return false;
            if (choice == UnsavedChoice.Save)
            {
                await files.SaveAsync();
                return files.Draft is null;
            }
        }
        files.CancelDraft();
        return true;
    }
}
