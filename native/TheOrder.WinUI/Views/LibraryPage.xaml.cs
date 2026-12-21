using System.ComponentModel;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TheOrder.Presentation;
using Windows.System;

namespace TheOrder.WinUI.Views;

// Revision 2 Library. Normal browsing: SelectionMode None + item click opens Details. Selection mode
// (选择, Ctrl/Shift+click, Ctrl+A) switches to Multiple. Context menu / Ctrl+Enter launch through the
// window's QuickLaunch, which keeps the existing readiness rules.
public sealed partial class LibraryPage : Page, IImageHost
{
    public WorkspaceViewModel ViewModel { get; }
    public IImagePipeline Images { get; }
    private bool synchronizing = true, selectionMode, keyboardOpen, restorePending;
    private string? scrollKey, lastOpenedId;
    private long returnRestorationVersion;
    private LibraryQuery? displayedQuery;

    private ListViewBase Active => ViewModel.Layout == "grid" ? GameGrid : GameList;

    private readonly MainWindow shell;

    internal LibraryPage(MainWindow shell, bool diagnostics, IImagePipeline images,
        bool minimalPerformanceDiagnostics = false)
    {
        this.shell = shell;
        ViewModel = shell.ViewModel;
        Images = images;
        this.diagnostics = diagnostics;
        this.minimalPerformanceDiagnostics = minimalPerformanceDiagnostics;
        InitializeComponent();
        if (minimalPerformanceDiagnostics)
            DiagnosticsText.Text = "Performance viewport diagnostics streamed externally";
        SortButton.OptionsSource = LibraryIndex.SortOptions;
        ViewChoice.OptionsSource = LibraryIndex.ViewOptions;
        MinimumChoice.OptionsSource = new LibraryChoice[]
        {
            new("", "全部评分"), new("0", "已评分"), new("6", "评分 ≥ 6"), new("8", "评分 ≥ 8")
        };
        ContinueCover.Pipeline = Images;
        ContinueCover.RetainImageOnUnload = true;
        BuildStatusBar();
        foreach (var list in new ListViewBase[] { GameGrid, GameList })
        {
            list.DragItemsStarting += StartShelfDrag;
            list.DragItemsCompleted += (_, _) => shelfDrag = null;
            list.AddHandler(PointerPressedEvent, new PointerEventHandler(OnListPointerPressed), true);
            if (diagnostics) list.ContainerContentChanging += OnContainerChanging;
        }
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        Synchronize();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ViewModel.PropertyChanged += OnState;
        Synchronize();
        displayedQuery = ViewModel.Query;
        if (diagnostics)
        {
            DiagnosticsText.Visibility = Visibility.Visible;
            LayoutUpdated += OnLayout;
        }
        if (restorePending) _ = RestoreReturnAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.PropertyChanged -= OnState;
        LayoutUpdated -= OnLayout;
        InteractionMotion.StopPage(BooksViewport);
    }

    private void OnState(object? sender, PropertyChangedEventArgs e)
    {
        // Normal browsing (SelectionMode None) holds no selection; SelectedItems may only be touched in selection mode.
        if (e.PropertyName == nameof(WorkspaceViewModel.SelectionVersion) && selectionMode)
        {
            selectionAnchor = -1;
            GameGrid.SelectedItems.Clear();
            GameList.SelectedItems.Clear();
        }
        if (e.PropertyName == nameof(WorkspaceViewModel.ContinuePlaying)) UpdateContinue();
        if (e.PropertyName == nameof(WorkspaceViewModel.Query))
        {
            SynchronizeQuery();
            UpdateContinue();
        }
        if (e.PropertyName is nameof(WorkspaceViewModel.Rows) or nameof(WorkspaceViewModel.Layout))
        {
            bool switchLayout = e.PropertyName == nameof(WorkspaceViewModel.Layout)
                && Active.Visibility != Visibility.Visible;
            SynchronizeItems();
            if (e.PropertyName == nameof(WorkspaceViewModel.Rows) && displayedQuery != ViewModel.Query)
            {
                displayedQuery = ViewModel.Query;
                if (Active.Items.Count > 0) InteractionMotion.RevealContent(Active, .72f);
            }
            UpdateContinue();
            UpdateSelectionChrome();
            if (switchLayout) InteractionMotion.EnterPage(BooksViewport, PageMotion.Reflow);
        }
        if (e.PropertyName is nameof(WorkspaceViewModel.IsEmpty) or nameof(WorkspaceViewModel.EmptyText) or
            nameof(WorkspaceViewModel.Rows) or nameof(WorkspaceViewModel.SavedFilters))
            UpdateEmptyActions();
        if (e.PropertyName == nameof(WorkspaceViewModel.CanEdit)) UpdateSelectionChrome();
        if (e.PropertyName == nameof(WorkspaceViewModel.StatusCounts)) UpdateStatusBar();
        if (e.PropertyName is nameof(WorkspaceViewModel.SavedFilters) or nameof(WorkspaceViewModel.CanManageFilters))
            RefreshSavedFilterButton();
    }

    public int SearchLength => LibrarySearch.Text.Length;
    public string SearchFocus => LibrarySearch.FocusState.ToString();

    public void OpenSearch() => LibrarySearch.Focus(FocusState.Keyboard);

    private async void OnSearchChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (synchronizing || args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        restorePending = false;
        returnRestorationVersion++;
        await ApplyQuery(ViewModel.Query with { Text = sender.Text });
    }

    private void OnSearchSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args) => FocusResults();

    private static readonly string[] StatusOrder = ["all", "playing", "wish", "completed", "paused",
        "dropped", "planned"];
    private readonly Dictionary<string, SelectorBarItem> statusItems = new(StringComparer.Ordinal);
    private bool statusSynchronizing;

    private void BuildStatusBar()
    {
        foreach (var status in StatusOrder)
        {
            // The full accessible name stays on the tab. Its smaller trailing figure is supplementary.
            var item = new SelectorBarItem
            {
                Tag = status,
                Child = new TextBlock { Style = (Style)Resources["StatusCaption"] },
                FontSize = 12,
                Padding = new Thickness(6, 10, 12, 7)
            };
            AutomationProperties.SetAutomationId(item, "LibraryStatus:" + status);
            statusItems.Add(status, item);
            StatusBar.Items.Add(item);
        }
        UpdateStatusBar();
    }

    private void UpdateStatusBar()
    {
        if (statusItems.Count == 0) return;
        statusSynchronizing = true;
        try
        {
            FolderTab.Visibility = VisibilityFor.When(ViewModel.HasSubfolders);
            var counts = ViewModel.StatusCounts;
            var current = ViewModel.Query.Status;
            foreach (var (status, item) in statusItems)
            {
                var count = status == "all" ? counts.Values.Sum() : counts.GetValueOrDefault(status);
                var label = status == "all" ? UiText.Get("全部") : StatusNames.Display(status);
                var figure = counts.IsEmpty ? "" : count.ToString();
                var caption = (TextBlock)item.Child;
                if (caption.Text != label || item.Text != figure)
                {
                    caption.Text = label;
                    // SelectorBar omits the native text slot, including its inset, when the count is absent.
                    caption.Margin = new Thickness(10, 9, counts.IsEmpty ? 10 : 0, 6);
                    item.Text = figure;
                    AutomationProperties.SetName(item,
                        counts.IsEmpty ? label : UiText.Format($"{label}，{count} 部"));
                }
                item.Visibility = VisibilityFor.When(status == "all" || count > 0 || status == current ||
                    counts.IsEmpty);
            }
            var selected = statusItems.GetValueOrDefault(current) ?? statusItems["all"];
            if (current == "all" && !ViewModel.VisibleFolders.IsEmpty) selected = FolderTab;
            if (!ReferenceEquals(StatusBar.SelectedItem, selected)) StatusBar.SelectedItem = selected;
        }
        finally
        {
            statusSynchronizing = false;
        }
    }

    private async void OnStatusBarChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (statusSynchronizing || synchronizing) return;
        if (sender.SelectedItem == FolderTab)
            await BrowseAsync(CurrentId);
        else if (sender.SelectedItem is { Tag: string status })
        {
            if (status == "all" && ViewModel.HasSubfolders)
                await shell.RunPageActionAsync(ViewModel.BrowseGamesAsync);
            else
                await ApplyQuery(ViewModel.Query with { Status = status });
        }
    }

    // ---- Query chrome ----------------------------------------------------------------------------------
    private static void Select(SelectedFirstComboBox box, string value) =>
        box.OptionIndex = LibraryChoice.IndexOf((IReadOnlyList<LibraryChoice>)box.OptionsSource!, value);

    private void Synchronize()
    {
        SynchronizeQuery();
        SynchronizeItems();
        UpdateStatusBar();
        UpdateContinue();
        UpdateSelectionChrome();
        UpdateEmptyActions();
    }

    private void SynchronizeQuery()
    {
        synchronizing = true;
        var q = ViewModel.Query;
        if (LibrarySearch.Text != q.Text) LibrarySearch.Text = q.Text;
        if (CategoryFilter.Text != q.Category) CategoryFilter.Text = q.Category;
        if (TagFilter.Text != q.Tag) TagFilter.Text = q.Tag;
        FavoriteFilter.IsChecked = q.Favorites;
        Select(ViewChoice, q.View);
        Select(MinimumChoice, q.MinRating);
        // Saved filters accept any valid score, including values outside the menu presets.
        if (MinimumChoice.OptionIndex < 0) MinimumChoice.PlaceholderText = "≥ " + q.MinRating;
        Select(SortButton, q.Sort);
        synchronizing = false;
        RefreshSavedFilterButton();
        UpdateBrowsingChrome();
    }

    private IReadOnlyList<ShelfItem> Rows => diagnostics ? PerformanceReplaySource() : ViewModel.Rows;

    private void SynchronizeItems()
    {
        synchronizing = true;
        var grid = ViewModel.Layout == "grid";
        GridModeButton.IsChecked = grid;
        ListModeButton.IsChecked = !grid;
        if (diagnostics) MeasureLayoutChange();
        GameGrid.Visibility = VisibilityFor.When(grid);
        GameList.Visibility = VisibilityFor.When(!grid);
        UpdateFolderChrome();
        ListHeader.Visibility = VisibilityFor.When(!grid && (ViewModel.VisibleFolders.IsEmpty || Rows.Count != 0));
        var source = ShelfItems();
        var active = Active;
        if (grid) GameList.ItemsSource = null;
        else GameGrid.ItemsSource = null;
        if (!ReferenceEquals(active.ItemsSource, source))
        {
            // A playtime sample can change the sort order under the same query.
            // Restore synchronously so a later wheel event always wins.
            var scroll = active.ItemsSource is not null && displayedQuery == ViewModel.Query && !restorePending
                ? VisualTree.Find<ScrollViewer>(active) : null;
            var offset = scroll?.VerticalOffset ?? 0;
            // Queries and explicit reloads clear selection first. For a live projection
            // preserve IDs, not indices: the last-played sort may have moved a game.
            var selected = selectionMode && active.SelectedItems.Count != 0
                ? SelectedIds().ToHashSet(StringComparer.Ordinal)
                : null;
            var anchor = selected is not null && selectionAnchor >= 0 && selectionAnchor < active.Items.Count
                ? (active.Items[selectionAnchor] as ShelfItem)?.Id : null;
            active.ItemsSource = source;
            selectionAnchor = -1;
            if (selected is not null) RestoreSelection(active, source, selected, anchor);
            if (scroll is not null && offset > 0 && source.Count > 0)
            {
                active.UpdateLayout();
                scroll.ChangeView(null, Math.Min(offset, scroll.ScrollableHeight), null, true);
            }
        }
        synchronizing = false;
    }

    private IEnumerable<string> SelectedIds() => Active.SelectedItems.OfType<ShelfItem>().Select(item => item.Id);

    private void RestoreSelection(ListViewBase list, IReadOnlyList<object> rows, HashSet<string> selected,
        string? anchor)
    {
        // WinUI scans its selection on each SelectedItems.Add. Submit each run once.
        int first = -1;
        for (int i = 0; i <= rows.Count; i++)
        {
            if (i < rows.Count && rows[i] is ShelfItem row && selected.Contains(row.Id))
            {
                if (row.Id == anchor) selectionAnchor = i;
                if (first < 0) first = i;
            }
            else if (first >= 0)
            {
                list.SelectRange(new(first, (uint)(i - first)));
                first = -1;
            }
        }
    }

    private void UpdateBrowsingChrome()
    {
        var query = ViewModel.Query;
        var chips = FilterChips.Children;
        int count = 0;
        if (query.View != "all")
            Show(ViewChoice.SelectedOption?.ToString() ?? query.View, q => q with { View = "all" });
        if (query.Favorites) Show(UiText.Get("只看收藏"), q => q with { Favorites = false });
        if (!string.IsNullOrWhiteSpace(query.Category))
            Show(UiText.Get("分类：") + query.Category, q => q with { Category = "" });
        if (!string.IsNullOrWhiteSpace(query.Tag))
            Show(UiText.Get("标签：") + query.Tag, q => q with { Tag = "" });
        if (!string.IsNullOrWhiteSpace(query.MinRating))
            Show(MinimumChoice.SelectedOption?.ToString() ?? MinimumChoice.PlaceholderText,
                q => q with { MinRating = "" });
        while (chips.Count > count) chips.RemoveAt(count);
        ActiveFilterRegion.Visibility = FilterBadge.Visibility = VisibilityFor.When(count > 0);
        FilterBadge.Value = count;
        AutomationProperties.SetName(FilterButton, count == 0
            ? UiText.Get("展开作品筛选")
            : UiText.Format($"展开作品筛选，当前 {count} 项条件"));

        void Show(string label, Func<LibraryQuery, LibraryQuery> remove)
        {
            int i = count++;
            string name = UiText.Get("移除条件：") + label;
            if (i < chips.Count)
            {
                if (chips[i] is Button old && Equals(old.Tag, remove) && AutomationProperties.GetName(old) == name)
                    return;
                chips.RemoveAt(i);
            }
            var chip = new Button
            {
                Padding = new Thickness(10, 3, 8, 4),
                MinHeight = 28
            };
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            content.Children.Add(new TextBlock
            {
                Text = label,
                Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["CaptionTextBlockStyle"],
                VerticalAlignment = VerticalAlignment.Center
            });
            content.Children.Add(new FontIcon
            {
                Glyph = "",
                FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center
            });
            chip.Content = content;
            AutomationProperties.SetName(chip, name);
            chip.Tag = remove;
            chip.Click += OnRemoveFilter;
            chips.Insert(i, chip);
        }
    }

    private async void OnRemoveFilter(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: Func<LibraryQuery, LibraryQuery> remove })
            await ApplyQuery(remove(ViewModel.Query));
    }

    private void UpdateEmptyActions()
    {
        var inside = ViewModel.FolderName != null;
        var emptyFolder = inside && ViewModel.IsEmpty && ViewModel.TotalCount == 0;
        var firstImport = !inside && ViewModel.IsEmpty && ViewModel.TotalCount == 0;
        var canAdd = inside && ViewModel.DisplayedShelf is { } shelf && shelf.Entries.Length > ViewModel.TotalCount;
        FolderHint.Visibility = VisibilityFor.When(emptyFolder && canAdd);
        EmptyAdd.Visibility = VisibilityFor.When(emptyFolder && canAdd);
        AddToCurrent.Visibility = VisibilityFor.When(canAdd && !emptyFolder);
        var compact = LibraryCanvas.ActualWidth < 900;
        // Keep the way back to empty folders and saved filters even when there are no games.
        var showTools = !firstImport || ViewModel.HasSubfolders || ViewModel.SavedFilters.Count > 0 || selectionMode ||
            ViewModel.Query != new LibraryQuery(Sort: ViewModel.Query.Sort);
        StatusRow.Visibility = VisibilityFor.When(showTools);
        CountText.Visibility = VisibilityFor.When(!firstImport && !selectionMode);
        SelectButton.Visibility = VisibilityFor.When(!compact);
        MoreSelect.Visibility = VisibilityFor.When(compact && showTools);
        ImportButton.Visibility = VisibilityFor.When(!compact && !firstImport && !inside);
        MoreImport.Visibility = VisibilityFor.When(compact && !firstImport && !inside);
        EmptyImport.Visibility = ImportHint.Visibility = VisibilityFor.When(firstImport);
        EmptyClear.Visibility = VisibilityFor.When(ViewModel.IsEmpty && ViewModel.TotalCount > 0);
    }

    // A control edits its own condition only. Other controls may not represent every saved value.
    private async Task ApplyQuery(LibraryQuery query)
    {
        if (synchronizing || query == ViewModel.Query) return;
        await shell.RunPageActionAsync(() => ViewModel.SetQueryAsync(query));
    }

    private Task ApplyLabel(AutoSuggestBox box) => ApplyQuery(box == CategoryFilter
        ? ViewModel.Query with { Category = box.Text } : ViewModel.Query with { Tag = box.Text });

    private IReadOnlyList<string> LabelValues(AutoSuggestBox box) => ReferenceEquals(box, CategoryFilter)
        ? ViewModel.Categories
        : ViewModel.Tags;

    private void UpdateLabelSuggestions(AutoSuggestBox box)
    {
        var text = box.Text.Trim();
        box.ItemsSource = LabelValues(box).Where(value => text.Length == 0 ||
            value.Contains(text, StringComparison.CurrentCultureIgnoreCase)).Take(40).ToArray();
    }

    private void OnLabelFilterFocus(object sender, RoutedEventArgs e)
    {
        if (sender is AutoSuggestBox box)
        {
            UpdateLabelSuggestions(box);
            box.IsSuggestionListOpen = LabelValues(box).Count > 0;
        }
    }

    private async void OnLabelFilterChanged(AutoSuggestBox box, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (synchronizing || args.Reason == AutoSuggestionBoxTextChangeReason.ProgrammaticChange)
            return;
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) UpdateLabelSuggestions(box);
        await ApplyLabel(box);
    }

    private async void OnLabelFilterSubmitted(AutoSuggestBox box, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (args.ChosenSuggestion is string value) box.Text = value;
        await ApplyLabel(box);
        FilterFlyout.Hide();
        FocusResults();
    }

    private async void OnFavoriteFilter(object sender, RoutedEventArgs e) =>
        await ApplyQuery(ViewModel.Query with { Favorites = FavoriteFilter.IsChecked == true });

    private async void OnChoice(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not SelectedFirstComboBox { SelectedOption: LibraryChoice option } box)
            return;
        var query = ViewModel.Query;
        await ApplyQuery(box == SortButton ? query with { Sort = option.Key }
            : box == ViewChoice ? query with { View = option.Key } : query with { MinRating = option.Key });
    }

    private async void OnHeaderSort(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string sort })
            await ApplyQuery(ViewModel.Query with { Sort = sort });
    }

    private async void OnLayoutClick(object sender, RoutedEventArgs e)
    {
        var button = (ToggleButton)sender;
        button.IsChecked = true;
        var layout = button == GridModeButton ? "grid" : "list";
        if (layout != ViewModel.Layout) await ViewModel.ChangeAppearanceAsync(ViewModel.Theme, layout);
    }

    private async void OnReload(object sender, RoutedEventArgs e)
    {
        if (await shell.ResolveUnsavedAsync()) await ViewModel.ReloadAsync();
    }

    private async void OnSources(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(shell.Folders.OpenSourcesAsync);

    private async void OnStatistics(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(() => shell.Navigate(WorkspacePage.Statistics));

    private async void OnImport(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(() => shell.Navigate(WorkspacePage.Import));

    private async void OnClear(object sender, RoutedEventArgs e)
    {
        SavedChoice.SelectedOption = null;
        await ViewModel.SetQueryAsync(new(Sort: ViewModel.Query.Sort));
    }

    private void RefreshSavedFilterButton()
    {
        if (DeleteSavedFilterButton is { } button)
            button.IsEnabled = ViewModel.CanManageFilters && SavedChoice.SelectedOption is SavedFilter;
    }

    private async void OnSavedFilter(object sender, SelectionChangedEventArgs e)
    {
        RefreshSavedFilterButton();
        if (SavedChoice.SelectedOption is SavedFilter saved)
            await ViewModel.SetQueryAsync(saved.Query);
    }

    private async void OnDeleteSavedFilter(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.CanManageFilters || SavedChoice.SelectedOption is not SavedFilter saved)
            return;
        await shell.RunPageActionAsync(() => ViewModel.RemoveFilterAsync(saved.Id));
        RefreshSavedFilterButton();
    }

    private void OnFinishFilter(object sender, RoutedEventArgs e) => FilterFlyout.Hide();

    private async void OnSaveFilter(object sender, RoutedEventArgs e)
    {
        FilterFlyout.Hide();
        var name = new TextBox
        {
            Header = UiText.Get("名称"),
            PlaceholderText = UiText.Get("例如：周末想玩的作品"),
            MaxLength = 80
        };
        var dialog = this.Confirmation(UiText.Get("保存当前筛选"), name, UiText.Get("保存"), UiText.Get("取消"),
            ContentDialogButton.Primary);
        if (await dialog.ShowInShellAsync() == ContentDialogResult.Primary)
            await ViewModel.SaveFilterAsync(name.Text);
    }

    private void OnFilterOpening(object? sender, object e) => ConstrainFilterHeight();

    private void ConstrainFilterHeight()
    {
        if (XamlRoot?.Content is not UIElement root) return;
        var anchor = FilterButton.TransformToVisual(root).TransformPoint(new Windows.Foundation.Point());
        var below = XamlRoot.Size.Height - anchor.Y - FilterButton.ActualHeight - 36;
        var above = anchor.Y - 36;
        var useAbove = below < 180 && above > below;
        FilterFlyout.Placement = useAbove
            ? FlyoutPlacementMode.TopEdgeAlignedRight
            : FlyoutPlacementMode.BottomEdgeAlignedRight;
        // A finite constraint is required: MaxHeight alone leaves the star row
        // measured as content in a popup and can push the fixed footer offscreen.
        FilterPanel.Height = FilterPanel.MaxHeight = Math.Clamp(useAbove ? above : below, 128, 398);
    }

    // ---- Responsive layout -------------------------------------------------------------------------------
    internal void ShowPendingReviews(int count)
    {
        PendingReviewButton.Content = UiText.Format($"待核对 {count}");
        PendingReviewButton.Visibility = VisibilityFor.When(count > 0);
    }

    private async void OnPendingReview(object sender, RoutedEventArgs e) =>
        await shell.RunPageActionAsync(shell.OpenPendingReviewAsync);

    private void OnLibrarySizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width;
        var compact = width < 900;
        var narrow = width < 641;
        var gutter = narrow ? 16 : 32;
        HeaderRow.Padding = new Thickness(gutter, 0, gutter, 12);
        HeaderRow.RowSpacing = narrow ? 8 : 0;
        Grid.SetColumnSpan(HeaderIdentity, narrow ? 2 : 1);
        HeaderCommands.StackTrailing(narrow, spanBoth: true);
        HeaderCommands.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        ActiveFilterRegion.Padding = new Thickness(gutter, 0, gutter, 8);
        FilterLabel.Visibility = SelectLabel.Visibility = AddToCurrentLabel.Visibility = FolderLabel.Visibility = VisibilityFor.When(!compact);
        StatusRow.Padding = new Thickness(gutter - 10, 0, gutter, 14);
        ArrangeCommands(width);
        SortButton.Width = narrow ? 114 : 128;
        UpdateEmptyActions();
        SelectionHint.Visibility = VisibilityFor.When(!compact);
        GameGrid.Padding = new Thickness(gutter - 8, 0, gutter - 8, 24);
        GameList.Padding = new Thickness(gutter, 0, gutter, 24);
        ListSpotlight.Margin = ListHeader.Margin = new Thickness(gutter, 0, gutter, 0);
        FitShelfHeading(width);
        ArrangeContinue(width);
        if (FilterFlyout.IsOpen) ConstrainFilterHeight();
    }

    private void ArrangeCommands(double width)
    {
        var stack = width < (selectionMode ? 1000 : 820);
        StatusRow.RowSpacing = stack ? 6 : 0;
        Grid.SetColumnSpan(StatusViewport, stack ? 2 : 1);
        ViewCommands.StackTrailing(stack, spanBoth: true);
        SelectionContext.StackTrailing(stack, spanBoth: true);
    }

    private ItemsWrapGrid? wrapGrid;
    private bool metricsQueued;

    private void OnWrapGridLoaded(object sender, RoutedEventArgs e)
    {
        wrapGrid = sender as ItemsWrapGrid;
        QueueGridMetrics();
    }

    private void OnGridSizeChanged(object sender, SizeChangedEventArgs e) => QueueGridMetrics();

    // Item size is applied after the current layout pass, once per burst of size changes.
    private void QueueGridMetrics()
    {
        if (metricsQueued) return;
        metricsQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            metricsQueued = false;
            ApplyGridMetrics();
        });
    }

    // Adaptive columns: n = floor((W + 12) / (156 + 12)) (128 below 641); items stretch to fill the row.
    private void ApplyGridMetrics()
    {
        var panel = GameGrid.ItemsPanelRoot as ItemsWrapGrid ?? wrapGrid;
        if (panel is null || GameGrid.ActualWidth <= 0) return;
        var width = GameGrid.ActualWidth - GameGrid.Padding.Left - GameGrid.Padding.Right;
        var minimum = ActualWidth < 641 ? 128 : 156;
        var columns = Math.Max(1, (int)Math.Floor((width + 12) / (minimum + 12)));
        var itemWidth = width / columns;
        var itemHeight = Math.Round((itemWidth - 16) * 4 / 3 + 67);
        // Initial values are NaN, so compare with "not within" rather than "greater than".
        if (!(Math.Abs(panel.ItemWidth - itemWidth) < .01)) panel.ItemWidth = itemWidth;
        if (!(Math.Abs(panel.ItemHeight - itemHeight) <= .5)) panel.ItemHeight = itemHeight;
    }

    // ---- Interaction model ---------------------------------------------------------------------------------
    private async void OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ShelfFolderCard folder)
        {
            pressModifiers = VirtualKeyModifiers.None;
            await OpenFolderAsync(folder.Folder);
            return;
        }
        if (e.ClickedItem is not ShelfItem item) return;
        var modifiers = keyboardOpen
            ? (Keyboard.IsDown(VirtualKey.Control) || Keyboard.IsDown(VirtualKey.Shift))
            : pressModifiers != VirtualKeyModifiers.None;
        pressModifiers = VirtualKeyModifiers.None;
        if (modifiers)
        {
            // Ctrl/Shift+click enters selection mode with this item; applied after the click completes so the
            // switch to Multiple cannot toggle the same item straight back off.
            var list = (ListViewBase)sender;
            var source = list.ItemsSource;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!ReferenceEquals(list, Active) || !ReferenceEquals(source, list.ItemsSource)) return;
                SetSelectionMode(true);
                if (!list.SelectedItems.Contains(item)) list.SelectedItems.Add(item);
                (list.ContainerFromItem(item) as Control)?.Focus(FocusState.Pointer);
            });
            return;
        }
        await shell.RunPageActionAsync(() => OpenItem(item.Game));
    }

    // The pointer event carries the modifiers of this very click; the thread key state can lag behind it.
    private VirtualKeyModifiers pressModifiers;
    private int selectionAnchor = -1;

    private void OnListPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        keyboardOpen = false;
        pressModifiers = e.KeyModifiers & (VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift);
        // Shift+click in selection mode selects the range from the anchor (the last item toggled without Shift).
        if (!selectionMode || pressModifiers != VirtualKeyModifiers.Shift || sender is not ListViewBase list ||
            selectionAnchor < 0)
            return;
        var node = e.OriginalSource as DependencyObject;
        while (node is not null and not SelectorItem) node = VisualTreeHelper.GetParent(node);
        if (node is not SelectorItem container || list.ItemFromContainer(container) is not ShelfItem)
            return;
        var index = list.IndexFromContainer(container);
        if (index < 0) return;
        var anchor = selectionAnchor;
        var source = list.ItemsSource;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!selectionMode || !ReferenceEquals(list, Active) || !ReferenceEquals(source, list.ItemsSource) ||
                anchor >= list.Items.Count || index >= list.Items.Count)
                return;
            var first = Math.Min(anchor, index);
            list.SelectRange(new Microsoft.UI.Xaml.Data.ItemIndexRange(first,
                (uint)(Math.Max(anchor, index) - first + 1)));
        });
    }

    private async Task OpenItem(GameSummary item)
    {
        // Capture the anchor before leaving; query, sort and view already live in WorkspaceViewModel.
        scrollKey = ListViewPersistenceHelper.GetRelativeScrollPosition(Active, value =>
            value is ShelfFolderCard folder ? "f:" + folder.Folder.Id : "g:" + ((ShelfItem)value).Id);
        lastOpenedId = item.Id;
        restorePending = true;
        await shell.Navigate(WorkspacePage.Details, item.Id);
    }

    private object? FindScrollAnchor(string token)
    {
        var key = token[2..];
        return token.StartsWith("f:", StringComparison.Ordinal)
            ? mixedItems?.OfType<ShelfFolderCard>().FirstOrDefault(card => card.Folder.Id.ToString() == key)
            : Rows.FirstOrDefault(row => row.Id == key);
    }

    private async Task RestoreReturnAsync()
    {
        restorePending = false;
        var version = returnRestorationVersion;
        var key = scrollKey;
        var id = lastOpenedId;
        var keyboard = keyboardOpen;
        try
        {
            // Wait one layout pass so the re-bound list has realized its panel.
            await Task.Yield();
            if (version != returnRestorationVersion || !IsLoaded) return;
            var target = id is null ? null : Rows.FirstOrDefault(i => i.Id == id);
            if (key is not null && Active.ItemsPanelRoot is not null)
                await ListViewPersistenceHelper.SetRelativeScrollPositionAsync(Active, key,
                    value => AsyncInfo.Run(_ => Task.FromResult(FindScrollAnchor(value)!)));
            if (version != returnRestorationVersion || !IsLoaded || target is null) return;
            if (Active.ContainerFromItem(target) is not Control container)
            {
                Active.ScrollIntoView(target);
                await Task.Yield();
                container = (Active.ContainerFromItem(target) as Control)!;
            }
            if (version == returnRestorationVersion && IsLoaded)
                container?.Focus(keyboard ? FocusState.Keyboard : FocusState.Programmatic);
        }
        catch (Exception) { /* Restoration is best effort; the query state itself is never lost. */ }
    }

    private async void OnItemsPreviewKey(object sender, KeyRoutedEventArgs e)
    {
        var control = Keyboard.IsDown(VirtualKey.Control);
        var contextKey = e.Key == VirtualKey.Application || e.Key == VirtualKey.F10 && Keyboard.IsDown(VirtualKey.Shift);
        if ((contextKey || e.Key is VirtualKey.Enter or VirtualKey.Space) && FocusedEntry() is ShelfFolderCard folder)
        {
            if (e.Key is VirtualKey.Enter or VirtualKey.Space)
            {
                e.Handled = true;
                await OpenFolderAsync(folder.Folder);
                return;
            }
            if (contextKey && Active.ContainerFromItem(folder) is FrameworkElement target)
            {
                e.Handled = true;
                ShowFolderMenu(folder.Folder, target);
                return;
            }
        }
        if (e.Key == VirtualKey.Enter && control)
        {
            e.Handled = true;
            if (FocusedItem()?.Game is { } item) await shell.Games.QuickLaunchAsync(item.Id, item.Name);
            return;
        }
        if (e.Key == VirtualKey.A && control)
        {
            e.Handled = true;
            SetSelectionMode(true);
            SelectAll();
            return;
        }
        if (e.Key is VirtualKey.Enter or VirtualKey.Space)
        {
            keyboardOpen = true;
            if (selectionMode && e.Key == VirtualKey.Enter) e.Handled = true;
        }
        if (contextKey)
        {
            keyboardOpen = true;
            if (FocusedItem() is { } item && Active.ContainerFromItem(item) is FrameworkElement target)
            {
                e.Handled = true;
                ShowCardMenu(item, target);
            }
        }
    }

    private void OnPageKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && selectionMode)
        {
            e.Handled = true;
            SetSelectionMode(false);
            FocusResults();
        }
    }

    private ShelfItem? FocusedItem() => FocusedEntry() as ShelfItem;

    private object? FocusedEntry() => XamlRoot is null ? null
        : FocusManager.GetFocusedElement(XamlRoot) is SelectorItem container
            ? Active.ItemFromContainer(container)
            : null;

    private void SetSelectionMode(bool value)
    {
        if (selectionMode == value) return;
        selectionMode = value;
        selectionAnchor = -1;
        foreach (var list in new ListViewBase[] { GameGrid, GameList })
        {
            list.SelectionMode = value ? ListViewSelectionMode.Multiple : ListViewSelectionMode.None;
            list.IsItemClickEnabled = !value;
        }
        SelectButton.IsChecked = value;
        BrowseActions.Visibility = ViewCommands.Visibility = VisibilityFor.When(!value);
        SelectionContext.Visibility = SelectionCountText.Visibility = SelectionFinish.Visibility = VisibilityFor.When(value);
        ArrangeCommands(LibraryCanvas.ActualWidth);
        UpdateEmptyActions();
        UpdateContinue();
        UpdateSelectionChrome();
        if (value) InteractionMotion.EnterPage(SelectionContext, PageMotion.Reflow);
        else InteractionMotion.StopPage(SelectionContext);
        InteractionMotion.EnterPage(BooksViewport, PageMotion.Reflow);
    }

    private void SelectAll()
    {
        int firstGame = ViewModel.VisibleFolders.Length;
        if (firstGame == 0) Active.SelectAll();
        else if (Active.Items.Count > firstGame)
            Active.SelectRange(new(firstGame, (uint)(Active.Items.Count - firstGame)));
    }

    private void OnSelectToggle(object sender, RoutedEventArgs e)
    {
        var origin = SelectButton.FocusState;
        SetSelectionMode(true);
        if (origin == FocusState.Keyboard) SelectAllButton.Focus(FocusState.Keyboard);
    }

    private void OnMoreSelect(object sender, RoutedEventArgs e) => SetSelectionMode(true);
    private void OnSelectAll(object sender, RoutedEventArgs e) => SelectAll();

    private void OnSelectionDone(object sender, RoutedEventArgs e)
    {
        SetSelectionMode(false);
        FocusResults();
    }

    private void OnItemSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (synchronizing || !ReferenceEquals(sender, Active)) return;
        // Folder buttons are move targets, including when the native selector extends a keyboard range.
        if (!ViewModel.VisibleFolders.IsEmpty && e.AddedItems.Any(item => item is ShelfFolderCard))
        {
            synchronizing = true;
            try { Active.DeselectRange(new(0, (uint)ViewModel.VisibleFolders.Length)); }
            finally { synchronizing = false; }
        }
        if (e.AddedItems.Count == 1 && e.AddedItems[0] is ShelfItem && pressModifiers != VirtualKeyModifiers.Shift)
            selectionAnchor = Active.Items.IndexOf(e.AddedItems[0]);
        if (!selectionMode) selectionAnchor = -1;
        // Clearing the last selected item by hand ends selection mode (not layout switches or batch resets).
        if (selectionMode && Active.SelectedItems.Count == 0 && e.RemovedItems.Count > 0 && e.AddedItems.Count == 0)
            DispatcherQueue.TryEnqueue(() =>
            {
                if (selectionMode && Active.SelectedItems.Count == 0) SetSelectionMode(false);
            });
        UpdateSelectionChrome();
    }

    private void UpdateSelectionChrome()
    {
        if (SelectionCountText is null || GameGrid is null || GameList is null) return;
        var count = Active.SelectedItems.Count;
        SelectionCountText.Text = count == 0 ? UiText.Get("选择作品") : UiText.Format($"已选择 {count} 项");
        RecognizeSelectedButton.IsEnabled = count > 0;
        FolderSelectionButton.IsEnabled = count > 0 && ViewModel.CanEdit;
        BatchEditButton.IsEnabled = count > 0 && ViewModel.CanEdit;
        RemoveSelectedButton.IsEnabled = count > 0 && ViewModel.CanEdit;
        ListHeader.AlignSelection(selectionMode);
    }

    internal void FocusResults()
    {
        if (Active.Items.Count == 0)
        {
            Active.Focus(FocusState.Programmatic);
            return;
        }
        if (Active.ContainerFromIndex(0) is Control first)
            first.Focus(FocusState.Keyboard);
        else Active.Focus(FocusState.Keyboard);
    }

    private GameSummary? continueGame;

    private async void OnContinuePlay(object sender, RoutedEventArgs e)
    {
        if (continueGame is { } game) await shell.Games.QuickLaunchAsync(game.Id, game.Name);
    }

    private async void OnContinueDetails(object sender, RoutedEventArgs e)
    {
        if (continueGame is { } game) await shell.RunPageActionAsync(() => OpenItem(game));
    }

    // Shown only for the unfiltered library outside selection mode; the game is the most recently played local
    // entry (existing LastPlayedAt). Filtering or selection clears the banner's cover.
    private void UpdateContinue()
    {
        var q = ViewModel.Query;
        var unfiltered = !selectionMode && q with { Sort = "" } == new LibraryQuery(Sort: "");
        var candidate = continueGame = unfiltered ? ViewModel.ContinuePlaying : null;
        var grid = Active == GameGrid;
        // A single live banner. Keep list column labels together with their rows.
        if (!grid || candidate is null) GameGrid.Header = null;
        if (grid || candidate is null) ListSpotlight.Content = null;
        ContinueCover.SourceKey = candidate?.CoverKey;
        if (candidate is null) return;

        ContinueTitle.Text = candidate.Name;
        ToolTipService.SetToolTip(ContinueTitle, candidate.Name);
        var playtime = LibraryFormat.PlayTime(candidate.PlaySeconds);
        ContinueMeta.Text = UiText.Format($"上次游玩 {candidate.LastPlayedText} · 共 {playtime}");
        ArrangeContinue(LibraryCanvas.ActualWidth);
        if (grid && !ReferenceEquals(GameGrid.Header, ContinueHost)) GameGrid.Header = ContinueHost;
        if (!grid && !ReferenceEquals(ListSpotlight.Content, ContinueHost)) ListSpotlight.Content = ContinueHost;
    }

    private void ArrangeContinue(double width)
    {
        if (continueGame is null) return;
        var list = Active == GameList;
        var stack = width < 680;
        ContinueHost.Margin = list ? new(0, 2, 0, 10) : new(8, 2, 8, 12);
        ContinueContent.Padding = list ? new(16, 10, 16, 10) : new(16, 12, 16, 12);
        ContinueCover.Width = list ? 48 : 66;
        ContinueCover.Height = ContinueCover.Width * 4 / 3;
        ContinueTitle.FontSize = list || stack ? 16 : 20;
        ContinueInfo.RowSpacing = stack ? 10 : 0;
        Grid.SetRow(ContinueActions, stack ? 1 : 0);
        Grid.SetColumn(ContinueActions, stack ? 0 : 1);
    }

    internal void ReleaseContinueCover() => ContinueCover.SourceKey = null;

}

// x:Bind helpers for item templates (static; no per-item allocations beyond the strings shown).
public static class LibraryFormat
{
    public static Visibility ShowRowSubtitle(string labels, int installations, bool favorite) =>
        VisibilityFor.When(favorite || installations == 0 || !string.IsNullOrWhiteSpace(labels));

    public static string Rating(double? rating) => rating is null ? "—" : $"{rating:0.#}";

    public static string PlayTime(long seconds) => seconds <= 0
        ? "—"
        : seconds < 3600
            ? UiText.Format($"{Math.Max(1, seconds / 60)} 分钟")
            : UiText.Format($"{seconds / 3600d:0.#} 小时");

    public static string RowSubtitle(string labels, int installations)
    {
        if (installations != 0) return labels;
        var wish = UiText.Get("愿望单");
        return labels.Length == 0 ? wish : wish + " · " + labels;
    }

    public static string CompactRowMeta(string status, double? rating, long seconds, string lastPlayed) =>
        string.Join(" · ", new[]
        {
            status,
            rating is null ? "" : UiText.Format($"{rating:0.#} 分"),
            seconds <= 0 ? "" : PlayTime(seconds),
            lastPlayed
        }.Where(s => s.Length > 0));

    public static string CardName(string name, string status, string lastPlayed) =>
        UiText.Format($"{name}，{status}，最近游玩：{lastPlayed}");
}
