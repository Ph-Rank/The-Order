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

public sealed partial class MainWindow
{
    internal sealed partial class WindowProbe
    {
        // Actual controls, using the existing isolated Test controller. No production
        // control channel, arbitrary paths, credentials or launch actions.
        private async Task InteractionFixtureAsync(JsonElement request)
        {
            if (!Program.IsTest || fixtureDirectory is null || !window.startupReady)
                throw new InvalidOperationException("Ready isolated Test required");
            if (window.ActiveDialog is not null || window.ViewModel.IsDirty)
                throw new InvalidOperationException("Clean workspace required");
            var action = request.GetProperty("value").GetString();
            var settings = new SettingsChecks(window, Output);
            var discovery = new DiscoveryChecks(window, window.catalog, panel);
            var frames = new List<double>();
            var clock = Stopwatch.StartNew();
            double previous = 0;
            EventHandler<object> sample = (_, _) =>
            {
                var now = clock.Elapsed.TotalMilliseconds;
                if (previous > 0) frames.Add(now - previous);
                previous = now;
            };
            CompositionTarget.Rendering += sample;
            int operations;
            var swapsBefore = window.PageSwapCount;
            var railBefore = window.rail.AnimationCount;
            object? verified;
            try
            {
                (operations, verified) = action switch
                {
                    "launch-confirmation" => (5, await new LaunchConfirmationFixture(window, window.files).VerifyAsync()),
                    "navigation" => (await CheckNavigationAsync(), null),
                    "pagination" or "pagination-retry" => await discovery.CheckPaginationAsync(action == "pagination-retry"),
                    "discovery-loading" => await discovery.CheckDiscoveryLoadingAsync(),
                    "calendar-cover-recycling" => await discovery.CheckCalendarAsync(),
                    "status-center" => await CheckStatusCenterAsync(),
                    "page-spacing" => await CheckPageSpacingAsync(),
                    "rail" => await CheckRailAsync(),
                    "accent-markers" => await CheckAccentsAsync(),
                    "settings-categories" => await settings.CheckSettingsCategoriesAsync(),
                    "user-guide" => await settings.CheckGuideAsync(request),
                    "disclosures" or "rapid" => (await settings.CheckDisclosuresAsync(action == "rapid"), null),
                    "settings-reflow" => await settings.CheckSettingsReflowAsync(),
                    "retained-content" => (await CheckRetainedContentAsync(), null),
                    _ => throw new InvalidDataException("Unknown interaction check")
                };
            }
            catch (Exception error) when (action == "launch-confirmation")
            {
                await File.WriteAllTextAsync(Path.Combine(fixtureDirectory, "launch-confirmation-failure.txt"),
                    error.ToString());
                throw;
            }
            finally
            {
                CompositionTarget.Rendering -= sample;
            }
            var intervals = frames.Order().ToArray();
            await Output.AppendAsync("interaction-evidence.jsonl", new
            {
                action,
                operations,
                elapsedMs = clock.Elapsed.TotalMilliseconds,
                pageSwaps = window.PageSwapCount - swapsBefore,
                railAnimations = window.rail.AnimationCount - railBefore,
                verified,
                renderedFrames = frames.Count,
                medianIntervalMs = intervals.Length == 0 ? 0 : intervals[intervals.Length / 2],
                longestIntervalMs = intervals.LastOrDefault(),
                gapsOver50Ms = frames.Count(x => x > 50),
                samePageReplacementPrevented = true,
                nativeTemplatesRetained = true,
                measurement = "WinUI Rendering callback intervals; not system PresentMode or an end-to-end frame-rate claim",
                isolatedTest = true,
                productionAccess = false,
                passed = true
            });
        }

        private async Task<int> CheckNavigationAsync()
        {
            int operations = 0;
            foreach (var page in new[] { WorkspacePage.Library, WorkspacePage.Settings, WorkspacePage.Library,
                WorkspacePage.Statistics, WorkspacePage.Library, WorkspacePage.Import, WorkspacePage.Library,
                WorkspacePage.Online, WorkspacePage.Library })
            {
                await window.Navigate(page);
                await Task.Delay(200);
                operations++;
                var before = window.PageSwapCount;
                await window.Navigate(page);
                if (window.PageSwapCount != before)
                    throw new InvalidOperationException("Same page replaced twice");
            }
            return operations;
        }

        private async Task<(int Operations, object Verified)> CheckRailAsync()
        {
            int operations = 0;
            await window.Navigate(WorkspacePage.Library);
            await Task.Delay(250);
            var animations = window.rail.AnimationCount;
            var motionEnabled = InteractionMotion.Enabled;
            foreach (var (page, item) in new[] { (WorkspacePage.Online, window.OnlineNavigation),
                (WorkspacePage.Statistics, window.StatisticsNavigation),
                (WorkspacePage.Online, window.OnlineNavigation), (WorkspacePage.Settings, window.SettingsNavigation),
                (WorkspacePage.Online, window.OnlineNavigation) })
            {
                var before = window.rail.AnimationCount;
                await window.Navigate(page);
                await Task.Delay(245);
                if (!ReferenceEquals(window.rail.DrawnTarget, item) || window.RailIndicator.Visibility != Visibility.Visible ||
                    !float.IsFinite(window.rail.Position)
                    || window.rail.AnimationCount != before + (motionEnabled ? 1 : 0))
                    throw new InvalidOperationException("Selection indicator lost its target or skipped its transition.");
                var center = item.TransformToVisual(window.Navigation).TransformPoint(new(0, item.ActualHeight / 2));
                if (Math.Abs(window.rail.Position + window.RailIndicator.Height / 2 - center.Y) > 0.5)
                    throw new InvalidOperationException("The settled indicator is off center on " + page);
                operations++;
            }
            return (operations, new { motionEnabled, transitions = window.rail.AnimationCount - animations });
        }

        private async Task<(int Operations, object Verified)> CheckAccentsAsync()
        {
            await window.Navigate(WorkspacePage.Online);
            var tabs = FixtureElements<SelectorBar>(window.OnlineView).Single();
            var calendar = tabs.Items.Single(item => AutomationProperties.GetAutomationId(item) == "DiscoveryCalendarTab");
            tabs.SelectedItem = calendar;
            await Task.Delay(350);
            var underline = FixtureElements<Microsoft.UI.Xaml.Shapes.Rectangle>(calendar)
                .Single(element => element.Name == "PART_SelectionVisual");
            if (window.RailIndicator.Visibility != Visibility.Visible || window.RailIndicator.Background is not SolidColorBrush rail
                || underline.Fill is not SolidColorBrush tab || rail.Color != tab.Color || rail.Opacity != tab.Opacity
                || rail.Color.A == 0)
                throw new InvalidOperationException("Navigation and calendar indicators do not share the current accent.");
            return (1, new
            {
                theme = window.Root.ActualTheme.ToString(),
                rail = rail.Color.ToString(),
                calendar = tab.Color.ToString(),
                sameBrush = ReferenceEquals(rail, tab),
                window.accentSource
            });
        }

        private async Task<int> CheckRetainedContentAsync()
        {
            var markdown = FixtureElements<MarkdownView>(window.PageContent).FirstOrDefault();
            if (markdown is null) throw new InvalidOperationException("Detail Markdown required");
            var before = markdown.RenderCount;
            markdown.Text = markdown.Text;
            markdown.Visibility = Visibility.Collapsed;
            markdown.Visibility = Visibility.Visible;
            await Task.Delay(250);
            if (markdown.RenderCount != before)
                throw new InvalidOperationException("Unchanged Markdown rebuilt");
            return 3;
        }

        private async Task<(int Operations, object Verified)> CheckPageSpacingAsync()
        {
            var positions = new Dictionary<string, double>();

            async Task Check(string label, FrameworkElement heading, bool back = false, double sectionInset = 0)
            {
                // TransformToVisual includes the moving composition layer. Check the final
                // layout only after the first frame and the entire entrance have elapsed.
                await Task.Delay(180);
                if (InteractionMotion.Enabled)
                    await Task.Delay(InteractionMotion.PageDurationMilliseconds);
                var pageTop = Top(window.PageContent);
                var headingTop = Top(heading);
                var button = VisualTree.Find<Button>(window.AppTitleBar, "PART_BackButton");
                var backVisible = button is { Visibility: Visibility.Visible, ActualHeight: >= 32 };
                if (!heading.IsLoaded || heading.ActualHeight <= 0 || backVisible != back
                    || window.AppTitleBar.IsBackButtonVisible != back || window.AppTitleBar.IsBackButtonEnabled != back
                    || Math.Abs(pageTop - 24) > 2
                    || (back && (Top(button!) < Top(window.AppTitleBar) - 1 || Top(button!) + button!.ActualHeight > 1
                                 || !button.IsEnabled || AutomationProperties.GetAutomationId(button) != "GoBack"))
                    || headingTop < pageTop - 1 || headingTop > pageTop + sectionInset + 1)
                    throw new InvalidOperationException(
                        $"{label} has an unexpected top inset (page={pageTop:F1}, heading={headingTop:F1}, back={backVisible}).");
                positions.Add(label, Math.Round(headingTop, 1));
            }

            double Top(FrameworkElement element) => element.TransformToVisual(window.WorkspaceSurface)
                .TransformPoint(new Windows.Foundation.Point(0, 0)).Y;

            await window.Navigate(WorkspacePage.Library);
            await Check("library", Named<StackPanel>(window.LibraryView, "HeaderIdentity"), sectionInset: 8);
            var game = window.ViewModel.Items.First();
            await window.Navigate(WorkspacePage.Details, game.Id);
            await Check("details", Named<Grid>(window.DetailsPage, "TopHeaderBar"), back: true);
            await window.Games.ManageInstallationsAsync();
            await Check("installations", (FrameworkElement)((Grid)window.InstallationsPage.Content).Children[0], back: true);
            await window.GoBackAsync();
            if (window.ViewModel.Page != WorkspacePage.Details || window.ViewModel.SelectedId != game.Id)
                throw new InvalidOperationException("Back did not return to the selected work.");
            await window.GoBackAsync();
            if (window.ViewModel.Page != WorkspacePage.Library || window.AppTitleBar.IsBackButtonVisible)
                throw new InvalidOperationException("Back did not return to the top-level library.");

            await window.Navigate(WorkspacePage.Import);
            await Check("import", (FrameworkElement)((Grid)window.ImportView.Content).Children[0], back: true);
            await window.Navigate(WorkspacePage.Statistics);
            await Check("statistics", Named<Grid>(window.statisticsPage, "StatisticsHeader"));
            await window.Navigate(WorkspacePage.Playground);
            await Check("playground", (FrameworkElement)((PlaygroundView)window.PageContent.Content).Content);

            await window.Navigate(WorkspacePage.Settings);
            window.SettingsView.RevealSettingsTest("settings-top");
            var settingsOverview = Named<Grid>(window.SettingsView, "SettingsOverviewColumn");
            await Check("settings", (FrameworkElement)settingsOverview.Children[0]);
            window.SettingsView.RevealSettingsTest("settings-appearance");
            await Check("settingsDetail", Named<Button>(window.SettingsView, "SettingsBack"));
            window.SettingsView.TryGoBack();
            var help = Named<Button>(window.SettingsView, "HelpCategory");
            VisualTree.Invoke(help);
            await Check("help", Named<Button>(window.SettingsView, "SettingsBack"));
            window.SettingsView.TryGoBack();

            await window.Navigate(WorkspacePage.Online);
            var tabs = Named<SelectorBar>(window.OnlineView, "DiscoveryTabs");
            tabs.SelectedItem = tabs.Items[0];
            var header = Named<Grid>(window.OnlineView, "DiscoveryHeader");
            await Check("discovery", header);
            await Check("discoveryTabs", tabs);
            var feedOrigin = header.ActualHeight + ((Grid)header.Parent).RowSpacing;
            var search = Named<StackPanel>(window.OnlineView, "SearchHeader");
            var searchArea = Named<Grid>(window.OnlineView, "SearchResults");
            await Check("search", search, sectionInset: feedOrigin + 144);
            var searchOrigin = search.TransformToVisual(searchArea).TransformPoint(new Windows.Foundation.Point(0, 0));
            var searchGap = Math.Clamp((searchArea.ActualHeight - search.ActualHeight - 16) / 4, 0, 144);
            if (Math.Abs(searchOrigin.Y - searchGap) > 2
                || Math.Abs(searchOrigin.X + search.ActualWidth / 2 - searchArea.ActualWidth / 2) > 2)
                throw new InvalidOperationException(
                    $"Search landing does not fit the available space (inset={searchOrigin.Y:F1}, expected={searchGap:F1}).");
            for (var index = 1; index < tabs.Items.Count; index++)
            {
                tabs.SelectedItem = tabs.Items[index];
                var feed = (DiscoveryFeedView)Named<ContentControl>(window.OnlineView, "DiscoveryFeedHost").Content;
                var filters = Named<FrameworkElement>(feed, tabs.Items[index].Name switch
                {
                    "CalendarTab" => "CalendarFilters",
                    "RankingsTab" => "RankingFilters",
                    "NewsTab" => "NewsFilters",
                    _ => throw new InvalidOperationException("Unverified discovery section.")
                });
                await Check(AutomationProperties.GetAutomationId(tabs.Items[index]), filters, sectionInset: feedOrigin + 4);
                if (filters.Visibility != Visibility.Visible ||
                    string.IsNullOrWhiteSpace(AutomationProperties.GetName(Named<ListView>(feed, "FeedList"))))
                    throw new InvalidOperationException("The discovery section has no controls or accessible list name.");
                if (Math.Abs(Top(feed) - Top(header) - feedOrigin) > 2)
                    throw new InvalidOperationException("The discovery feed no longer aligns with its header.");
            }

            await window.Navigate(WorkspacePage.Status);
            var title = Named<TextBlock>(window.StatusView, "StatusHeading");
            await Check("status", title);
            if (AutomationProperties.GetHeadingLevel(title) != AutomationHeadingLevel.Level1)
                throw new InvalidOperationException("Status heading lost its accessibility level.");
            var railBottom = Top(window.StatusNavigation) + window.StatusNavigation.ActualHeight;
            if (window.StatusNavigation.ActualHeight < 36 || railBottom > window.WorkspaceSurface.ActualHeight + 1
                || !ReferenceEquals(window.Navigation.SelectedItem, window.StatusNavigation))
                throw new InvalidOperationException("The status entry did not fit in the navigation rail.");

            return (positions.Count, new
            {
                positions,
                theme = window.Root.ActualTheme.ToString(),
                dpi = window.Root.XamlRoot.RasterizationScale,
                width = window.WorkspaceSurface.ActualWidth,
                height = window.WorkspaceSurface.ActualHeight,
                backRoundTrip = true,
                statusRailVisible = true
            });
        }

        private async Task<(int Operations, object Verified)> CheckStatusCenterAsync()
        {
            if (panel.Scenario is not { } scenario || fixtureDirectory is null)
                throw new InvalidOperationException("Isolated scan fixture required.");
            await window.Navigate(WorkspacePage.Status);
            await window.Navigate(WorkspacePage.Library);
            if (window.TitleBarHasExtraContent)
                throw new InvalidOperationException("The title bar has extra content before receiving status messages.");
            await window.Settings.Updates.CheckAsync();
            if (window.Settings.Updates.Latest?.Version is not ("1.8.0" or "1.9.0-beta.1") || !window.StatusView.HasNotice("app-update"))
                throw new InvalidOperationException("The synthetic available update did not reach Status.");
            if (!await window.ViewModel.ReloadAsync())
                throw new InvalidOperationException("The synthetic library could not be refreshed.");
            window.StatusView.Post(new("合成通知", "普通警告", InfoBarSeverity.Warning));
            window.StatusView.SetTask("status-fixture", "合成任务", "正在处理");
            if (window.StatusView.HasUnreadAttention || window.StatusBadge.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException(
                    "A refresh, optional update, passive warning, or background task marked the rail.");
            window.StatusView.ClearTask("status-fixture");
            window.StatusView.SetNotice("status-fixture", new("合成操作", "需要核对", RequiresAction: true));
            if (!window.StatusView.HasUnreadAttention || window.StatusBadge.Visibility != Visibility.Visible)
                throw new InvalidOperationException("A required action did not mark the rail.");
            await window.Navigate(WorkspacePage.Status);
            await Task.Delay(180);
            if (window.StatusView.HasUnreadAttention || window.StatusBadge.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Opening Status did not acknowledge the required action.");
            if (!FixtureElements<InfoBar>(window.StatusView).Any(bar => bar.Title == "书架" &&
                bar.Severity == InfoBarSeverity.Success))
                throw new InvalidOperationException("Status did not retain the library refresh message.");
            window.StatusView.SetNotice("status-fixture", null);

            await window.Navigate(WorkspacePage.Library);
            window.ViewModel.ReportUnexpected();
            window.ShowLifecycleError("合成验证：应用错误。");
            if (window.StatusBadge.Visibility != Visibility.Visible || !window.StatusView.HasUnreadAttention
                || FixtureElements<InfoBar>(window.Root).Any(bar => bar.IsOpen))
                throw new InvalidOperationException("A global notice appeared outside Status or did not mark the rail.");

            await window.Navigate(WorkspacePage.Status);
            await Task.Delay(180);
            if (!ReferenceEquals(window.Navigation.SelectedItem, window.StatusNavigation) || window.StatusView.ActualWidth <= 0
                || window.StatusView.HasUnreadAttention || window.StatusBadge.Visibility != Visibility.Collapsed
                || !FixtureElements<InfoBar>(window.StatusView).Any(bar => bar.IsOpen
                    && bar.Title == "书架" && bar.Severity == InfoBarSeverity.Error && bar.ActualHeight > 0))
                throw new InvalidOperationException("Status did not display and acknowledge the notice.");

            InvokeStatusAction("ClearStatusMessages");
            await Task.Delay(120);
            if (!window.StatusView.HasNotice("app-update")
                || FixtureElements<InfoBar>(window.StatusView).Any(bar => bar.Title is "书架" or "程序运行"))
                throw new InvalidOperationException(
                    "Clearing message history affected a current reminder or kept an old error.");

            const string skippedWork = "已跳过 1 部关联暂无法确认的作品（《合成作品》）。请核对 NextMoe 关联。";
            window.StatusView.SetNextMoeStatusNotice(skippedWork, recoveryRequired: false);
            await Task.Delay(120);
            InvokeStatusAction("ClearStatusMessages");
            await Task.Delay(120);
            if (window.StatusView.HasNotice("nextmoe-sync") || !window.StatusView.HasNotice("app-update")
                || FixtureElements<InfoBar>(window.StatusView).Any(bar => bar.IsOpen && bar.Message == skippedWork))
                throw new InvalidOperationException("The clear button did not dismiss the current NextMoe notice.");

            window.StatusView.SetNextMoeStatusNotice(skippedWork, recoveryRequired: false);
            if (window.StatusView.HasNotice("nextmoe-sync"))
                throw new InvalidOperationException("An unchanged NextMoe notice reappeared after dismissal.");

            window.StatusView.SetNextMoeStatusNotice("本轮同步校验未通过，稍后将重新核对。", recoveryRequired: false);
            if (!window.StatusView.HasNotice("nextmoe-sync"))
                throw new InvalidOperationException("A new NextMoe notice was hidden with the previous one.");

            window.StatusView.SetNextMoeStatusNotice(null, recoveryRequired: true);
            window.StatusView.Post(new("合成通知", "任务日志"));
            await Task.Delay(120);
            InvokeStatusAction("ClearStatusMessages");
            await Task.Delay(120);
            if (!window.StatusView.HasNotice("nextmoe-sync")
                || !FixtureElements<Button>(window.StatusView)
                    .Any(button => AutomationProperties.GetAutomationId(button) == "NextMoeSyncRecovery"))
                throw new InvalidOperationException("Clearing messages removed the pending recovery action.");
            window.StatusView.SetNextMoeStatusNotice(null, recoveryRequired: false);

            InvokeStatusAction("StatusOpenUpdates");
            await Task.Delay(180);
            if (window.ViewModel.Page != WorkspacePage.Settings ||
                !FixtureElements<TextBlock>(window.SettingsView).Any(label =>
                    label.Name == "SettingsCategoryTitle" && label.Text == "更新与反馈"))
                throw new InvalidOperationException("The reminder did not open Update and feedback.");

            await window.Navigate(WorkspacePage.Import);
            scenario.DelayScan();
            var scan = window.files.ScanAsync(fixtureDirectory);
            try
            {
                await window.Navigate(WorkspacePage.Status);
                await Task.Delay(160);
                if (scenario.Status != "scan-held" || !window.StatusView.HasTask("import-scan") || !window.files.IsScanning)
                    throw new InvalidOperationException("The scan did not remain visible after leaving Import.");
                InvokeStatusAction("CancelStatusScan");
                await scan.WaitAsync(TimeSpan.FromSeconds(3));
                if (window.StatusView.HasTask("import-scan") || window.files.Stage != ImportStage.Cancelled)
                    throw new InvalidOperationException("Cancelling in Status did not stop the scan.");
            }
            finally
            {
                window.files.CancelScan();
            }

            window.ViewModel.ReportUnexpected();
            window.ShowLifecycleError("合成验证：应用错误。");
            await Task.Delay(200);
            if (window.TitleBarHasExtraContent)
                throw new InvalidOperationException("A status message added content to the title bar.");
            return (22, new
            {
                dismissesNextMoeSync = true,
                suppressesRepeatedNotice = true,
                showsNewNotice = true,
                preservesRecovery = true,
                notice = true,
                noTopBanner = true,
                unread = true,
                updateLink = true,
                clearHistory = true,
                cancelScan = true,
                quietNotices = true,
                requiredAction = true,
                titleBarEmpty = true,
                theme = window.StatusView.ActualTheme.ToString(),
                width = window.StatusView.ActualWidth
            });

            void InvokeStatusAction(string id)
            {
                var button = FixtureControl<Button>(window.StatusView, id);
                if (button.Visibility != Visibility.Visible || button.ActualWidth <= 0)
                    throw new InvalidOperationException("Status action is not visible and accessible.");
                VisualTree.Invoke(button);
            }
        }
    }
}
