using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using TheOrder.Application;
using TheOrder.Platform.Windows;

namespace TheOrder.WinUI.Views;

public sealed partial class LibraryPage
{
    private GameSummary[]? plateauItems;
    private bool PlateauEnabled => diagnostics && Program.Profile?.Manifest.ProfileKind == NativeProfileKind.Test
        && Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_PERFORMANCE_OUTPUT") is not null
        && Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_PERFORMANCE_PLATEAU") == "1";
    private object PlateauSource()
    {
        if (plateauItems is not null) return plateauItems;
        if (ViewModel.Items.Count == 0) return Array.Empty<GameSummary>();
        if (ViewModel.Items.Count != 10000) throw new InvalidOperationException("Unfiltered 10k Test library required");
        var plan = PerformancePlateauPlan.Load(); var byId = ViewModel.Items.ToDictionary(x => x.Id);
        plateauItems = plan.Entries.Select(x => byId.TryGetValue(x.Id, out var item) && item.Name == x.Title
            ? item : throw new InvalidOperationException("Frozen content mismatch")).ToArray();
        return plateauItems;
    }
    internal GameSummary[] PlateauItems => PlateauEnabled ? (GameSummary[])PlateauSource() : throw new InvalidOperationException("Test only");
    internal async Task PlateauScrollAsync(double fraction, int index)
    {
        var items = PlateauItems; Active.SelectedItems.Clear(); Active.SelectedItem = items[index];
        await Task.Delay(40);
        if (FindScroll(Active) is { } scroll) scroll.ChangeView(null, scroll.ScrollableHeight * fraction, null, true);
        await Task.Delay(120);
    }
    internal object PlateauState() => new
    {
        layout = ViewModel.Layout, selectedId = (Active.SelectedItem as GameSummary)?.Id,
        itemCount = Active.Items.Count, realizedControls = Active.ItemsPanelRoot?.Children.Count ?? 0,
        viewportWidth = Active.ActualWidth, viewportHeight = Active.ActualHeight,
        offset = FindScroll(Active)?.VerticalOffset ?? -1,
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
            if (node is CoverPresenter cover) { presenters++; if (!cover.PerformanceSourceCurrent) stale++; }
            if (node is Image { Source: { } source }) { sourcedImages++; sources.Add(source); }
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++) Visit(VisualTreeHelper.GetChild(node, i));
        }
        if (Active.ItemsPanelRoot is { } panel) foreach (var child in panel.Children) Visit(child);
        if (stale != 0) throw new InvalidOperationException("Stale realized cover");
        return new { nodes, presenters, sourcedImages, uniqueImageSources = sources.Count, stale,
            scope = "bounded realized item subtrees; no global native bitmap/GPU inventory; no retained node history" };
    }
}
