using System.Text.Json;
using Microsoft.UI.Xaml.Media;
using TheOrder.Domain;
using TheOrder.WinUI.Views;
using Windows.Foundation;
using TheOrder.Presentation;

namespace TheOrder.WinUI;

internal sealed class ArtworkRegression(MainWindow shell, ContentControl contentHost, FixtureFiles output)
{
    private static WorkMetadata ArtworkRegressionWork() =>
        new("200", "True Colors -memories of the abyss-", "True Colors -memories of the abyss-",
        [], null, null, null, null, "", "2025-12-26", null, ["MELLOW"], [],
        [new("vndb", 6.9, 10, null), new("bangumi", 7.2, 10, null), new("erogamescape", 72, 100, null)],
        [], [], null, null, "2026-10-20T00:00:00Z");

    internal async Task ShowDetailsAsync(string label)
    {
        if (!output.Active ||
            !FixtureFiles.ValidLabel(label))
            throw new InvalidOperationException("Bounded Test required.");
        contentHost.Content = shell.DetailsPage;
        await Task.Delay(120);
        var result = await shell.DetailsPage.AuditArtworkLayoutAsync(ArtworkRegressionWork(), new ArtworkRegressionImages());
        await output.WriteAsync("details-" + label + ".json", result);
    }

    // Bounded, synthetic WinUI regression. No library, filesystem, account or network input.
    internal async Task RunAsync()
    {
        if (!output.Active)
            throw new InvalidOperationException("Isolated visual Test required.");
        var previous = contentHost.Content;
        var content = new StackPanel { Spacing = 18, Padding = new Thickness(20) };
        contentHost.Content = new ScrollViewer { Content = content };
        var work = ArtworkRegressionWork();
        var facts = new CatalogFactsView();
        facts.SetWork(work, work.Title);
        content.Children.Add(facts);
        var samples = new List<object>();
        int overlaps = 0;
        await Task.Delay(100);
        content.UpdateLayout();
        foreach (var compact in new[] { false, true })
            foreach (var dense in new[] { false, true })
            {
                facts.Compact = compact;
                facts.Dense = dense;
                // The final natural width is pixel-rounded by ancestors. Exercise that boundary,
                // as well as the full constrained width, rather than only integer-size panels.
                for (double width = 180; width <= 560; width += 13.25)
                {
                    facts.Width = width;
                    facts.HorizontalAlignment = HorizontalAlignment.Left;
                    content.UpdateLayout();
                    await Task.Delay(1);
                    var desired = facts.DesiredSize;
                    foreach (var finalWidth in new[] { width, Math.Max(1, desired.Width - .2) })
                    {
                        facts.Width = finalWidth;
                        content.UpdateLayout();
                        await Task.Delay(1);
                        var (collisions, _, leaves) = VisualTree.MeasureText(facts);
                        overlaps += collisions;
                        if (collisions > 0 && samples.Count < 12)
                            samples.Add(new { compact, dense, width, finalWidth, desired, collisions, leaves });
                    }
                }
            }
        content.Children.Remove(facts);
        // A text/link group can be arranged a fraction of a DIP narrower than its
        // natural measure at a rasterized ancestor. It must not introduce a new row
        // after its parent has already reserved a single row of height.
        var roundFlow = new TagFlowPanel { HorizontalSpacing = 6, VerticalSpacing = 2, UseLayoutRounding = false };
        roundFlow.Children.Add(new Border { Width = 84.375, Height = 18, UseLayoutRounding = false });
        roundFlow.Children.Add(new Border { Width = 66.25, Height = 18, UseLayoutRounding = false });
        var roundedSlot = new ArtworkRoundedSlot { Child = roundFlow };
        content.Children.Add(roundedSlot);
        content.UpdateLayout();
        await Task.Delay(10);
        content.UpdateLayout();
        var rounding = new
        {
            desiredHeight = roundFlow.DesiredSize.Height,
            secondY = roundFlow.Children[1].TransformToVisual(roundFlow).TransformPoint(new Point()).Y
        };
        bool roundingFits = rounding.secondY < .5;
        content.Children.Remove(roundedSlot);
        var cards = new TagFlowPanel
        {
            HorizontalSpacing = 10,
            CardWidth = 330,
            FillRow = true,
            Children = { new Border { Height = 20, MinWidth = 1 }, new Border { Height = 20, MinWidth = 1 } }
        };
        content.Children.Add(cards);
        bool cardsFit = true;
        foreach (var width in new[] { 671, 992, 670 })
        {
            cards.Width = width;
            content.UpdateLayout();
            var second = cards.Children[1].TransformToVisual(cards).TransformPoint(new Point());
            var first = ((FrameworkElement)cards.Children[0]).ActualWidth;
            cardsFit &= second.Y < .5 && Math.Abs(second.X - first - 10) < 1
                && Math.Abs(second.X + ((FrameworkElement)cards.Children[1]).ActualWidth - width) < 1;
        }
        content.Children.Remove(cards);
        bool coverRecycled = await AuditCoverRecyclingAsync(content);
        var frame = new Grid { Width = 880, HorizontalAlignment = HorizontalAlignment.Left };
        frame.RowDefinitions.Add(new() { Height = GridLength.Auto });
        frame.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var pipeline = new ArtworkRegressionImages();
        var stage = new ArtworkStage
        {
            Images = pipeline,
            AdaptiveLandscape = true,
            NaturalLandscape = true,
            StageCornerRadius = 8,
            Variant = StageVariant.Unrefracted
        };
        var overlay = new Grid();
        var title = new TextBlock
        {
            Text = work.Title,
            FontSize = 28,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        };
        facts = new CatalogFactsView();
        facts.SetWork(work, work.Title);
        var text = new StackPanel { Spacing = 5 };
        text.Children.Add(title);
        text.Children.Add(facts);
        text.Children.Add(new TextBlock { Text = "当前状态 · 未设置    未评分" });
        var plate = new Border
        {
            Child = text,
            MaxWidth = 620,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom
        };
        stage.Plate = plate;
        overlay.Children.Add(plate);
        frame.Children.Add(stage);
        frame.Children.Add(overlay);
        content.Children.Add(frame);
        BannerChoice? choice = null;
        void Layout()
        {
            if (frame.ActualWidth < 1) return;
            HeroTitleLayout.Fit(title, plate, frame.ActualWidth, false);
            BannerFrameLayout.Apply(frame, stage, overlay, plate, choice);
        }
        stage.SourceChanged += Layout;
        frame.SizeChanged += (_, _) => Layout();
        stage.SetPolicy(true, false, MaterialMode.Standard);
        choice = new(new("synthetic-scene"), "", 1, "fixture") { Width = 1600, Height = 900 };
        stage.CoverKey = choice.Key;
        await Task.Delay(180);
        Layout();
        content.UpdateLayout();
        bool VisibleImage() => VisualTree.Descendants(stage).OfType<Image>()
            .Any(i => i.Source is not null && i.Visibility == Visibility.Visible);
        var normal = new { artworkVisible = VisibleImage(), state = stage.Evidence };
        stage.SetPolicy(false, false, MaterialMode.Standard);
        content.UpdateLayout();
        await Task.Delay(80);
        var effectsOff = new { artworkVisible = VisibleImage(), state = stage.Evidence };
        stage.SetPolicy(true, false, MaterialMode.Opaque);
        content.UpdateLayout();
        await Task.Delay(80);
        var opaque = new { artworkVisible = VisibleImage(), state = stage.Evidence };
        stage.SetPolicy(true, true, MaterialMode.Advanced);
        content.UpdateLayout();
        await Task.Delay(80);
        var highContrast = new { artworkVisible = VisibleImage(), state = stage.Evidence };
        stage.SetPolicy(true, false, MaterialMode.Standard);
        choice = choice with { Key = new("synthetic-missing") };
        stage.CoverKey = choice.Key;
        await Task.Delay(150);
        Layout();
        content.UpdateLayout();
        var missing = new
        {
            collapsed = stage.Visibility == Visibility.Collapsed && stage.Height == 0,
            stage.Height,
            state = stage.Evidence
        };
        stage.CoverKey = null;
        choice = choice with { Key = new("synthetic-scene") };
        stage.CoverKey = choice.Key;
        await Task.Delay(150);
        Layout();
        content.UpdateLayout();
        var recovery = new { artworkVisible = VisibleImage(), state = stage.Evidence };
        var delayed = new ArtworkDelayedImages(pipeline);
        stage.Images = delayed;
        choice = choice with { Key = new("synthetic-delayed") };
        stage.CoverKey = choice.Key;
        choice = choice with { Key = new("synthetic-scene") };
        stage.CoverKey = choice.Key;
        delayed.Complete();
        await Task.Delay(80);
        content.UpdateLayout();
        var afterLate = JsonSerializer.SerializeToElement(stage.Evidence);
        bool lateIgnored = afterLate.GetProperty("loadedCoverKey").GetString() == "synthetic-scene" && VisibleImage();
        stage.Images = new ArtworkUpgradeFailureImages(pipeline);
        stage.DecodeEdge = ArtworkSizing.MaximumEdge;
        stage.SetPolicy(true, false, MaterialMode.Opaque);
        await Task.Delay(80);
        Layout();
        content.UpdateLayout();
        var upgrade = JsonSerializer.SerializeToElement(stage.Evidence);
        bool upgradeRetained = VisibleImage() && !upgrade.GetProperty("imageFailed").GetBoolean() &&
            stage.Visibility == Visibility.Visible;
        stage.Images = pipeline;
        stage.DecodeEdge = 512;
        stage.SetPolicy(true, false, MaterialMode.Standard);
        var report = new
        {
            passed = cardsFit && coverRecycled && overlaps == 0 && roundingFits && normal.artworkVisible &&
                effectsOff.artworkVisible && opaque.artworkVisible && !highContrast.artworkVisible &&
                missing.collapsed && recovery.artworkVisible && lateIgnored && upgradeRetained,
            overlaps,
            samples,
            rounding,
            roundingFits,
            cardsFit,
            coverRecycled,
            normal,
            effectsOff,
            opaque,
            highContrast,
            missing,
            recovery,
            lateIgnored,
            upgradeRetained,
            afterLate,
            upgrade,
            synthetic = true,
            productionRead = false,
            networkUsed = false,
            previousPage = previous?.GetType().Name
        };
        await output.WriteAsync("artwork-regression.json", report);
        // Retain this owned synthetic scene for optional window screenshots. Navigation replaces it.
    }

    private static async Task<bool> AuditCoverRecyclingAsync(Panel content)
    {
        var images = new ArtworkRegressionImages();
        var delayed = new ArtworkDelayedImages(images);
        var cover = new CoverPresenter
        {
            Width = 120,
            Height = 160,
            Pipeline = delayed,
            SourceKey = new("synthetic-scene")
        };
        TaskCompletionSource? loaded = null, unloaded = null;
        cover.Loaded += (_, _) => loaded?.TrySetResult();
        cover.Unloaded += (_, _) => unloaded?.TrySetResult();
        var timeout = TimeSpan.FromSeconds(3);
        async Task Mount()
        {
            loaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
            content.Children.Add(cover);
            await loaded.Task.WaitAsync(timeout);
            content.UpdateLayout();
        }
        async Task Unmount()
        {
            unloaded = new(TaskCreationOptions.RunContinuationsAsynchronously);
            content.Children.Remove(cover);
            await unloaded.Task.WaitAsync(timeout);
        }

        await Mount();
        await cover.PendingImage.WaitAsync(timeout);
        bool firstImage = cover.HasImage && ToolTipService.GetToolTip(cover) is null;
        await Unmount();
        bool detached = !cover.HasImage && ToolTipService.GetToolTip(cover) is null;
        cover.SourceKey = new("synthetic-delayed");
        detached &= ToolTipService.GetToolTip(cover) is null;
        await Mount();
        var pending = cover.PendingImage;
        var loadingTip = ToolTipService.GetToolTip(cover);
        bool loading = cover.SourceStatus == "loading" && loadingTip is not null && !pending.IsCompleted;
        await Unmount();
        delayed.Complete();
        await pending.WaitAsync(timeout);
        bool ignored = !cover.HasImage && Equals(loadingTip, ToolTipService.GetToolTip(cover));
        cover.SourceKey = new("synthetic-poster-retry");
        await Mount();
        await cover.PendingImage.WaitAsync(timeout);
        bool failed = !cover.HasImage && ToolTipService.GetToolTip(cover) is not null;
        cover.RetryFailed();
        await cover.PendingImage.WaitAsync(timeout);
        bool recovered = cover.HasImage && ToolTipService.GetToolTip(cover) is null;
        await Unmount();
        var actions = new StackPanel();
        var media = new RelatedCover(cover, "test", "test-backup", actions, "TestRetry");
        media.Show("https://images.example/broken", "https://images.example/synthetic-scene");
        await Mount();
        await cover.PendingImage.WaitAsync(timeout);
        bool fallback = media.UsingBackup && cover.HasImage &&
            cover.SourceKey?.RemoteUri?.OriginalString == "https://images.example/synthetic-scene";
        media.Show(
            "https://images.example/broken"); // Same failed URL but this selection no longer permits the bridge image.
        await cover.PendingImage.WaitAsync(timeout);
        bool retry = !media.UsingBackup && !cover.HasImage &&
            actions.Children.Single().Visibility == Visibility.Visible;
        media.Show("https://images.example/broken", "https://images.example/synthetic-scene");
        await cover.PendingImage.WaitAsync(timeout);
        fallback &= media.UsingBackup && cover.HasImage;
        await Unmount();
        return firstImage && detached && loading && ignored && failed && recovered && fallback && retry;
    }

    private sealed class ArtworkRegressionImages : IImagePipeline
    {
        private readonly RasterPixels scene = Scene();
        private int retryLoads;
        private int posterLoads;

        private static RasterPixels Scene()
        {
            const int width = 640, height = 360;
            var bytes = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int p = (y * width + x) * 4;
                    bytes[p] = (byte)(100 + x / 5);
                    bytes[p + 1] = (byte)(60 + y / 3);
                    bytes[p + 2] = (byte)(35 + x / 7);
                    bytes[p + 3] = 255;
                }
            return new(width, height, bytes);
        }

        public Task<ImageResult> LoadAsync(ImageAddress? key, int edge, CancellationToken cancellation) =>
            Task.FromResult(new ImageResult(key?.Key == "synthetic-scene" ||
                key?.RemoteUri?.OriginalString == "https://images.example/synthetic-scene" ||
                key?.Key == "synthetic-retry" && ++retryLoads > 1 || key?.Key == "synthetic-poster-retry" &&
                    ++posterLoads > 1
                ? scene
                : null, "synthetic-regression"));

        public ImageMetrics Metrics => new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ArtworkRoundedSlot : Panel
    {
        internal UIElement Child { set => Children.Add(value); }

        protected override Size MeasureOverride(Size availableSize)
        {
            Children[0].Measure(new Size(500, double.PositiveInfinity));
            return Children[0].DesiredSize;
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var size = Children[0].DesiredSize;
            Children[0].Arrange(new Rect(0, 0, size.Width - .2, size.Height));
            return finalSize;
        }
    }

    private sealed class ArtworkDelayedImages(IImagePipeline fallback) : IImagePipeline
    {
        private readonly TaskCompletionSource<ImageResult> pending =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ImageResult> LoadAsync(ImageAddress? key, int edge, CancellationToken cancellation) =>
            key?.Key == "synthetic-delayed"
            ? pending.Task
            : fallback.LoadAsync(key, edge, cancellation);

        internal void Complete() => pending.SetResult(new(new RasterPixels(2, 2, new byte[16]), "deliberately-late"));

        public ImageMetrics Metrics => fallback.Metrics;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class ArtworkUpgradeFailureImages(IImagePipeline fallback) : IImagePipeline
    {
        public Task<ImageResult> LoadAsync(ImageAddress? key, int edge, CancellationToken cancellation) =>
            edge >= ArtworkSizing.MaximumEdge
                ? Task.FromResult(new ImageResult(null, "unavailable"))
                : fallback.LoadAsync(key, edge, cancellation);

        public ImageMetrics Metrics => fallback.Metrics;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // Reachable only from the existing isolated Test command fixture. Observe
    // actual composition ticks around navigation; never run a game or edit data.
    internal async Task<object> AuditHeroFramesAsync(string? gameId)
    {
        if (string.IsNullOrWhiteSpace(gameId) || !shell.ViewModel.Items.Any(item => item.Id == gameId))
            throw new InvalidDataException("An existing Test library item is required.");
        var samples = new List<object>(120);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        void Sample(object? sender, object args)
        {
            if (samples.Count < 120)
                samples.Add(new
                {
                    milliseconds = clock.ElapsedMilliseconds,
                    detailsActive = ReferenceEquals(contentHost.Content, shell.DetailsPage),
                    state = shell.DetailsPage.FramePresentationEvidence
                });
        }
        CompositionTarget.Rendering += Sample;
        try
        {
            await shell.Navigate(WorkspacePage.Details, gameId);
            await Task.Delay(1500);
        }
        finally
        {
            CompositionTarget.Rendering -= Sample;
        }
        return new { gameId, samples, final = shell.DetailsPage.FramePresentationEvidence };
    }
}
