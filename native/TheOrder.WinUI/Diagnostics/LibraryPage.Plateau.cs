using Microsoft.UI.Xaml.Media;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

public sealed partial class LibraryPage
{
    private bool PlateauEnabled => diagnostics && Program.PerformanceOutput is not null
        && Program.Flag("PERFORMANCE_PLATEAU");

    private ShelfItem[] PlateauSource()
    {
        if (performanceReplayItems is not null) return performanceReplayItems;
        if (ViewModel.Items.Count == 0) return Array.Empty<ShelfItem>();
        if (ViewModel.Items.Count != 10000)
            throw new InvalidOperationException("Unfiltered 10k Test library required");
        var plan = PerformancePlateauPlan.Load();
        var byId = ViewModel.Items.ToDictionary(x => x.Id);
        performanceReplayItems = plan.Entries.Select(x => byId.TryGetValue(x.Id, out var item) && item.Name == x.Title
            ? new ShelfItem(item) : throw new InvalidOperationException("Frozen content mismatch")).ToArray();
        return performanceReplayItems;
    }

    internal ShelfItem[] PlateauItems => PlateauEnabled
        ? PlateauSource()
        : throw new InvalidOperationException("Test only");

    internal object PlateauState() => new
    {
        layout = ViewModel.Layout,
        selectedId = (Active.SelectedItem as ShelfItem)?.Id,
        itemCount = Active.Items.Count,
        realizedControls = Active.ItemsPanelRoot?.Children.Count ?? 0,
        viewportWidth = Active.ActualWidth,
        viewportHeight = Active.ActualHeight,
        offset = VisualTree.Find<ScrollViewer>(Active)?.VerticalOffset ?? -1,
        inactiveSourceNull = (ViewModel.Layout == "grid" ? (ListViewBase)GameList : GameGrid).ItemsSource is null
    };

    internal object PlateauSurfaceState()
    {
        // One bounded census per minute of realized item subtrees, NOT a Root/full-tree inventory.
        int nodes = 0, presenters = 0, sourcedImages = 0, stale = 0;
        var sources = new HashSet<ImageSource>();
        void Visit(DependencyObject node)
        {
            if (++nodes > 8192) throw new InvalidOperationException("Realized census exceeded bound");
            if (node is CoverPresenter cover)
            {
                presenters++;
                if (!cover.PerformanceSourceCurrent) stale++;
            }
            if (node is Image { Source: { } source })
            {
                sourcedImages++;
                sources.Add(source);
            }
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                Visit(VisualTreeHelper.GetChild(node, i));
        }
        if (Active.ItemsPanelRoot is { } panel)
            foreach (var child in panel.Children) Visit(child);
        if (stale != 0) throw new InvalidOperationException("Stale realized cover");
        return new
        {
            nodes,
            presenters,
            sourcedImages,
            uniqueImageSources = sources.Count,
            stale,
            scope = "bounded realized item subtrees; no global native bitmap/GPU inventory; no retained node history"
        };
    }
}
