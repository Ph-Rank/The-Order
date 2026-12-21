using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

// Display scope for one explicit Test diagnostic, never a production filter or cache policy.
public sealed partial class LibraryPage
{
    private ShelfItem[]? performanceReplayItems;

    private bool FixedReplayEnabled => diagnostics && Program.PerformanceOutput is not null
        && Program.Flag("PERFORMANCE_FIXED_REPLAY");

    private IReadOnlyList<ShelfItem> PerformanceReplaySource()
    {
        if (PlateauEnabled) return PlateauSource();
        if (!FixedReplayEnabled) return ViewModel.Rows;
        // Constrain the very first populated viewport as well as subsequent layout/navigation reloads.
        if (performanceReplayItems is null && ViewModel.Items.Count >= 48)
            performanceReplayItems = ViewModel.Items.Take(48).Select(game => new ShelfItem(game)).ToArray();
        return performanceReplayItems ?? ViewModel.Rows;
    }

    internal void SetFixedReplayContent(GameSummary[] items)
    {
        if (!FixedReplayEnabled || items.Length != 48 || items.Select(x => x.Id).Distinct().Count() != 48)
            throw new InvalidOperationException("Explicit Test replay and 48 unique entries required");
        performanceReplayItems = Array.ConvertAll(items, game => new ShelfItem(game));
        Synchronize();
    }

    internal async Task ReplayScrollAsync(double fraction, int selection)
    {
        var items = PlateauEnabled ? PlateauItems
            : FixedReplayEnabled && performanceReplayItems is { Length: 48 } fixedSet ? fixedSet
            : throw new InvalidOperationException("Fixed replay content not initialized");
        Active.SelectedItems.Clear();
        Active.SelectedItem = items[selection];
        // Selection can itself scroll. Set the deterministic viewport after it.
        await Task.Delay(40);
        if (VisualTree.Find<ScrollViewer>(Active) is { } scroll)
            scroll.ChangeView(null, scroll.ScrollableHeight * fraction, null, true);
        await Task.Delay(120);
    }

    internal object FixedReplayState() => new
    {
        layout = ViewModel.Layout,
        selectedIds = Active.SelectedItems.OfType<ShelfItem>().Select(x => x.Id).Order().ToArray(),
        displayedIds = Active.Items.OfType<ShelfItem>().Select(x => x.Id).ToArray(),
        inactiveSourceNull = (ViewModel.Layout == "grid"
            ? (Microsoft.UI.Xaml.Controls.ListViewBase)GameList
            : GameGrid).ItemsSource is null,
        viewportWidth = Active.ActualWidth,
        viewportHeight = Active.ActualHeight,
        scrollOffset = VisualTree.Find<ScrollViewer>(Active)?.VerticalOffset ?? -1,
        realizedContainerCount = Active.ItemsPanelRoot?.Children.Count ?? 0
    };
}
