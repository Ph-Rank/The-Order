using TheOrder.Application;
using TheOrder.Platform.Windows;

namespace TheOrder.WinUI.Views;

// Display scope for one explicit Test diagnostic, never a production filter or cache policy.
public sealed partial class LibraryPage
{
    private GameSummary[]? performanceReplayItems;
    private bool FixedReplayEnabled => diagnostics && Program.Profile?.Manifest.ProfileKind == NativeProfileKind.Test
        && Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_PERFORMANCE_OUTPUT") is not null
        && Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_PERFORMANCE_FIXED_REPLAY") == "1";

    private object PerformanceReplaySource()
    {
        if (PlateauEnabled) return PlateauSource();
        if (!FixedReplayEnabled) return ViewModel.Items;
        // Constrain the very first populated viewport as well as subsequent layout/navigation reloads.
        if (performanceReplayItems is null && ViewModel.Items.Count >= 48)
            performanceReplayItems = ViewModel.Items.Take(48).ToArray();
        return (object?)performanceReplayItems ?? ViewModel.Items;
    }

    internal void SetFixedReplayContent(GameSummary[] items)
    {
        if (!FixedReplayEnabled || items.Length != 48 || items.Select(x => x.Id).Distinct().Count() != 48)
            throw new InvalidOperationException("Explicit Test replay and 48 unique entries required");
        performanceReplayItems = items;
        Synchronize();
    }

    internal async Task FixedReplayScrollAsync(double fraction, int selection)
    {
        if (!FixedReplayEnabled || performanceReplayItems is not { Length: 48 } items)
            throw new InvalidOperationException("Fixed replay content not initialized");
        Active.SelectedItems.Clear();
        Active.SelectedItem = items[selection];
        // Selection can itself scroll. Set the deterministic viewport after it.
        await Task.Delay(40);
        if (FindScroll(Active) is { } scroll) scroll.ChangeView(null, scroll.ScrollableHeight * fraction, null, true);
        await Task.Delay(120);
    }

    internal object FixedReplayState() => new
    {
        layout = ViewModel.Layout,
        selectedIds = Active.SelectedItems.OfType<GameSummary>().Select(x => x.Id).Order().ToArray(),
        displayedIds = Active.Items.OfType<GameSummary>().Select(x => x.Id).ToArray(),
        inactiveSourceNull = (ViewModel.Layout == "grid" ? (Microsoft.UI.Xaml.Controls.ListViewBase)GameList : GameGrid).ItemsSource is null,
        viewportWidth = Active.ActualWidth, viewportHeight = Active.ActualHeight,
        scrollOffset = FindScroll(Active)?.VerticalOffset ?? -1,
        realizedContainerCount = Active.ItemsPanelRoot?.Children.Count ?? 0
    };
}
