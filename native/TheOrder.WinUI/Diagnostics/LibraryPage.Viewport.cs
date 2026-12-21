using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml.Media;

namespace TheOrder.WinUI.Views;

public sealed partial class LibraryPage
{
    private readonly bool diagnostics;
    private readonly bool minimalPerformanceDiagnostics;
    private readonly Stopwatch display = Stopwatch.StartNew();
    private readonly ConditionalWeakTable<object, object> seenContainers = new();
    private int createdContainers;
    private double firstDisplay;
    private int maxRealized;
    private string measuredLayout = "";
    private double modeStarted;

    private void MeasureLayoutChange()
    {
        if (measuredLayout != ViewModel.Layout)
        {
            measuredLayout = ViewModel.Layout;
            firstDisplay = 0;
            maxRealized = 0;
            modeStarted = measuredLayout == "grid" && createdContainers == 0 ? 0 : display.Elapsed.TotalMilliseconds;
        }
    }

    internal void ShowVisualFilter() => FilterFlyout.ShowAt(FilterButton);
    internal void HideVisualFilter() => FilterFlyout.Hide();

    internal object StageEvidence => new
    {
        placement = UiText.Get("Library 继续游玩"),
        visible = continueGame is not null,
        game = continueGame?.Id,
        selectionMode,
        layout = "cover-and-text",
        material = "none",
        cover = ContinueCover.SourceStatus
    };

    internal void ScrollTest(double fraction)
    {
        if (VisualTree.Find<ScrollViewer>(Active) is { } scroll)
            scroll.ChangeView(null, scroll.ScrollableHeight * Math.Clamp(fraction, 0, 1), null, true);
    }

    internal void SetSelectionModeTest(bool value) => SetSelectionMode(value);

    internal object VisualLayoutEvidence() => new
    {
        width = ActualWidth,
        viewportWidth = Active.ActualWidth,
        viewportHeight = Active.ActualHeight,
        selection = Active.SelectedItems.Count,
        selectionMode,
        selectionVisible = SelectionContext.Visibility.ToString(),
        filterHeight = FilterPanel.ActualHeight,
        footerHeight = FilterFooter.ActualHeight,
        footerY = FilterFooter.ActualHeight == 0
            ? 0
            : FilterFooter.TransformToVisual(FilterPanel).TransformPoint(new Windows.Foundation.Point()).Y,
        itemWidth = (GameGrid.ItemsPanelRoot as ItemsWrapGrid ?? wrapGrid) is { ItemWidth: var w } && double.IsFinite(w)
            ? w
            : (double?)null,
        panel = GameGrid.ItemsPanelRoot?.GetType().Name,
        itemCount = Active.Items.Count,
        lastOpened = lastOpenedId,
        restorePending,
        focused = FocusedItem()?.Id,
        continueVisible = continueGame is not null
    };

    private void OnContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue) return;
        if (!seenContainers.TryGetValue(args.ItemContainer, out _))
        {
            seenContainers.Add(args.ItemContainer, new object());
            createdContainers++;
        }
        if (firstDisplay == 0) firstDisplay = display.Elapsed.TotalMilliseconds - modeStarted;
    }

    private void OnLayout(object? sender, object e)
    {
        var realized = RealizedContainerCount;
        maxRealized = Math.Max(maxRealized, realized);
        if (minimalPerformanceDiagnostics) return;
        var value = $"{ViewModel.Layout} | items={ViewModel.Rows.Count} | realized={realized} | max={maxRealized}" +
            $" | containers={createdContainers} | first={firstDisplay:F0}ms | query={ViewModel.LastQueryMilliseconds:F1}ms";
        if (DiagnosticsText.Text != value) DiagnosticsText.Text = value;
    }

    internal int RealizedContainerCount => Active.ItemsPanelRoot?.Children.Count ?? 0;

    internal object RuntimeViewport() => new
    {
        realizedContainerCount = RealizedContainerCount,
        maxRealized,
        firstContainerMs = firstDisplay,
        viewportWidth = Active.ActualWidth,
        viewportHeight = Active.ActualHeight,
        selectedCount = Active.SelectedItems.Count,
        scrollOffset = VisualTree.Find<ScrollViewer>(Active)?.VerticalOffset ?? 0
    };

    internal async Task<object> PerformanceScrollAsync(double fraction, int selection)
    {
        ScrollTest(fraction);
        // Normal browsing has no selection; the probe keeps exercising selection through selection mode.
        if (ViewModel.Rows.Count > 0)
        {
            SetSelectionMode(true);
            Active.SelectedItems.Clear();
            Active.SelectedItems.Add(Rows[selection % Rows.Count]);
        }
        await Task.Delay(80);
        var result = RuntimeViewport();
        SetSelectionMode(false);
        return result;
    }

    internal bool PerformanceHasVisibleBitmap() => VisibleBitmap(Active, Active);

    private static bool VisibleBitmap(DependencyObject root, FrameworkElement viewport)
    {
        if (root is Image image && image.Source is not null && image.Visibility == Visibility.Visible &&
            image.ActualWidth > 0 && image.ActualHeight > 0)
        {
            var bounds = image.TransformToVisual(viewport)
                .TransformBounds(new Windows.Foundation.Rect(0, 0, image.ActualWidth, image.ActualHeight));
            if (bounds.X < viewport.ActualWidth && bounds.Y < viewport.ActualHeight &&
                bounds.X + bounds.Width > 0 && bounds.Y + bounds.Height > 0)
                return true;
        }
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            if (VisibleBitmap(VisualTreeHelper.GetChild(root, i), viewport)) return true;
        return false;
    }
}
