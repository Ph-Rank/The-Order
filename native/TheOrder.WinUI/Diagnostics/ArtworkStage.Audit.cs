using Microsoft.UI.Xaml.Media;

namespace TheOrder.WinUI.Views;

public sealed partial class ArtworkStage
{
    internal object Evidence
    {
        get
        {
            var plateBounds = PlateRect();
            return new
            {
                effective = Effective,
                presentationReady = PresentationReady,
                currentPresentation = HasCurrentPresentation,
                imageFailed,
                mode = Mode.ToString(),
                variant = Variant.ToString(),
                configuration = Variant switch
                {
                    StageVariant.Clear => ClearConfiguration,
                    StageVariant.Unrefracted => UnrefractedConfiguration,
                    _ => ContinuousConfiguration
                },
                refractionDepth = lastFrame.Optics.Z,
                dispersion = lastFrame.Optics.W,
                gloss = lastFrame.Lighting.X,
                edgeDensity = lastFrame.Material.W,
                naturalLandscape = NaturalLandscape,
                detachedPlate = DetachedPlate,
                sourceWidth = SourceWidth,
                sourceHeight = SourceHeight,
                visibility = Visibility.ToString(),
                layoutWidth = double.IsFinite(Width) ? Width : (double?)null,
                layoutHeight = double.IsFinite(Height) ? Height : (double?)null,
                coverKey,
                loadedCoverKey = pixelsKey,
                fallbackPresent = fallbackArt.Source is not null,
                fallbackVisible = fallbackArt.Visibility == Visibility.Visible,
                plateBrush = Plate?.Background?.GetType().Name,
                plate = new
                {
                    x = plateBounds.X,
                    y = plateBounds.Y,
                    width = plateBounds.Width,
                    height = plateBounds.Height,
                    insideFrame = plateBounds.X >= -.5 && plateBounds.Y >= -.5 && plateBounds.X +
                        plateBounds.Width <= ActualWidth + .5 && plateBounds.Y + plateBounds.Height <= ActualHeight + .5
                },
                backgroundColor = (Background as SolidColorBrush)?.Color.ToString(),
                plateColor = (Plate?.Background as SolidColorBrush)?.Color.ToString(),
                loaded,
                actualTheme = ActualTheme.ToString(),
                requestedTheme = RequestedTheme.ToString(),
                containBackdrop,
                adaptiveLandscape = AdaptiveLandscape,
                imageOpacity = fallbackArt.Opacity,
                decodeEdge = DecodeEdge,
                polarity = Polarity.ToString(),
                ambientSigma = AmbientSigma,
                allowed,
                highContrast,
                rendererActive = optical is not null,
                panelVisible = panel.Visibility == Visibility.Visible,
                sceneRevisions = SceneRevisions,
                draws = Draws,
                frostPasses = FrostPasses,
                renderersCreated = RenderersCreated,
                renderersReleased = RenderersReleased,
                cachedFrames = frames.Count,
                frameCacheBytes = frames.Bytes,
                frameCacheHits = frameHits,
                diskFrameHits,
                indexedFrameHits,
                sourceRequests,
                showingCachedFrame = IsShowingCachedFrame,
                sourceBytes = optical?.SourceBytes ?? 0,
                frostBytes = optical?.FrostBytes ?? 0,
                coverLoaded = pixelsKey is not null && pixelsKey == coverKey,
                failure = LastFailure,
                attached = subscribedRoot is not null,
                retirementPending
            };
        }
    }

    // Invoked only by the isolated visual Test fixture, never by normal UI or Production.
    internal async Task<object> AuditLifecycleAsync()
    {
        if (!loaded || surface != Surface.Glass || !HasCurrentPresentation || Images is null || coverKey is null)
            throw new InvalidOperationException("Audit requires a settled advanced stage");
        var savedImages = Images;
        var savedKey = coverKey;
        var savedMode = Mode;
        var savedAllowed = allowed;
        var savedContrast = highContrast;
        try
        {
            CoverKey = null;
            var invalidation = optical is null && panel.Visibility == Microsoft.UI.Xaml.Visibility.Collapsed &&
                fallbackArt.Source is null;
            var invalidated = Evidence;
            CoverKey = savedKey;
            SetPolicy(false, false, MaterialMode.Standard);
            var safety = surface == Surface.Opaque && optical is null && Plate?.Background is not AcrylicBrush;
            var blocked = Evidence;
            SetPolicy(true, true, MaterialMode.Advanced);
            var contrast = surface == Surface.HighContrast && optical is null &&
                fallbackArt.Visibility == Microsoft.UI.Xaml.Visibility.Collapsed;
            var highContrastEvidence = Evidence;
            Images = new MissingAuditImages();
            SetPolicy(true, false, MaterialMode.Auto);
            CoverKey = new("isolated-missing-artwork");
            await Task.Delay(80);
            var missingImage = PresentationReady && HasCurrentPresentation && imageFailed && optical is null
                && Plate?.Background is SolidColorBrush { Color.A: > 0 };
            var missingImageEvidence = Evidence;
            // An intentionally cancellation-ignoring completion proves the consumer's lease guard,
            // rather than relying on cooperative decoders. No global cache/source is changed.
            var delayed = new DelayedAuditImages();
            Images = delayed;
            SetPolicy(true, false, MaterialMode.Advanced);
            CoverKey = new("isolated-stage-audit");
            var pendingImage = !PresentationReady && !HasCurrentPresentation;
            ReleaseBeforeLeave();
            var createdAtLeave = RenderersCreated;
            delayed.Result.SetResult(new(new RasterPixels(2, 2, new byte[16]), "audit"));
            await Task.Delay(80);
            var lateCompletion = optical is null && pixelsKey is null && !loaded && subscribedRoot is null
                && !PresentationReady &&
                RenderersCreated == createdAtLeave;
            var released = Evidence;
            return new
            {
                passed = invalidation && safety && contrast && missingImage && pendingImage && lateCompletion,
                invalidation,
                safety,
                contrast,
                missingImage,
                pendingImage,
                lateCompletion,
                invalidated,
                blocked,
                highContrastEvidence,
                missingImageEvidence,
                released
            };
        }
        finally
        {
            Images = savedImages;
            CoverKey = savedKey;
            SetPolicy(savedAllowed, savedContrast, savedMode);
            Reattach();
        }
    }

    private sealed class DelayedAuditImages : IImagePipeline
    {
        internal readonly TaskCompletionSource<ImageResult> Result =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<ImageResult> LoadAsync(ImageAddress? key, int edge, CancellationToken cancellation) => Result.Task;

        public ImageMetrics Metrics => new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class MissingAuditImages : IImagePipeline
    {
        public Task<ImageResult> LoadAsync(ImageAddress? key, int edge, CancellationToken cancellation) =>
            Task.FromResult(new ImageResult(null, "audit-missing"));

        public ImageMetrics Metrics => new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
