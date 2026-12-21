using System.Collections.Immutable;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using TheOrder.Presentation;
using Windows.ApplicationModel.DataTransfer;

namespace TheOrder.WinUI.Views;

public sealed record ShelfFolderCard(ShelfFolder Folder, int Children)
{
    public string Name => Folder.Name;
    public string ItemCountLabel => Children == 0
        ? UiText.Format($"{Folder.GameIds.Length:N0} 部作品")
        : UiText.Format($"{Folder.GameIds.Length + Children:N0} 个项目");
    public string FolderTip => $"{Name} · {ItemCountLabel}";
    public override string ToString() => Name;
}

public sealed partial class ShelfStyleSelector : StyleSelector
{
    public Style Game { get; set; } = null!;
    public Style Folder { get; set; } = null!;

    protected override Style SelectStyleCore(object item, DependencyObject container) => item is ShelfFolderCard ? Folder : Game;
}

public sealed partial class LibraryPage
{
    private ImmutableArray<ShelfFolder> renderedFolders;
    private IReadOnlyList<ShelfItem>? renderedGames;
    private object[]? mixedItems;
    private Guid displayedFolder;
    private Guid CurrentId => ViewModel.CurrentFolder?.Id ?? Guid.Empty;

    // Folders and games share a virtualized source. Preserve it while a session or cover refreshes.
    private IReadOnlyList<object> ShelfItems()
    {
        var games = Rows;
        var folders = ViewModel.VisibleFolders;
        if (folders.IsEmpty)
        {
            renderedGames = null;
            renderedFolders = default;
            mixedItems = null;
            return games;
        }
        if (mixedItems == null || renderedFolders != ViewModel.DisplayedShelf!.Folders || !ReferenceEquals(renderedGames, games))
        {
            renderedFolders = ViewModel.DisplayedShelf!.Folders;
            renderedGames = games;
            var counts = renderedFolders.CountBy(f => f.ParentId).ToDictionary();
            mixedItems = [.. folders.Select(f => new ShelfFolderCard(f, counts.GetValueOrDefault(f.Id))), .. games];
        }
        return mixedItems;
    }

    private void UpdateFolderChrome()
    {
        var folder = ViewModel.CurrentFolder;
        var inside = folder != null;
        var showingFolders = !ViewModel.VisibleFolders.IsEmpty;
        GameGrid.CanDragItems = GameList.CanDragItems = inside || showingFolders;
        if (displayedFolder != CurrentId || showingFolders != (mixedItems != null))
        {
            mixedItems = null;
            displayedFolder = CurrentId;
            displayedQuery = null;
            VisualTree.Find<ScrollViewer>(Active)?.ChangeView(null, 0, null, true);
        }
        FolderBreadcrumb.Visibility = RenameCurrentFolder.Visibility = MoveCurrentFolder.Visibility =
            DeleteCurrentFolder.Visibility = VisibilityFor.When(inside);
        var path = folder == null ? null : FolderPath(folder, ViewModel.DisplayedShelf!.Folders.ToDictionary(f => f.Id));
        var parent = path is { Count: > 1 } ? path[^2] : null;
        AncestorCrumb.Visibility = VisibilityFor.When(path is { Count: > 2 });
        AncestorCommand.Tag = path;
        ParentCrumb.Visibility = VisibilityFor.When(parent != null);
        ParentCommand.Tag = parent;
        ParentLabel.Text = parent?.Name ?? "";
        ShelfHeading.Text = folder?.Name ?? UiText.Get("书架");
        ToolTipService.SetToolTip(ShelfHeading, path == null ? null : FormatPath(path));
        ToolTipService.SetToolTip(ParentCommand, parent?.Name);
        FitShelfHeading(LibraryCanvas.ActualWidth);
        LibrarySearch.PlaceholderText = inside ? UiText.Get("搜索此文件夹") : UiText.Get("搜索书架");
        AutomationProperties.SetName(LibrarySearch, inside ? UiText.Get("搜索此文件夹及子文件夹")
            : UiText.Get("搜索书架，支持名称、原名、标签、开发商及安装目录"));
    }

    private static List<ShelfFolder> FolderPath(ShelfFolder folder, IReadOnlyDictionary<Guid, ShelfFolder> folders)
    {
        var path = new List<ShelfFolder> { folder };
        while (folder.ParentId != Guid.Empty)
        {
            folder = folders[folder.ParentId];
            path.Add(folder);
        }
        path.Reverse();
        return path;
    }

    private static string FormatPath(List<ShelfFolder> path) => string.Join(" › ", path.Select(f => f.Name));

    private void OnEarlierFolders(object sender, RoutedEventArgs e)
    {
        if (AncestorCommand.Tag is not List<ShelfFolder> path) return;
        var menu = new MenuFlyout();
        foreach (var ancestor in path.Take(path.Count - 2))
        {
            var item = new MenuFlyoutItem { Text = ancestor.Name };
            item.Click += async (_, _) => await BrowseAsync(ancestor.Id);
            menu.Items.Add(item);
        }
        menu.ShowAt(AncestorCommand);
    }

    private void FitShelfHeading(double width)
    {
        var nested = ParentCrumb.Visibility == Visibility.Visible;
        var narrow = width < 641;
        ParentLabel.MaxWidth = Math.Clamp((width - (narrow ? 320 : 740)) / 2, 54, 128);
        LibrarySearch.Width = narrow ? Math.Clamp(width - 248, 108, 240)
            : nested ? Math.Clamp(width - 860, 144, 312)
            : width < 900 ? 188 : Math.Clamp(width - 680, 220, 332);
    }

    private async void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ShelfFolder folder }) await OpenFolderAsync(folder);
    }

    private Task OpenFolderAsync(ShelfFolder folder) => selectionMode && Active.SelectedItems.Count > 0
        ? shell.RunPageActionAsync(() => ShowFoldersAsync([.. SelectedIds()], folder))
        : BrowseAsync(folder.Id);

    private Task BrowseAsync(Guid target) => shell.RunPageActionAsync(() =>
    {
        SetSelectionMode(false);
        return ViewModel.BrowseFolderAsync(target);
    });

    internal Task ReturnHomeAsync() => BrowseAsync(Guid.Empty);
    internal Task UpOneLevelAsync() => BrowseAsync(ViewModel.CurrentFolder?.ParentId ?? Guid.Empty);

    private async void OnShelfHome(object sender, RoutedEventArgs e) => await ReturnHomeAsync();
    private async void OnParentFolder(object sender, RoutedEventArgs e) => await UpOneLevelAsync();
    private async void OnNewFolder(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(() => NameFolderAsync(null));

    private async void OnAddToFolder(object sender, RoutedEventArgs e)
    {
        if (ViewModel.CurrentFolder is { } folder)
            await shell.RunPageActionAsync(() => AddFromShelfAsync(folder));
    }

    private async void OnFolderSelection(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(OrganizeSelectionAsync);

    private Task OrganizeSelectionAsync() => ShowFoldersAsync([.. SelectedIds()]);

    private async void OnRenameCurrentFolder(object sender, RoutedEventArgs e)
    {
        if (ViewModel.CurrentFolder is { } folder) await shell.RunPageActionAsync(() => NameFolderAsync(folder));
    }

    private async void OnMoveCurrentFolder(object sender, RoutedEventArgs e)
    {
        if (ViewModel.CurrentFolder is { } folder) await shell.RunPageActionAsync(() => MoveFolderAsync(folder));
    }

    private async void OnDeleteCurrentFolder(object sender, RoutedEventArgs e)
    {
        if (ViewModel.CurrentFolder is { } folder) await shell.RunPageActionAsync(() => DeleteFolderAsync(folder));
    }

    private void OnFolderContext(UIElement sender, ContextRequestedEventArgs e)
    {
        if (sender is not Button { Tag: ShelfFolder folder } target) return;
        e.Handled = true;
        ShowFolderMenu(folder, target, e.TryGetPosition(target, out var point) ? point : null);
    }

    private void ShowFolderMenu(ShelfFolder folder, FrameworkElement target, Windows.Foundation.Point? position = null)
    {
        var menu = new MenuFlyout();
        var rename = new MenuFlyoutItem { Text = UiText.Get("重命名"), IsEnabled = ViewModel.CanEdit };
        var delete = new MenuFlyoutItem { Text = UiText.Get("删除文件夹"), IsEnabled = ViewModel.CanEdit };
        var move = new MenuFlyoutItem { Text = UiText.Get("移动文件夹"), IsEnabled = ViewModel.CanEdit };
        rename.Click += async (_, _) => await shell.RunPageActionAsync(() => NameFolderAsync(folder));
        move.Click += async (_, _) => await shell.RunPageActionAsync(() => MoveFolderAsync(folder));
        delete.Click += async (_, _) => await shell.RunPageActionAsync(() => DeleteFolderAsync(folder));
        menu.Items.Add(rename);
        menu.Items.Add(move);
        menu.Items.Add(delete);
        if (position is { } at) menu.ShowAt(target, at);
        else menu.ShowAt(target);
    }

    private sealed record Destination(Guid Id, string Path)
    {
        public override string ToString() => Path;
    }

    private static IEnumerable<Destination> Destinations(LibrarySnapshot shelf)
    {
        var index = shelf.Folders.ToDictionary(f => f.Id);
        return shelf.Folders.Select(f => new Destination(f.Id, FormatPath(FolderPath(f, index))))
            .OrderBy(d => d.Path, StringComparer.CurrentCultureIgnoreCase);
    }

    private async Task MoveFolderAsync(ShelfFolder folder)
    {
        if (!ViewModel.CanEdit || ViewModel.DisplayedShelf is not { } shelf) return;
        var excluded = ShelfFolder.Subtree(shelf.Folders.ToLookup(f => f.ParentId), folder.Id);
        excluded.Add(folder.ParentId);
        var targets = Destinations(shelf).Prepend(new(Guid.Empty, UiText.Get("书架首页")))
            .Where(d => !excluded.Contains(d.Id)).ToArray();
        var list = new ListView { ItemsSource = targets, MaxHeight = 320, SelectionMode = ListViewSelectionMode.Single };
        AutomationProperties.SetAutomationId(list, "FolderDestinations");
        AutomationProperties.SetName(list, UiText.Get("选择目标位置"));
        var dialog = this.Confirmation(UiText.Format($"移动“{folder.Name}”"), list, UiText.Get("移动"));
        dialog.IsPrimaryButtonEnabled = false;
        if (targets.Length == 0) dialog.Content = UiText.Get("没有其他可移入的文件夹。请先在书架中新建文件夹。");
        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItem is Destination;
        if (await dialog.ShowInShellAsync() == ContentDialogResult.Primary && list.SelectedItem is Destination target)
            await CommitFolderAsync(shelf, new ShelfFolderEdit.MoveFolder(folder.Id, target.Id));
    }

    private async Task DeleteFolderAsync(ShelfFolder folder)
    {
        if (ViewModel.DisplayedShelf is not { } shelf) return;
        var message = folder.GameIds.IsEmpty && !shelf.Folders.Any(f => f.ParentId == folder.Id)
            ? UiText.Get("将删除此空文件夹。")
            : UiText.Get("其中的作品和子文件夹将移到上一级。游戏文件和个人资料都会保留。");
        var dialog = this.Confirmation(UiText.Format($"删除文件夹“{folder.Name}”？"), message, UiText.Get("删除文件夹"));
        if (await dialog.ShowInShellAsync() == ContentDialogResult.Primary)
            await CommitFolderAsync(shelf, new ShelfFolderEdit.Delete(folder.Id));
    }

    private Task ShowFoldersAsync(ImmutableArray<string> ids, ShelfFolder? suggested = null) =>
        NameFolderAsync(null, ids, suggested);

    // The picker keeps the selected ID separate from the editable name, even for duplicate leaf names.
    private async Task NameFolderAsync(ShelfFolder? original, ImmutableArray<string> ids = default,
        ShelfFolder? suggested = null)
    {
        if (!ViewModel.CanEdit || ViewModel.DisplayedShelf is not { } shelf) return;
        bool moving = !ids.IsDefaultOrEmpty;
        if (moving && !await ValidBatchSizeAsync(ids.Length)) return;
        var parentId = original?.ParentId ?? CurrentId;
        var title = moving ? UiText.Get("移动到文件夹") :
            original == null ? UiText.Get("新建文件夹") : UiText.Get("重命名文件夹");
        var panel = new StackPanel { Spacing = 10 };
        var input = new TextBox
        {
            Header = moving ? UiText.Get("选择文件夹或输入新名称") : UiText.Get("文件夹名称"),
            MaxLength = moving ? 0 : LibraryText.LabelLength,
            Text = original?.Name ?? ""
        };
        AutomationProperties.SetAutomationId(input, "ShelfFolderName");
        panel.Children.Add(input);
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var primary = moving ? UiText.Get("移动") : original == null ? UiText.Get("新建") : UiText.Get("重命名");
        var dialog = this.Confirmation(title, panel, primary, defaultButton: ContentDialogButton.Primary);
        Destination? chosen = null;
        if (moving && !shelf.Folders.IsEmpty)
        {
            var targets = Destinations(shelf).ToArray();
            var list = new ListView
            {
                MaxHeight = 240,
                ItemsSource = targets,
                SelectionMode = ListViewSelectionMode.None,
                IsItemClickEnabled = true
            };
            AutomationProperties.SetAutomationId(list, "FolderDestinations");
            AutomationProperties.SetName(list, UiText.Get("书架文件夹"));
            void Choose(Destination target)
            {
                chosen = target;
                input.Text = target.Path;
                Validate();
            }
            list.ItemClick += (_, e) => Choose((Destination)e.ClickedItem);
            if (suggested != null) chosen = targets.FirstOrDefault(d => d.Id == suggested.Id);
            if (chosen != null) input.Text = chosen.Path;
            panel.Children.Add(list);
        }
        panel.Children.Add(hint);
        if (moving && shelf.Folders.SelectMany(f => f.GameIds).Intersect(ids).Any())
            dialog.SecondaryButtonText = UiText.Get("移回书架首页");
        Guid? existing = null;
        void Validate()
        {
            if (chosen?.Path != input.Text) chosen = null;
            var name = LibraryText.Trim(input.Text);
            existing = chosen?.Id ?? shelf.Folders.FirstOrDefault(f => f.ParentId == parentId &&
                f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Id;
            var duplicate = !moving && existing != null && existing != original?.Id;
            var validName = name.Length is > 0 and <= LibraryText.LabelLength && !name.Any(char.IsControl);
            dialog.IsPrimaryButtonEnabled = chosen != null || validName && !duplicate && name != original?.Name;
            hint.Text = duplicate ? UiText.Get("已有同名文件夹，请换一个名称。") :
                UiText.Get("仅整理书架，不移动磁盘上的游戏文件。");
            dialog.PrimaryButtonText = moving && existing == null && name.Length > 0 ? UiText.Get("新建并移动") : primary;
        }
        input.TextChanged += (_, _) => Validate();
        dialog.Opened += (_, _) => { input.Focus(FocusState.Programmatic); input.SelectAll(); };
        Validate();
        var result = await dialog.ShowInShellAsync();
        if (result == ContentDialogResult.None) return;
        ShelfFolderEdit edit = result == ContentDialogResult.Secondary ? new ShelfFolderEdit.Move(ids, Guid.Empty)
            : original != null ? new ShelfFolderEdit.Rename(original.Id, input.Text)
            : existing is { } target ? new ShelfFolderEdit.Move(ids, target)
            : new ShelfFolderEdit.Create(input.Text, moving ? ids : [], parentId);
        await CommitFolderAsync(shelf, edit);
    }

    private sealed record FolderChoice(string Id, string Name, string? From)
    {
        public override string ToString() => From == null ? Name : $"{Name}   ·   {From}";
    }

    private async Task AddFromShelfAsync(ShelfFolder destination)
    {
        if (!ViewModel.CanEdit || ViewModel.DisplayedShelf is not { } shelf) return;
        var paths = Destinations(shelf).ToDictionary(d => d.Id, d => d.Path);
        var locations = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var folder in shelf.Folders)
            foreach (var id in folder.GameIds) locations[id] = folder.Id;
        var choices = shelf.Entries.Where(e => locations.GetValueOrDefault(e.Id) != destination.Id)
            .Select(e => new FolderChoice(e.Id, e.Name, paths.GetValueOrDefault(locations.GetValueOrDefault(e.Id))))
            .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var search = new TextBox { PlaceholderText = UiText.Get("搜索作品名称") };
        var list = new ListView { SelectionMode = ListViewSelectionMode.Multiple, MaxHeight = 300, ItemsSource = choices };
        AutomationProperties.SetAutomationId(search, "FolderGameSearch");
        AutomationProperties.SetAutomationId(list, "FolderGameChoices");
        AutomationProperties.SetName(list, UiText.Get("选择要移动的作品"));
        var panel = new StackPanel { Spacing = 8 };
        var hint = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(hint);
        panel.Children.Add(search);
        panel.Children.Add(list);
        var dialog = this.Confirmation(UiText.Format($"移入“{destination.Name}”"), panel, UiText.Get("移动"));
        dialog.IsPrimaryButtonEnabled = false;
        var instruction = UiText.Get("所选作品将从原位置移入此文件夹。");
        hint.Text = instruction;
        var selected = new HashSet<string>(StringComparer.Ordinal);
        bool filtering = false;
        list.SelectionChanged += (_, e) =>
        {
            if (filtering) return;
            foreach (FolderChoice item in e.RemovedItems) selected.Remove(item.Id);
            foreach (FolderChoice item in e.AddedItems) selected.Add(item.Id);
            dialog.IsPrimaryButtonEnabled = BulkPersonalPatch.SupportsCount(selected.Count);
            hint.Text = selected.Count > BulkPersonalPatch.MaxEntries
                ? UiText.Format($"一次最多移动 {BulkPersonalPatch.MaxEntries} 部作品。") : instruction;
            dialog.PrimaryButtonText = selected.Count == 0 ? UiText.Get("移动") : UiText.Format($"移动 ({selected.Count})");
        };
        search.TextChanged += (_, _) =>
        {
            filtering = true;
            var matches = choices.Where(c => c.Name.Contains(search.Text.Trim(), StringComparison.CurrentCultureIgnoreCase)).ToArray();
            list.ItemsSource = matches;
            if (selected.Count <= BulkPersonalPatch.MaxEntries)
                hint.Text = matches.Length == 0 ? UiText.Get("没有符合条件的作品。") : instruction;
            foreach (var item in matches)
                if (selected.Contains(item.Id)) list.SelectedItems.Add(item);
            filtering = false;
        };
        if (await dialog.ShowInShellAsync() == ContentDialogResult.Primary)
            await CommitFolderAsync(shelf, new ShelfFolderEdit.Move([.. selected], destination.Id));
    }

    private async Task CommitFolderAsync(LibrarySnapshot shelf, ShelfFolderEdit edit)
    {
        if (!ViewModel.CanEdit || !await shell.ResolveUnsavedAsync()) return;
        var saved = await ViewModel.EditFoldersAsync(shelf, edit);
        if (!saved.IsCommitted) return;
        SetSelectionMode(false);
        if (edit is ShelfFolderEdit.Create && ViewModel.VisibleFolders.IsEmpty)
            await ViewModel.BrowseFolderAsync(CurrentId);
    }

    // A drag carries no file paths or game metadata. Accept only the live selection from this page.
    private const string ShelfDragFormat = "TheOrder.ShelfSelection";
    private (LibrarySnapshot Shelf, ImmutableArray<string> Ids, ShelfFolder? Folder)? shelfDrag;

    private void StartShelfDrag(object sender, DragItemsStartingEventArgs e)
    {
        shelfDrag = null;
        var ids = e.Items.OfType<ShelfItem>().Select(row => row.Id).ToImmutableArray();
        var folder = e.Items.Count == 1 ? (e.Items[0] as ShelfFolderCard)?.Folder : null;
        if (!ViewModel.CanEdit || ViewModel.DisplayedShelf is not { } shelf || shelf.Folders.IsEmpty ||
            folder == null && (ids.Length != e.Items.Count || !BulkPersonalPatch.SupportsCount(ids.Length)))
        {
            e.Cancel = true;
            return;
        }
        shelfDrag = (shelf, ids, folder);
        e.Data.RequestedOperation = DataPackageOperation.Move;
        e.Data.SetData(ShelfDragFormat, "move");
    }

    private void OnFolderDragOver(object sender, DragEventArgs e)
    {
        if (shelfDrag is not { } drag || !e.DataView.Contains(ShelfDragFormat) ||
            drag.Folder != null && (sender as Button)?.Tag is ShelfFolder target && target.Id == drag.Folder.Id) return;
        e.AcceptedOperation = DataPackageOperation.Move;
        e.Handled = true;
    }

    private async void OnFolderDrop(object sender, DragEventArgs e)
    {
        if (shelfDrag is not { } drag || !e.DataView.Contains(ShelfDragFormat)) return;
        var target = (sender as Button)?.Tag is ShelfFolder folder ? folder.Id : Guid.Empty;
        if (drag.Folder?.Id == target) return;
        shelfDrag = null;
        e.AcceptedOperation = DataPackageOperation.Move;
        e.Handled = true;
        ShelfFolderEdit edit = drag.Folder is { } source ? new ShelfFolderEdit.MoveFolder(source.Id, target)
            : new ShelfFolderEdit.Move(drag.Ids, target);
        await shell.RunPageActionAsync(() => CommitFolderAsync(drag.Shelf, edit));
    }
}
