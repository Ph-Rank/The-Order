using System.Collections.Immutable;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

// Context menus and the selection toolbar call the same commands for one or more shelf IDs.
public sealed partial class LibraryPage
{
    private void OnCardContextRequested(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is not FrameworkElement target || target.Tag is not string id
            || Rows.FirstOrDefault(i => i.Id == id) is not { } item)
            return;
        e.Handled = true;
        ShowCardMenu(item, target, e.TryGetPosition(target, out var point) ? point : null);
    }

    private MenuFlyout? activeCardMenu;

    private void ShowCardMenu(ShelfItem row, FrameworkElement target, Windows.Foundation.Point? position = null)
    {
        var item = row.Game;
        activeCardMenu?.Hide();
        var menu = new MenuFlyout();
        menu.MenuFlyoutPresenterStyle = new Style(typeof(MenuFlyoutPresenter))
        { BasedOn = (Style)Microsoft.UI.Xaml.Application.Current.Resources["OrderDropDownMenuStyle"] };
        menu.MenuFlyoutPresenterStyle.Setters.Add(new Setter(FrameworkElement.RequestedThemeProperty, ActualTheme));
        MenuFlyoutItem Entry(string text, string glyph, Func<Task> action, bool enabled = true,
            string? accelerator = null)
        {
            var entry = new MenuFlyoutItem
            {
                Text = text,
                Icon = new FontIcon { Glyph = glyph },
                IsEnabled = enabled,
                KeyboardAcceleratorTextOverride = accelerator ?? ""
            };
            entry.Click += async (_, _) => await shell.RunPageActionAsync(action);
            return entry;
        }
        if (!selectionMode)
        {
            menu.Items.Add(Entry(UiText.Get("打开详情"), "\uE8A7", () => OpenItem(item), accelerator: "Enter"));
            menu.Items.Add(Entry(UiText.Get("编辑"), "\uE70F", () => EditItemAsync(item), ViewModel.CanEdit));
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(Entry(UiText.Get("启动游戏"), "\uE768", () => shell.Games.QuickLaunchAsync(item.Id, item.Name),
                item.InstallationCount > 0, "Ctrl+Enter"));
            menu.Items.Add(Entry(UiText.Get("启动设置"), "\uE90F", () => shell.Games.OpenLaunchSettingsAsync(item.Id),
                item.InstallationCount > 0 && ViewModel.CanEdit));
            menu.Items.Add(new MenuFlyoutSeparator());
            var canMark = ViewModel.CanEdit && !ViewModel.IsDirty;
            var statusMenu = new MenuFlyoutSubItem
            {
                Text = UiText.Get("游玩状态"), IsEnabled = canMark,
                Icon = new FontIcon { Glyph = "\uE73A" }
            };
            foreach (var status in StatusOrder.Skip(1))
            {
                var option = new RadioMenuFlyoutItem
                {
                    Text = StatusNames.Display(status),
                    GroupName = "LibraryCardStatus",
                    IsChecked = item.Status == status
                };
                option.Click += async (_, _) =>
                {
                    if (item.Status != status) await MarkItemAsync(item.Id, new() { Status = status });
                };
                statusMenu.Items.Add(option);
            }
            menu.Items.Add(statusMenu);
            var favorite = new ToggleMenuFlyoutItem
            {
                Text = UiText.Get("收藏"),
                IsChecked = item.Favorite,
                IsEnabled = canMark
            };
            favorite.Click += async (_, _) => await MarkItemAsync(item.Id, new() { Favorite = favorite.IsChecked });
            menu.Items.Add(favorite);
            menu.Items.Add(Entry(UiText.Get("移动到文件夹"), "\uE8B7", () => ShowFoldersAsync([item.Id]), ViewModel.CanEdit));
            if (ViewModel.DisplayedShelf is { } shelf && shelf.Folders.FirstOrDefault(f => f.GameIds.Contains(item.Id)) is { } folder)
            {
                if (folder.ParentId != Guid.Empty)
                    menu.Items.Add(Entry(UiText.Get("移到上一级"), "\uE74A",
                        () => CommitFolderAsync(shelf, new ShelfFolderEdit.Move([item.Id], folder.ParentId)), ViewModel.CanEdit));
                menu.Items.Add(Entry(UiText.Get("移回书架首页"), "\uE72B",
                    () => CommitFolderAsync(shelf, new ShelfFolderEdit.Move([item.Id], Guid.Empty)), ViewModel.CanEdit));
            }
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(Entry(UiText.Get("选择"), "\uE762", () =>
            {
                SetSelectionMode(true);
                Active.SelectedItems.Add(row);
                return Task.CompletedTask;
            }));
            menu.Items.Add(Entry("从书架移除", "\uE74D", () => shell.RemoveFromLibraryAsync([item.Id]), ViewModel.CanEdit));
        }
        else
        {
            if (!Active.SelectedItems.Contains(row)) Active.SelectedItems.Add(row);
            menu.Items.Add(Entry(UiText.Get("识别所选"), "\uE721", RecognizeSelection));
            menu.Items.Add(Entry(UiText.Get("移动到文件夹"), "\uE8B7", OrganizeSelectionAsync, ViewModel.CanEdit));
            menu.Items.Add(Entry(UiText.Get("批量编辑"), "\uE70F", BatchEdit, ViewModel.CanEdit));
            menu.Items.Add(Entry("移除所选作品", "\uE74D", RemoveSelection, ViewModel.CanEdit));
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(Entry(UiText.Get("完成选择"), "\uE73E", () =>
            {
                SetSelectionMode(false);
                return Task.CompletedTask;
            }, accelerator: "Esc"));
        }
        activeCardMenu = menu;
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(activeCardMenu, menu)) activeCardMenu = null;
        };
        if (position is { } at)
            menu.ShowAt(target, new FlyoutShowOptions { Position = at });
        else menu.ShowAt(target);
    }

    private Task MarkItemAsync(string id, BulkPersonalPatch patch) =>
        shell.RunPageActionAsync(() => ViewModel.BatchAsync([id], patch));

    private async void OnRecognize(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(RecognizeSelection);

    private async void OnRemoveSelected(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(RemoveSelection);

    private async Task RemoveSelection()
    {
        var ids = SelectedIds().ToImmutableArray();
        if (!ids.IsEmpty) await shell.RemoveFromLibraryAsync(ids);
    }

    private Task RecognizeSelection() =>
        shell.RecognizeSelectionAsync(SelectedIds().ToImmutableArray());

    private async void OnBatch(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(BatchEdit);

    private bool editingItem;

    private async Task EditItemAsync(GameSummary item)
    {
        if (editingItem || !ViewModel.CanEdit) return;
        editingItem = true;
        try
        {
            if (!await shell.ResolveUnsavedAsync()) return;
            if (await ViewModel.LoadPersonalEditAsync(item.Id) is not { } draft || !IsLoaded) return;
            await new PersonalEditDialog(draft, ViewModel.SavePersonalEditAsync)
            {
                XamlRoot = XamlRoot,
                RequestedTheme = ActualTheme
            }.ShowInShellAsync();
        }
        finally
        {
            editingItem = false;
        }
    }

    private async Task<bool> ValidBatchSizeAsync(int count)
    {
        if (BulkPersonalPatch.SupportsCount(count)) return true;
        await new ContentDialog
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme,
            Title = UiText.Get("请选择作品"),
            Content = UiText.Format($"批量修改支持 1 至 {BulkPersonalPatch.MaxEntries} 个条目。"),
            CloseButtonText = UiText.Get("知道了")
        }.ShowInShellAsync();
        return false;
    }

    private async Task BatchEdit()
    {
        var ids = SelectedIds().ToImmutableArray();
        if (!await ValidBatchSizeAsync(ids.Length)) return;
        await new PersonalEditDialog(ids, ViewModel)
        {
            XamlRoot = XamlRoot,
            RequestedTheme = ActualTheme
        }.ShowInShellAsync();
    }
}
