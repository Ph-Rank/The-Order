using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TheOrder.Presentation;
using TheOrder.WinUI.Views;
using static TheOrder.WinUI.FixtureControls;

namespace TheOrder.WinUI;

internal sealed class DiscoveryChecks(MainWindow shell, CatalogViews catalog, DiagnosticsPanel? testPanel)
{
    internal async Task<(int Operations, object Verified)> CheckPaginationAsync(bool retrying)
    {
        await shell.Navigate(WorkspacePage.Online);
        var tabs = FixtureElements<SelectorBar>(shell.OnlineView).Single();
        SelectorBarItem Tab(string id) => tabs.Items.Single(item => AutomationProperties.GetAutomationId(item) == id);
        tabs.SelectedItem = Tab("DiscoverySearchTab");
        var submitted = retrying ? "motion-retry" : "motion-scroll";
        catalog.Online.Query = submitted;
        await catalog.Online.SearchAsync();
        await Task.Delay(650);
        var grid = FixtureControl<GridView>(shell.OnlineView, "OnlineResults");
        var scroll = FixtureElements<ScrollViewer>(grid).First();
        if (catalog.Online.Items.Count != 20 || catalog.Online.SearchState != OnlineState.Loaded || !catalog.Online.CanLoadMore ||
            scroll.ScrollableHeight <= 0 || scroll.VerticalOffset > 1)
            throw new InvalidOperationException(
                "The first search page did not stay at the top with its next page pending.");
        var input = FixtureControl<TextBox>(shell.OnlineView, "OnlineQuery");
        input.Text = "unsent search draft";
        if (catalog.Online.Query != submitted)
            throw new InvalidOperationException("Editing the search box changed the submitted query.");
        scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
        if (retrying)
        {
            for (var n = 0; catalog.Online.SearchState != OnlineState.Error && n < 60; n++)
                await Task.Delay(60);
            var retry = FixtureElements<Button>(grid.Footer as ScrollPageFooter).Single();
            if (catalog.Online.SearchState != OnlineState.Error || catalog.Online.Items.Count != 20 ||
                retry.Visibility != Visibility.Visible)
                throw new InvalidOperationException(
                    "The previous page was not retained and retryable after a failed continuation.");
            VisualTree.Invoke(retry);
        }
        for (var n = 0; catalog.Online.Items.Count < 24 && n < 60; n++) await Task.Delay(60);
        if (catalog.Online.Items.Count != 24 || catalog.Online.CanLoadMore ||
            catalog.Online.Items.Select(item => item.Id).Distinct().Count() != 24)
            throw new InvalidOperationException("The results grid did not continue the submitted query at its tail.");

        tabs.SelectedItem = Tab("DiscoveryNewsTab");
        var news = FixtureElements<ListView>(shell.OnlineView)
            .FirstOrDefault(view => AutomationProperties.GetAutomationId(view) == "DiscoveryFeedList");
        for (var n = 0; (news is null || news.Items.Count < 4) && n < 60; n++)
        {
            await Task.Delay(60);
            news = FixtureElements<ListView>(shell.OnlineView)
                .FirstOrDefault(view => AutomationProperties.GetAutomationId(view) == "DiscoveryFeedList");
        }
        if (news?.Items.Count != 4)
            throw new InvalidOperationException("A short news page did not automatically fill the viewport.");
        return (2, new { searchFirst = 20, searchAfterScroll = 24, newsAfterFill = 4, retrying });
    }

    internal async Task<(int Operations, object Verified)> CheckCalendarAsync()
    {
        int operations = await CheckCalendarCoverRecyclingAsync();
        return (operations, new
        {
            calendarRecycles = operations,
            theme = shell.DialogOwner.ActualTheme.ToString(),
            dpi = shell.DialogOwner.XamlRoot.RasterizationScale
        });
    }

    internal async Task<(int Operations, object Verified)> CheckDiscoveryLoadingAsync()
    {
        if (testPanel?.Scenario?.Online is null)
            throw new InvalidOperationException("Synthetic catalog required.");
        await shell.Navigate(WorkspacePage.Online);
        var tabs = Named<SelectorBar>(shell.OnlineView, "DiscoveryTabs");
        var input = Named<TextBox>(shell.OnlineView, "OnlineQueryBox");
        var searchBody = Named<Grid>(shell.OnlineView, "SearchResultBody");
        var searchMark = Named<LoadingMark>(shell.OnlineView, "SearchLoadingMark");
        var searchSmall = Named<LoadingMark>(shell.OnlineView, "SearchInlineMark");
        var searchButton = Named<Button>(shell.OnlineView, "SearchButton");
        var searchGrid = Named<GridView>(shell.OnlineView, "ResultsGrid");
        var layouts = new List<object>();
        var feedSources = new Dictionary<string, object>();
        var feedTabs = new[] { ("Calendar", 1), ("Rankings", 4), ("News", 4) };

        SelectTab("Search");
        await UntilAsync(() => input.IsLoaded && searchBody.ActualHeight >= 160, "search layout");
        input.Text = "motion-scroll";
        await UntilAsync(() => searchButton.IsEnabled && searchButton.Visibility == Visibility.Visible,
            "search button");
        VisualTree.Invoke(searchButton);
        await UntilAsync(() => Ready(searchMark), "search indicator");
        // A previously measured mark may be active one layout before the status row collapses.
        searchBody.UpdateLayout();
        layouts.Add(CheckLoadingEmblem("search", searchBody, searchMark, searchSmall));
        VisualTree.Invoke(FixtureControl<Button>(shell.OnlineView, "OnlineCancel"));
        await UntilAsync(() => !catalog.Online.SearchBusy && !searchMark.IsActive, "cancel search");
        if (catalog.Online.Items.Count != 0 || searchSmall.IsActive ||
            !catalog.Online.SearchMessage.Contains(UiText.Get("搜索已取消。"), StringComparison.Ordinal))
            throw new InvalidOperationException("Cancelling search did not clear its loading state.");

        await UntilAsync(() => searchButton.IsEnabled && searchButton.Visibility == Visibility.Visible,
            "retry search button");
        VisualTree.Invoke(searchButton);
        await UntilAsync(() => catalog.Online.SearchBusy, "search retry");

        foreach (var (name, count) in feedTabs)
        {
            SelectTab(name);
            if (name == "Calendar" && !catalog.Online.SearchBusy)
                throw new InvalidOperationException("Leaving the search tab canceled its pending request.");
            var feed = (DiscoveryFeedView)Named<ContentControl>(shell.OnlineView, "DiscoveryFeedHost").Content;
            var body = Named<Grid>(feed, "FeedBody");
            var list = Named<ListView>(feed, "FeedList");
            var header = Named<ContentControl>(feed, "FeedHeader");
            var mark = Named<LoadingMark>(feed, "FeedLoadingMark");
            var small = Named<LoadingMark>(feed, "FeedProgress");
            var reload = Named<Button>(feed, "ReloadButton");
            await UntilAsync(() => Ready(mark) || Ready(small), name + " indicator");
            // The marker can become active before WinUI lays out the new section's filter rail.
            await Task.Delay(100);
            var headerHeight = header.Content is null
                ? 0
                : header.ActualHeight + header.Margin.Top + header.Margin.Bottom;
            var railWidth = body.ColumnDefinitions[0].ActualWidth;
            if (body.ActualHeight - headerHeight >= 160)
                layouts.Add(CheckLoadingEmblem(name, body, mark, small, railWidth, headerHeight));
            else if (!mark.IsActive && Ready(small))
                layouts.Add(new
                {
                    section = name,
                    size = small.ActualWidth,
                    height = body.ActualHeight,
                    top = headerHeight
                });
            else
                throw new InvalidOperationException(
                    name + " did not use a compact indicator in the constrained results area.");
            await UntilAsync(() => !mark.IsActive && list.Items.Count >= count && reload.IsEnabled, name + " results");

            VisualTree.Invoke(reload);
            await UntilAsync(() => Ready(small), name + " refresh indicator");
            if (mark.IsActive || small.ActualWidth != 16 || list.Items.Count < count)
                throw new InvalidOperationException(name + " refresh displaced existing content.");
            await UntilAsync(() => reload.IsEnabled && !small.IsActive, name + " refresh completion");
            await UntilAsync(() => list.Items.Count >= count && reload.IsEnabled, name + " refreshed results");
            feedSources.Add(name, list.ItemsSource);
        }
        var results = catalog.Online.Items;
        var searchSource = searchGrid.ItemsSource;
        CheckSearch();
        foreach (var (name, count) in feedTabs)
        {
            SelectTab(name);
            var feed = (DiscoveryFeedView)Named<ContentControl>(shell.OnlineView, "DiscoveryFeedHost").Content;
            var list = Named<ListView>(feed, "FeedList");
            if (!ReferenceEquals(feedSources[name], list.ItemsSource) || list.Items.Count < count
                || Named<LoadingMark>(feed, "FeedLoadingMark").IsActive ||
                Named<LoadingMark>(feed, "FeedProgress").IsActive)
                throw new InvalidOperationException(name + " rebuilt or reloaded its existing results on return.");
        }
        CheckSearch();
        return (13, new
        {
            layouts,
            canceledSearch = true,
            compactRefresh = true,
            retainedTabs = 4,
            searchFinishedInBackground = true,
            theme = shell.DialogOwner.ActualTheme.ToString(),
            dpi = shell.DialogOwner.XamlRoot.RasterizationScale
        });

        void SelectTab(string name) => tabs.SelectedItem = tabs.Items.Single(
            item => AutomationProperties.GetAutomationId(item) == $"Discovery{name}Tab");

        void CheckSearch()
        {
            SelectTab("Search");
            if (results.Count < 20 || catalog.Online.SearchBusy || !ReferenceEquals(results, catalog.Online.Items) ||
                !ReferenceEquals(searchSource, searchGrid.ItemsSource) || input.Text != "motion-scroll" ||
                searchMark.IsActive || searchSmall.IsActive || searchGrid.Visibility != Visibility.Visible)
                throw new InvalidOperationException(
                    "Returning to search did not retain its query and completed results.");
        }

        static bool Ready(LoadingMark mark)
        {
            if (!mark.IsLoaded || !mark.IsActive || mark.Visibility != Visibility.Visible || mark.ActualWidth <= 0)
                return false;
            return mark.Background is DiscoveryEmblemBrush { Ready: true } emblem &&
                emblem.Animated == (InteractionMotion.Enabled && !InteractionMotion.HighContrast);
        }

        static object CheckLoadingEmblem(string section, Grid body, LoadingMark mark, LoadingMark small,
            double left = 0, double top = 0)
        {
            var content = (StackPanel)VisualTreeHelper.GetParent(mark);
            var origin = content.TransformToVisual(body).TransformPoint(new(0, 0));
            var center = mark.TransformToVisual(body).TransformPoint(new(mark.ActualWidth / 2, mark.ActualHeight / 2));
            var freeHeight = body.ActualHeight - top - content.ActualHeight;
            if (!Ready(mark) || small.IsActive || mark.ActualWidth != 108 || mark.ActualHeight != 108
                || Math.Abs(center.X - (body.ActualWidth + left) / 2) > 2
                || Math.Abs(origin.Y - top - freeHeight / 4) > 2
                || origin.Y < top || origin.Y + content.ActualHeight > body.ActualHeight)
                throw new InvalidOperationException(
                    $"{section} indicator size or placement differs ({center.X:F1}, {center.Y:F1}; {body.ActualWidth:F1}×{body.ActualHeight:F1}; {left:F1}, {top:F1}).");
            return new
            {
                section,
                size = mark.ActualWidth,
                width = body.ActualWidth,
                height = body.ActualHeight,
                left,
                top,
                centerX = center.X,
                centerY = center.Y
            };
        }

    }

    private async Task<int> CheckCalendarCoverRecyclingAsync()
    {
        if (testPanel?.Scenario?.Online is null)
            throw new InvalidOperationException("Synthetic catalog required.");
        await shell.Navigate(WorkspacePage.Online);
        var tabs = Named<SelectorBar>(shell.OnlineView, "DiscoveryTabs");
        var calendar = tabs.Items.Single(item => AutomationProperties.GetAutomationId(item) == "DiscoveryCalendarTab");
        tabs.SelectedItem = calendar;
        var host = Named<ContentControl>(shell.OnlineView, "DiscoveryFeedHost");
        await UntilAsync(() => host.Content is DiscoveryFeedView { IsLoaded: true }, "release calendar");
        var feed = (DiscoveryFeedView)host.Content;
        var list = Named<ListView>(feed, "FeedList");
        var reload = Named<Button>(feed, "ReloadButton");
        var period = Named<TextBlock>(feed, "CalendarPeriod");
        var previous = Named<Button>(feed, "PreviousButton");
        var next = Named<Button>(feed, "NextButton");
        var allDays = Named<Button>(feed, "CalendarAllButton");
        bool CoversReady() => reload.IsEnabled && FixtureElements<CoverPresenter>(list)
            .Any(cover => cover.IsLoaded && cover.HasImage);
        DateOnly[] ShownDays() => list.Items.OfType<DiscoveryFeedView.DiscoveryCalendarBand>()
            .SelectMany(band => band.Works).Select(work => work.ReleaseDay).OfType<DateOnly>().Distinct().ToArray();

        await UntilAsync(() => ShownDays().Length == 2 && CoversReady(), "calendar covers");
        var startingMonth = period.Text;
        for (int round = 0; round < 2; round++)
        {
            var day = ShownDays().Max();
            feed.ToggleDay(day);
            await UntilAsync(() => ShownDays().SequenceEqual([day]) && CoversReady(), "filtered calendar covers");
            VisualTree.Invoke(allDays);
            await UntilAsync(() => ShownDays().Length == 2 && CoversReady(), "all calendar covers");
            VisualTree.Invoke(previous);
            await UntilAsync(() => period.Text != startingMonth && CoversReady(), "previous month covers");
            VisualTree.Invoke(next);
            await UntilAsync(() => period.Text == startingMonth && CoversReady(), "current month covers");
        }
        await shell.Navigate(WorkspacePage.Library);
        await UntilAsync(() => !feed.IsLoaded, "calendar departure");
        await shell.Navigate(WorkspacePage.Online);
        tabs.SelectedItem = calendar;
        await UntilAsync(CoversReady, "calendar revisit");
        return 10;
    }
}
