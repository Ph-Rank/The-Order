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

internal sealed class SettingsChecks(MainWindow shell, FixtureFiles output)
{
    internal async Task<(int Operations, object Verified)> CheckSettingsCategoriesAsync()
    {
        int operations = 0;
        await shell.Navigate(WorkspacePage.Settings);
        shell.SettingsView.RevealSettingsTest("settings-top");
        await Task.Delay(220);
        T Named<T>(string name) where T : FrameworkElement =>
            shell.SettingsView.FindName(name) as T ??
                throw new InvalidOperationException("Missing settings element: " + name);
        var overview = Named<ScrollViewer>("SettingsOverviewScroll");
        var detail = Named<Grid>("SettingsDetail");
        var back = Named<Button>("SettingsBack");
        var title = Named<TextBlock>("SettingsCategoryTitle");
        var list = Named<Grid>("SettingsCategories");
        string[] categories = ["Appearance", "Launch", "Library", "Sources", "Backup", "Updates", "Help"];
        string[] primaryControls = ["ThemeChoice", "LaunchDefaultsSection", "ManageLibrarySources",
            "NextMoeSection", "ImageCacheSection", "UpdateSection", "ArticleScroll"];
        var panels = categories.Select(name => Named<FrameworkElement>(name + "Panel")).ToArray();
        var entries = categories.Select(name => Named<Button>(name + "Category")).ToArray();
        var groups = list.Children.OfType<StackPanel>().ToArray();
        if (groups.Length != 2 || !FixtureElements<Button>(groups[0]).SequenceEqual(entries.Take(3))
            || !FixtureElements<Button>(groups[1]).SequenceEqual(entries.Skip(3)))
            throw new InvalidOperationException("Settings should list Help after Updates in the second group.");
        if (FixtureElements<Button>(Named<Grid>("SettingsHeading"))
            .Any(button => AutomationProperties.GetAutomationId(button) == "OpenUserGuide"))
            throw new InvalidOperationException("The help entry still appears in the settings heading.");

        var page = Named<Grid>("SettingsOverviewColumn");
        var minRowHeight = entries.Min(entry => entry.ActualHeight);
        var rowWidth = entries[0].ActualWidth;
        var origins = entries.Select(entry => entry.TransformToVisual(list).TransformPoint(new())).ToArray();
        var stacked = Grid.GetColumn(groups[1]) == 0;
        if (page.ActualWidth > page.MaxWidth + .5 || minRowHeight < 72 || rowWidth <= 0
            || origins.Where((point, index) => Math.Abs(point.X - origins[index < 3 ? 0 : 3].X) > .5
                || Math.Abs(entries[index].ActualWidth - rowWidth) > 1
                || Math.Abs(entries[index].ActualHeight - entries[index < 3 ? 0 : 3].ActualHeight) > .5
                || point.X + entries[index].ActualWidth > list.ActualWidth + .5
                || point.Y + entries[index].ActualHeight > list.ActualHeight + .5
                || (index > 0 && (index != 3 || stacked)
                    && point.Y < origins[index - 1].Y + entries[index - 1].ActualHeight - .5)).Any()
            || (stacked ? Math.Abs(origins[3].X - origins[0].X) > .5
                : origins[3].X < origins[0].X + rowWidth || Math.Abs(origins[3].Y - origins[0].Y) > .5))
            throw new InvalidOperationException("Settings entries do not fit their category columns.");

        foreach (var entry in entries)
        {
            var tile = (SettingsTile)entry.Content;
            var label = FixtureElements<TextBlock>(entry)
                .Single(text => text.Text == AutomationProperties.GetName(entry));
            if (!FixtureElements<DependencyObject>(entry).Contains(tile.Icon) || label.ActualWidth <= 0 ||
                tile.HasSubtitle && !FixtureElements<TextBlock>(entry)
                    .Any(x => x.Text == tile.Subtitle && x.ActualWidth > 0))
                throw new InvalidOperationException("Settings category did not render its content.");
            var iconBrushes = tile.Icon is FontIcon glyph
                ? new[] { glyph.Foreground }
                : FixtureElements<Microsoft.UI.Xaml.Shapes.Path>(tile.Icon).Select(path => path.Stroke).ToArray();
            if (label.Foreground is not SolidColorBrush textBrush || iconBrushes.Length == 0
                || iconBrushes.Any(brush => brush is not SolidColorBrush iconBrush ||
                    iconBrush.Color != textBrush.Color))
                throw new InvalidOperationException("Settings category icons do not match the neutral text color.");
        }
        var narrowScroll = overview.ScrollableHeight > 8;
        var originalMute = shell.Settings.LaunchDefaults.BackgroundMuteEnabled;
        var maxScrollDrift = 0d;

        for (int index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            entry.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            await Task.Delay(65);
            var offset = overview.VerticalOffset;
            VisualTree.Invoke(entry);
            await Task.Delay(220);
            var key = primaryControls[index];
            var primary = FixtureElements<FrameworkElement>(panels[index]).Single(x =>
                key is "ManageLibrarySources" or "ImageCacheSection"
                    ? AutomationProperties.GetAutomationId(x) == key
                    : x.Name == key);
            if (key == "ThemeChoice" && (primary is not RadioButtons themes ||
                AutomationProperties.GetAutomationId(themes) != key ||
                themes.SelectedIndex != (int)shell.ViewModel.Theme || themes.Items.Count != 3 ||
                themes.Items.OfType<RadioButton>().Count(option =>
                    option.ActualWidth > 0 && option.ActualHeight > 0 && option.IsEnabled) != 3))
                throw new InvalidOperationException("Theme previews do not expose the three available choices.");
            if (detail.Visibility != Visibility.Visible || overview.Visibility != Visibility.Collapsed
                || title.Text != AutomationProperties.GetName(entry) ||
                panels.Count(x => x.Visibility == Visibility.Visible) != 1
                || panels[index].Visibility != Visibility.Visible || primary.ActualWidth <= 0)
                throw new InvalidOperationException("Settings category did not open its own controls: " + entry.Name);
            if (categories[index] == "Appearance" &&
                !FixtureElements<FrameworkElement>(panels[index])
                    .Contains(Named<SelectedFirstComboBox>("CloseActionChoice")))
                throw new InvalidOperationException("Window closing preferences are missing from General.");

            if (categories[index] == "Launch")
            {
                var mute = FixtureControl<ToggleSwitch>(panels[index], "GlobalMuteEnabled");
                mute.IsOn = !originalMute;
                if (!shell.Settings.LaunchDefaults.HasChanges)
                    throw new InvalidOperationException("Changing a launch setting did not create a draft.");
            }

            if (index % 2 == 0)
                VisualTree.Invoke(back);
            else await shell.GoBackAsync();
            await Task.Delay(220);
            if (overview.Visibility != Visibility.Visible || detail.Visibility != Visibility.Collapsed
                || !ReferenceEquals(FocusManager.GetFocusedElement(shell.SettingsView.XamlRoot), entry))
                throw new InvalidOperationException("Settings back did not restore the selected category.");
            maxScrollDrift = Math.Max(maxScrollDrift, Math.Abs(overview.VerticalOffset - offset));
            operations += 2;
        }
        if (maxScrollDrift > 2)
            throw new InvalidOperationException("Settings overview scrolled away from the selected entry.");
        shell.SettingsView.RevealSources();
        await Task.Delay(220);
        var sources = Array.IndexOf(categories, "Sources");
        if (panels[sources].Visibility != Visibility.Visible ||
            title.Text != AutomationProperties.GetName(entries[sources]))
            throw new InvalidOperationException("The library source shortcut did not open its settings category.");
        await shell.GoBackAsync();
        await Task.Delay(220);
        shell.SettingsView.RevealSettingsTest("settings-launch");
        await Task.Delay(220);
        if (!shell.Settings.LaunchDefaults.HasChanges || shell.Settings.LaunchDefaults.BackgroundMuteEnabled == originalMute)
            throw new InvalidOperationException("Category navigation lost the unsaved launch settings.");
        shell.Settings.LaunchDefaults.Cancel();
        shell.SettingsView.RevealGameAssistant();
        await Task.Delay(220);
        var viewport = Named<ScrollViewer>("SettingsScroll");
        var assistant = Named<Border>("GameAssistantSection");
        var assistantY = assistant.TransformToVisual(viewport).TransformPoint(new()).Y;
        if (panels[1].Visibility != Visibility.Visible || shell.SettingsView.GuideShortcut is null
            || assistantY < -.5 || assistantY + assistant.ActualHeight > viewport.ActualHeight + .5)
            throw new InvalidOperationException("The game assistant shortcut did not reveal its controls in Play.");
        await shell.GoBackAsync();
        return (operations, new
        {
            groups = groups.Length,
            columns = stacked ? 1 : 2,
            rowWidth,
            minRowHeight,
            narrowScroll,
            maxScrollDrift,
            categories = entries.Length,
            helpInCategories = true,
            neutralIcons = true,
            sourceShortcut = true,
            assistantShortcut = true,
            launchDraft = true
        });
    }

    internal async Task<(int Operations, object Verified)> CheckGuideAsync(JsonElement request)
    {
        await shell.Navigate(WorkspacePage.Settings);
        shell.SettingsView.RevealSettingsTest("settings-top");
        await Task.Delay(220);
        var entry = Named<Button>(shell.SettingsView, "HelpCategory");
        var guide = Named<UserGuideView>(shell.SettingsView, "HelpPanel");
        var overview = Named<ScrollViewer>(shell.SettingsView, "SettingsOverviewScroll");
        var settingsScroll = Named<ScrollViewer>(shell.SettingsView, "SettingsScroll");
        entry.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
        await Task.Delay(65);
        VisualTree.Invoke(entry);
        await Task.Delay(240);
        var rail = Named<Border>(guide, "ChapterRail");
        var list = Named<ListView>(guide, "ChapterList");
        var picker = Named<SelectedFirstComboBox>(guide, "CompactChapters");
        var title = Named<TextBlock>(guide, "ArticleTitle");
        var article = Named<MarkdownView>(guide, "ArticleBody");
        var scroll = Named<ScrollViewer>(guide, "ArticleScroll");
        bool compact = guide.ActualWidth < UserGuideView.CompactWidth;
        if (guide.Visibility != Visibility.Visible || overview.Visibility != Visibility.Collapsed
            || settingsScroll.Visibility != Visibility.Collapsed
            || rail.Visibility != (compact ? Visibility.Collapsed : Visibility.Visible)
            || picker.Visibility != (compact ? Visibility.Visible : Visibility.Collapsed)
            || title.Visibility != (compact ? Visibility.Collapsed : Visibility.Visible)
            || scroll.ViewportWidth <= 0 || scroll.ViewportHeight <= 0
            || list.Items.Count != 12 || picker.PrimaryOptions.Count != 12
            || list.ItemsSource is not Microsoft.UI.Xaml.Data.ICollectionView { CollectionGroups.Count: 3 })
            throw new InvalidOperationException(
                "The guide did not open with its article and adaptive chapter directory.");

        var toWindow = guide.TransformToVisual(null);
        double readerY = guide.ActualHeight - scroll.ActualHeight / 2;
        double dividerX = compact ? 0 : rail.ActualWidth;
        bool HitsViewport(ScrollViewer viewport, double x) =>
            VisualTreeHelper.FindElementsInHostCoordinates(
                toWindow.TransformPoint(new Windows.Foundation.Point(x, readerY)), guide).Contains(viewport);

        if (!HitsViewport(scroll, dividerX + 8) || !HitsViewport(scroll, guide.ActualWidth - 8))
            throw new InvalidOperationException("The article viewport did not cover its side insets.");
        if (!compact)
        {
            var directory = FixtureElements<ScrollViewer>(list).First();
            if (!HitsViewport(directory, 8) || !HitsViewport(directory, dividerX - 8))
                throw new InvalidOperationException("The chapter viewport did not cover its side insets.");
        }

        void Select(int index)
        {
            if (compact)
                picker.OptionIndex = index;
            else list.SelectedIndex = index;
        }

        Select(1);
        await Task.Delay(200);
        scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
        await Task.Delay(80);
        var scrollAtEnd = scroll.VerticalOffset;
        if (scrollAtEnd < 1)
            throw new InvalidOperationException("The longer help article did not scroll.");
        Select(0);
        await Task.Delay(200);
        if (scroll.VerticalOffset > .5)
            throw new InvalidOperationException("The next chapter did not start at the top.");

        var figureNames = new[] { "shelf", "import", "details", null, "discovery", "game-tools",
            "statistics", "chat", null, "backup", null, null };
        int figures = 0;
        for (int i = 0; i < list.Items.Count; i++)
        {
            Select(i);
            if (list.Items[i] is not UserGuideChapter chapter || title.Text != chapter.Title
                || !ReferenceEquals(picker.SelectedOption, chapter)
                || article.Children.Count == 0 || string.IsNullOrWhiteSpace(article.Text))
                throw new InvalidOperationException("Could not read guide chapter " + (i + 1));

            if (figureNames[i] is not { } name) continue;
            var figure = article.Children.OfType<Border>().Select(border => border.Child).OfType<Image>()
                .SingleOrDefault(image => AutomationProperties.GetAutomationId(image) == "UserGuideFigure:" + name);
            if (figure is null || string.IsNullOrWhiteSpace(AutomationProperties.GetName(figure)))
                throw new InvalidOperationException("Missing accessible guide figure: " + name);
            for (int retry = 0; retry < 30 && figure.Source is null; retry++) await Task.Delay(40);
            if (figure.Source is not Microsoft.UI.Xaml.Media.Imaging.BitmapImage { PixelWidth: > 0 }
                || figure.ActualWidth > scroll.ViewportWidth + 1
                || figure.ActualWidth > figure.MaxWidth + 1)
                throw new InvalidOperationException("Could not display guide figure: " + name);
            figures++;
        }

        Select(0);
        await Task.Delay(240);
        var links = FixtureElements<RichTextBlock>(article)
            .SelectMany(text => text.Blocks.OfType<Microsoft.UI.Xaml.Documents.Paragraph>())
            .SelectMany(paragraph => paragraph.Inlines.OfType<Microsoft.UI.Xaml.Documents.Hyperlink>())
            .ToArray();
        if (request.TryGetProperty("captureGuide", out var captureGuide) &&
            captureGuide.ValueKind == JsonValueKind.True)
        {
            string layout = compact ? "compact" : "wide";
            await output.CaptureAsync(shell.DialogOwner, "guide-start-" + layout);
            if (article.Children.OfType<Border>().FirstOrDefault(border => border.Child is Image) is { } figure)
            {
                var y = figure.TransformToVisual(scroll).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                scroll.ChangeView(null, scroll.VerticalOffset + y - 22, null, true);
                await Task.Delay(160);
                await output.CaptureAsync(shell.DialogOwner, "guide-shelf-" + layout);
            }
            if (article.Children.OfType<ScrollViewer>().FirstOrDefault() is { } table)
            {
                var y = table.TransformToVisual(scroll).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                scroll.ChangeView(null, scroll.VerticalOffset + y - 50, null, true);
                await Task.Delay(160);
                await output.CaptureAsync(shell.DialogOwner, "guide-links-" + layout);
            }
        }
        if (links.Length != 5 || article.ResolveArticleLink?.Invoke("#攻略与游戏内助手") is not { } jump)
            throw new InvalidOperationException($"Expected five guide links, found {links.Length}.");
        jump();
        if (title.Text != "攻略与游戏内助手" || list.SelectedIndex != 5 || picker.OptionIndex != 5)
            throw new InvalidOperationException("Guide link did not select its chapter.");

        VisualTree.Invoke(Named<Button>(shell.SettingsView, "SettingsBack"));
        await Task.Delay(240);
        if (overview.Visibility != Visibility.Visible || guide.Visibility != Visibility.Collapsed
            || !ReferenceEquals(FocusManager.GetFocusedElement(shell.SettingsView.XamlRoot), entry))
            throw new InvalidOperationException("Returning from help did not restore the settings entry.");

        VisualTree.Invoke(entry);
        Select(1);
        await Task.Delay(240);
        int operations = list.Items.Count + figures + 6;
        return (operations, new
        {
            chapters = list.Items.Count,
            figures,
            links = links.Length,
            groups = 3,
            compact,
            width = guide.ActualWidth,
            viewportWidth = scroll.ViewportWidth,
            viewportHeight = scroll.ViewportHeight,
            scrollAtEnd,
            theme = shell.DialogOwner.ActualTheme.ToString(),
            dpi = shell.DialogOwner.XamlRoot.RasterizationScale
        });
    }

    internal async Task<int> CheckDisclosuresAsync(bool rapid)
    {
        int operations = 0;
        await shell.Navigate(WorkspacePage.Settings);
        shell.SettingsView.RevealSettingsTest("settings-launch");
        await Task.Delay(200);
        var groups = FixtureElements<SmoothExpander>(shell.SettingsView)
            .Where(x => x.Name is "GlobalLocaleToolSection" or "GlobalMagpieToolSection").ToArray();
        if (groups.Length != 2)
            throw new InvalidOperationException("Launch settings disclosures unavailable");
        foreach (var group in groups)
        {
            int rounds = rapid ? 5 : 2;
            for (int i = 0; i < rounds; i++)
            {
                group.IsExpanded = true;
                await Task.Delay(rapid ? 25 : 400);
                group.IsExpanded = false;
                await Task.Delay(rapid ? 25 : 250);
                operations += 2;
            }
            await Task.Delay(400);
            if (group.IsExpanded || group.ContentShown)
                throw new InvalidOperationException("Collapsed content remained visible");
        }
        return operations;
    }

    internal async Task<(int Operations, object Verified)> CheckSettingsReflowAsync()
    {
        int operations = 0;
        await shell.Navigate(WorkspacePage.Settings);
        shell.SettingsView.RevealSettingsTest("settings-collapse-all");
        shell.SettingsView.RevealSettingsTest("settings-launch");
        await Task.Delay(300);
        var scroll = FixtureElements<ScrollViewer>(shell.SettingsView).Single(x => x.Name == "SettingsScroll");
        var group = FixtureElements<SmoothExpander>(shell.SettingsView).Single(x => x.Name == "GlobalLocaleToolSection");
        var next = FixtureElements<SmoothExpander>(shell.SettingsView).Single(x => x.Name == "GlobalMagpieToolSection");
        var motionEnabled = InteractionMotion.Enabled;
        var transitions = new List<object>();
        foreach (var expand in new[] { true, false })
        {
            if (!expand)
            {
                if (scroll.ScrollableHeight < 8)
                    throw new InvalidOperationException("The settings fixture needs a shorter window.");
                scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
                await Task.Delay(100);
            }

            var geometry = new List<(double Height, double Offset, double Gap)>();
            void ReadFrame() => geometry.Add((group.ActualHeight, scroll.VerticalOffset,
                next.TransformToVisual(group).TransformPoint(new(0, 0)).Y - group.ActualHeight));
            EventHandler<object> record = (_, _) => ReadFrame();
            ReadFrame();
            CompositionTarget.Rendering += record;
            try
            {
                group.IsExpanded = expand;
                await Task.Delay(330);
            }
            finally
            {
                CompositionTarget.Rendering -= record;
            }
            ReadFrame();

            var before = geometry[0];
            var after = geometry[^1];
            var min = Math.Min(before.Height, after.Height);
            var max = Math.Max(before.Height, after.Height);
            var intermediate = geometry.Select(x => x.Height).Where(x => x > min + 2 && x < max - 2)
                .Select(x => Math.Round(x)).Distinct().Count();
            var gapDrift = geometry.Max(x => Math.Abs(x.Gap - before.Gap));
            var heightStep = geometry.Zip(geometry.Skip(1), (a, b) => Math.Abs(a.Height - b.Height)).Max();
            var offsetStep = geometry.Zip(geometry.Skip(1), (a, b) => Math.Abs(a.Offset - b.Offset)).Max();
            var offsetChange = Math.Abs(before.Offset - after.Offset);
            var motionPass = motionEnabled
                ? intermediate >= 3 && heightStep < (max - min) * .6
                    && (offsetChange < 8 || offsetStep < offsetChange * .8)
                : intermediate == 0;
            var passed = max - min > 80 && gapDrift < 2 && group.ContentShown == expand && motionPass;
            transitions.Add(new
            {
                expand,
                before = new { before.Height, before.Offset, before.Gap },
                after = new { after.Height, after.Offset, after.Gap },
                intermediate,
                heightStep,
                offsetStep,
                gapDrift,
                passed
            });
            await output.WriteAsync("settings-reflow.json", new { motionEnabled, transitions });
            if (!passed)
                throw new InvalidOperationException(
                    "The settings panel and following section did not reflow together.");
            operations++;
        }
        return (operations, new { motionEnabled, transitions });
    }
}
