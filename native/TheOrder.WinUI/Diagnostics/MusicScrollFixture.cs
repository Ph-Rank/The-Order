using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;
using TheOrder.Presentation;
using TheOrder.WinUI.Views;
using static TheOrder.WinUI.FixtureControls;

namespace TheOrder.WinUI;

internal sealed class MusicScrollFixture(MainWindow shell, CatalogViews catalog, FixtureFiles output)
{
    private MusicBrainzAlbumView? musicScrollFixture;
    private object? musicScrollPreviousBody;

    internal async Task RunAsync(JsonElement request, bool startupReady)
    {
        if (!Program.IsTest || !output.Active || !startupReady
            || !Program.Flag("MUSIC_SCROLL_TEST"))
            throw new InvalidOperationException("Explicit isolated music Test required.");
        var action = request.GetProperty("value").GetString();
        if (action == "open")
        {
            if (musicScrollFixture is not null) throw new InvalidOperationException();
            await shell.Navigate(WorkspacePage.Details, "ui-2");
            await Task.Delay(350);
            var nodes = FixtureElements<FrameworkElement>(shell.DetailsPage).ToArray();
            var host = nodes.OfType<ContentControl>().Single(x => x.Name == "RelatedMediaHost");
            musicScrollPreviousBody = host.Content;
            int count = request.TryGetProperty("count", out var requested) ? requested.GetInt32() : 20;
            if (count is < 1 or > 4964) throw new InvalidDataException();
            var reader = new MusicScrollData(count);
            musicScrollFixture = new(reader, reader, catalog.Images,
                _ => Task.FromException(new InvalidOperationException("No external fixture links")));
            nodes.Single(x => x.Name == "DetailsRoot").Visibility = Visibility.Collapsed;
            host.Content = musicScrollFixture;
            host.Visibility = Visibility.Visible;
            await musicScrollFixture.OpenAsync(new("900001", BangumiRelationKind.Music, "合成音乐滚动验证",
                "Synthetic scrolling album", "原声音乐", null), "合成测试作品", null, null, CancellationToken.None);
            await Task.Delay(500);
            if (!musicScrollFixture.IsLoaded || host.Visibility != Visibility.Visible || JsonSerializer
                .SerializeToElement(musicScrollFixture.Evidence).GetProperty("state").GetString() != "Ready")
                throw new InvalidOperationException(
                    "Synthetic album did not reach Ready; scroll evidence would be invalid.");
        }
        var view = musicScrollFixture ?? throw new InvalidOperationException("Open music fixture first");
        var scroll = FixtureElements<ScrollViewer>(view).Single(x => x.Content is StackPanel panel
            && panel.Children.OfType<StackPanel>()
                .Any(y => AutomationProperties.GetAutomationId(y) == "MusicAlbumTracks"));
        if (action == "toggle-track")
        {
            var index = request.GetProperty("index").GetInt32();
            if (index is < 1 or > 100) throw new InvalidDataException();
            // This fixture replaces the catalog browser. Only the isolated album
            // itself may supply the target; the original details body stays hidden.
            CheckMusicHost(view);
            var (_, before) = await new MediaControlFixture(shell, output).UseNativeControlAsync(view, $"MusicTrackDetails-1-{index}", "invoke");
            await Task.Delay(350);
            CheckMusicHost(view);
            await output.WriteAsync("music-track-invocation.json", before);
        }
        else if (action == "replay")
        {
            var watch = Stopwatch.StartNew();
            var rows = new List<object>();
            var intervals = new List<double>();
            double previous = 0;
            int command = 0;
            EventHandler<object> sample = (_, _) =>
            {
                var now = watch.Elapsed.TotalMilliseconds;
                if (previous > 0) intervals.Add(now - previous);
                previous = now;
                rows.Add(new
                {
                    ms = now,
                    command,
                    offset = scroll.VerticalOffset,
                    extent = scroll.ExtentHeight,
                    viewport = scroll.ViewportHeight,
                    range = scroll.ScrollableHeight
                });
            };
            CompositionTarget.Rendering += sample;
            try
            {
                scroll.ChangeView(null, 0, null, true);
                await Task.Delay(250);
                for (int n = 0; n < 22; n++)
                {
                    command++;
                    scroll.ChangeView(null, scroll.VerticalOffset + 96, null, true);
                    await Task.Delay(70);
                }
                command++;
                await Task.Delay(1200);
                for (int n = 0; n < 12; n++)
                {
                    command++;
                    scroll.ChangeView(null, Math.Max(0, scroll.VerticalOffset - 96), null, true);
                    await Task.Delay(70);
                }
                command++;
                await Task.Delay(1200);
            }
            finally
            {
                CompositionTarget.Rendering -= sample;
            }
            await output.WriteAsync("music-scroll-trace.json", new
            {
                rows,
                intervals,
                isolatedTest = true,
                productionAccess = false,
                view = view.Evidence
            });
        }
        else if (action == "bottom-disclosure")
            await RecordMusicBottomDisclosureAsync(scroll);
        else if (action == "offset")
        {
            var offset = request.GetProperty("offset").GetDouble();
            if (!double.IsFinite(offset) || offset < 0 || offset > 1000000) throw new InvalidDataException();
            scroll.ChangeView(null, offset, null, true);
            await Task.Delay(250);
        }
        else if (action == "disc")
        {
            var index = request.GetProperty("index").GetInt32();
            if (index is < 1 or > 3) throw new InvalidDataException();
            var disc = FixtureElements<Expander>(view)
                .Single(x => AutomationProperties.GetAutomationId(x) == "MusicDisc-" + index);
            disc.IsExpanded = request.GetProperty("expanded").GetBoolean();
            await Task.Delay(350);
        }
        else if (action == "track")
        {
            var index = request.GetProperty("index").GetInt32();
            if (index is < 1 or > 100) throw new InvalidDataException();
            view.TrackForFixture(index);
            await Task.Delay(300);
        }
        else if (action == "more")
        {
            var more = FixtureElements<ScrollPageFooter>(view)
                .Single(x => AutomationProperties.GetAutomationId(x) == "MusicTrackPageFooter-1");
            if (more.Visibility != Visibility.Visible)
                throw new InvalidOperationException("No remaining tracks");
            // Trigger the real viewport check, as scrolling to the end of a disc does.
            more.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false });
            await Task.Delay(350);
        }
        else if (action is "estimated" or "fixed")
        {
            // Negative control of the prior layout algorithm, only on the owned
            // synthetic Test view. Normal product views always use exact batches.
            scroll.ChangeView(null, 0, null, true);
            foreach (var list in FixtureElements<ItemsRepeater>(view))
                list.Layout = action == "estimated" ? new StackLayout() : new StableTrackLayout();
            await Task.Delay(500);
        }
        else if (action == "jump")
        {
            view.TracksForFixture(1);
            await Task.Delay(300);
        }
        else if (action == "close")
        {
            var nodes = FixtureElements<FrameworkElement>(shell.DetailsPage).ToArray();
            var host = nodes.OfType<ContentControl>().Single(x => x.Name == "RelatedMediaHost");
            host.Content = musicScrollPreviousBody;
            host.Visibility = Visibility.Collapsed;
            nodes.Single(x => x.Name == "DetailsRoot").Visibility = Visibility.Visible;
            view.Dispose();
            musicScrollFixture = null;
            musicScrollPreviousBody = null;
        }
        else if (action is not ("open" or "inspect" or "replay" or "offset" or "disc" or "track" or
            "jump" or "more" or "estimated" or "fixed"))
            throw new InvalidDataException();
        await output.WriteAsync("music-scroll-evidence.json", new
        {
            action,
            view = view.Evidence,
            extent = scroll.ExtentHeight,
            range = scroll.ScrollableHeight,
            offset = scroll.VerticalOffset,
            viewport = scroll.ViewportHeight,
            isolatedTest = true,
            productionAccess = false
        });
    }

    private void CheckMusicHost(MusicBrainzAlbumView view)
    {
        var nodes = FixtureElements<FrameworkElement>(shell.DetailsPage).ToArray();
        var host = nodes.OfType<ContentControl>().Single(x => x.Name == "RelatedMediaHost");
        if (!view.IsLoaded || host.Visibility != Visibility.Visible || !ReferenceEquals(host.Content, view) ||
            nodes.Single(x => x.Name == "DetailsRoot").Visibility != Visibility.Collapsed)
            throw new InvalidOperationException("Expected only the isolated music body.");
    }

    private async Task RecordMusicBottomDisclosureAsync(ScrollViewer scroll)
    {
        var album = (StackPanel)scroll.Content;
        var sources = album.Children.OfType<SmoothExpander>()
            .Single(x => AutomationProperties.GetAutomationId(x) == "MusicAlbumSources");
        var sourceBody = (StackPanel)sources.Content;
        var evidence = sourceBody.Children.OfType<SmoothExpander>().Single();
        var checks = new List<object>();
        var motionEnabled = InteractionMotion.Enabled;
        var passed = true;

        foreach (var group in new[] { evidence, sources })
        {
            sources.IsExpanded = evidence.IsExpanded = true;
            await Task.Delay(380);
            scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
            await Task.Delay(130);
            var frames = new List<(double Height, double Offset, double Range)>();
            void Record() => frames.Add((group.ActualHeight, scroll.VerticalOffset, scroll.ScrollableHeight));
            EventHandler<object> render = (_, _) => Record();
            Record();
            CompositionTarget.Rendering += render;
            try
            {
                group.IsExpanded = false;
                await Task.Delay(380);
            }
            finally
            {
                CompositionTarget.Rendering -= render;
            }
            Record();

            var start = frames[0];
            var end = frames[^1];
            var heightChange = start.Height - end.Height;
            var offsetChange = start.Offset - end.Offset;
            var heightSteps = frames.Zip(frames.Skip(1), (a, b) => Math.Abs(a.Height - b.Height)).ToArray();
            var offsetSteps = frames.Zip(frames.Skip(1), (a, b) => Math.Abs(a.Offset - b.Offset)).ToArray();
            var interiorHeights = frames.Select(x => Math.Round(x.Height)).Distinct()
                .Count(x => x > end.Height + 2 && x < start.Height - 2);
            var motionPass = motionEnabled
                ? interiorHeights >= 3 && heightSteps.Max() < heightChange * .7 && offsetSteps.Max() < offsetChange * .8
                : interiorHeights == 0;
            var sectionPassed = heightChange > 40 && offsetChange > 40 && Math.Abs(start.Offset - start.Range) < 2
                && Math.Abs(end.Offset - end.Range) < 2 && !group.ContentShown && motionPass;
            passed &= sectionPassed;
            checks.Add(new
            {
                header = group.Header,
                sectionPassed,
                heightChange,
                offsetChange,
                interiorHeights,
                maxHeightStep = heightSteps.Max(),
                maxOffsetStep = offsetSteps.Max(),
                frames = frames.Select(x => new { x.Height, x.Offset, x.Range }).ToArray()
            });
        }

        await output.WriteAsync("music-bottom-disclosure.json", new { motionEnabled, passed, checks });
        if (!passed)
            throw new InvalidOperationException("The album bottom and collapsing section did not move together.");
    }

    private sealed class MusicScrollData(int count) : IBangumiSubjectDetailsReader, IMusicBrainzReader
    {
        private const string Release = "11111111-2222-4333-8444-555555555555",
            Group = "22222222-3333-4444-8555-666666666666";

        private static MusicBrainzReleaseCandidate Candidate =>
            new(Release, Group, "合成音乐滚动验证", "合成音乐人", "2004-08-13", "JP", "Official", null, [], 3, null);
        private MusicBrainzAlbum Album => new(Candidate, "合成音乐滚动验证", "Album", ["Soundtrack"],
            Enumerable.Range(1, 3).Select(d => new MusicBrainzDisc(d, "", "CD", Enumerable.Range(1,
                d == 1 ? count : d == 2 ? 17 : 19).Select(n => new MusicBrainzTrack(n, n.ToString(), n % 7 == 0
            ? "用于换行验证的长曲目名称：在雨季结束之前寻找失去名字的旅人 / Long track title for scrolling regression"
            : "合成曲目 " + n, "合成音乐人", 123000, null, [new("composer", "合成作曲者", null)])).ToImmutableArray()))
            .ToImmutableArray(), [], null, DateTimeOffset.UtcNow);

        public Task<BangumiSubjectDetailsResult> LoadAsync(string id, BangumiRelationKind kind,
            bool refresh, CancellationToken cancellation) =>
                Task
                    .FromResult(new BangumiSubjectDetailsResult(new(id, kind, "合成音乐滚动验证",
                        "Synthetic scrolling album", null,
                        string.Join("\n\n", Enumerable.Repeat("隔离测试简介，用于核对曲目后方阅读区域。此数据不会写入正式书架。", 5)),
                        "2004-08-13", null, null, null, null, DateTimeOffset.UtcNow), false, false, null));

        public Task<MusicBrainzMatchResult> SearchAsync(MusicAlbumSource source, bool refresh,
            CancellationToken token) => MatchAsync(source, refresh, token);

        public Task<MusicBrainzMatchResult> MatchAsync(MusicAlbumSource source, bool refresh,
            CancellationToken cancellation)
        {
            var context = MediaIdentityContext.From(source);
            MediaIdentityDecisionDocument saved = new(context.Anchor, 1,
                [new(MediaIdentityDecisionRules.Target(Release),
                MediaIdentityDecisionKind.Confirmed, context, "Release", Group, DateTimeOffset.UtcNow,
                MediaIdentityDecisionOrigin.User, "Fixture")]);
            return Task.FromResult(new MusicBrainzMatchResult(new([Candidate], 1, false, null, null),
                null, saved, false, false, null));
        }

        public Task<MusicBrainzAlbumResult> LoadAlbumAsync(string id, bool refresh, CancellationToken cancellation) =>
            Task.FromResult(new MusicBrainzAlbumResult(Album, false, false, null));

        public Task<MusicBrainzSearchResult> EditionsAsync(string id, CancellationToken cancellation) =>
            Task.FromResult(new MusicBrainzSearchResult([Candidate], 1, false, null, null));

        public Task<MediaIdentityDecisionDocument> ConfirmAsync(MusicAlbumSource source,
            MusicBrainzAlbum album, long expectedRevision, CancellationToken cancellation) =>
            Task.FromException<MediaIdentityDecisionDocument>(
                new InvalidOperationException("No fixture identity writes"));
    }
}
