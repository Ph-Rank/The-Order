using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using TheOrder.Platform.Windows;
using TheOrder.Presentation;
using TheOrder.WinUI.Materials;

namespace TheOrder.WinUI.Views;

public sealed partial class ArtworkStage
{
    // Disk and memory cache the same final pixels. The index is available before
    // decoding the original. Never display a hit until the plate has been arranged.
    private const int HeroFrameRenderVersion = 1;

    private readonly record struct FrameIndex(string Artwork, int Width, double Scale,
        ElementTheme Theme, StageVariant Variant, float Sigma)
    {
        public string StorageKey()
        {
            var optics = OpticalProfile.Daily;
            return FormattableString.Invariant(
                $"{HeroFrameRenderVersion}/{Artwork}/{Width}/{Scale:R}/{Theme}/{Variant}/{Sigma:R}/{optics.BevelWidth:R}/{optics.Depth:R}/{optics.Gloss:R}");
        }
    }

    private readonly record struct FrameKey(FrameIndex Index, int Height, int ImageEdge, string Geometry,
        StagePolarity Polarity)
    {
        public string LegacyLayout()
        {
            var optics = OpticalProfile.Daily;
            return FormattableString.Invariant(
                $"{HeroFrameRenderVersion}/{Geometry}/{Index.Width}/{Height}/{Index.Scale:R}/{Index.Theme}/{Index.Variant}/{Polarity}/{Index.Sigma:R}/{optics.BevelWidth:R}/{optics.Depth:R}/{optics.Gloss:R}");
        }
    }

    private sealed record CachedFrame(FrameIndex Index, HeroFrameLayout Layout, WriteableBitmap Bitmap);

    private readonly RecentCache<FrameIndex, CachedFrame> frames = new(4, 48L * 1024 * 1024);
    private readonly PageRequest frameRead = new();
    private FrameIndex? indexAttempt;
    private FrameKey? legacyAttempt;
    private CachedFrame? restoredFrame;
    private Image? frameImage;
    private FrameKey? pendingFrame;
    private int readAttempts;
    private byte[]? frameReadback;
    private long frameHits, diskFrameHits, indexedFrameHits, sourceRequests;
    private bool firstDrawQueued;
    private long firstDrawRevision;

    internal IsolatedHeroFrameCache? FrameDiskCache { get; set; }
    internal bool IsShowingCachedFrame { get; private set; }

    private (int Width, int Height) FramePixelSize(float scale) =>
        ((int)Math.Ceiling(ActualWidth * scale), (int)Math.Ceiling(ActualHeight * scale));

    private FrameIndex? CurrentIndex()
    {
        if (FrameDiskCache is null || !NaturalLandscape || DetachedPlate || coverKey is null)
            return null;
        var scale = XamlRoot?.RasterizationScale ?? 1;
        return new(coverKey.Key, FramePixelSize((float)scale).Width, scale, ActualTheme, Variant, AmbientSigma);
    }

    private FrameKey? CurrentFrameKey() => pixelsKey == coverKey && CurrentIndex() is { } index
        ? new(index, FramePixelSize((float)index.Scale).Height, loadedImageEdge, CurrentGeometry(), Polarity) : null;

    private bool Fits(CachedFrame frame) => frame.Index == CurrentIndex()
        && frame.Bitmap.PixelHeight == FramePixelSize((float)frame.Index.Scale).Height
        && frame.Layout.Geometry == CurrentGeometry();

    private bool TryRestoreFrame(bool afterLayout)
    {
        if (CurrentIndex() is not { Width: > 0 } index) return false;
        if (indexAttempt != index)
        {
            CancelFrameRead();
            indexAttempt = index;
            if (frames.Get(index) is { } warm)
                Prepare(warm);
            else
            {
                var disk = FrameDiskCache!;
                _ = ReadFrameAsync(token => disk.ReadAsync(index.StorageKey(), index.Width, token), image =>
                {
                    if (CurrentIndex() == index)
                        Prepare(new(index, image.Layout, DisplayBitmaps.Create(image.Pixels)));
                });
                return true;
            }
        }
        if (restoredFrame is not { } frame) return frameRead.Pending && legacyAttempt is null;
        if (!Fits(frame))
        {
            if (!afterLayout)
            {
                QueueFirstGlassDraw();
                return true;
            }
            ClearCachedFrame();
            return false;
        }
        if (!IsShowingCachedFrame)
        {
            if (!ReferenceEquals(frames.Peek(index), frame))
            {
                Remember(frame);
                diskFrameHits++;
                indexedFrameHits++;
            }
            ShowFrame(frame);
        }
        else SetPresentationReady(true);
        return true;

        void Prepare(CachedFrame candidate)
        {
            restoredFrame = candidate;
            // Reconstruct dimensions and placement without decoding the original.
            SourceChanged?.Invoke();
        }
    }

    // Pixel-keyed files predate the index. A hit is promoted through the same
    // path as a freshly rendered frame, only after exact source and layout checks.
    private bool TryLoadLegacyFrame()
    {
        if (FrameDiskCache is not { } cache || originalLandscape is not { } artwork ||
            CurrentFrameKey() is not { } key ||
            !IsolatedHeroFrameCache.Fits(key.Index.Width, key.Height) || PlateRect() is not
            {
                Width: >= 64,
                Height: >= 64
            })
            return false;
        if (legacyAttempt == key) return frameRead.Pending;
        if (key.ImageEdge < RequiredImageEdge()) return false;
        legacyAttempt = key;
        _ = ReadFrameAsync(token => cache.ReadAsync(key.LegacyLayout(), artwork, key.Index.Width, key.Height, token),
            image =>
            {
                if (CurrentFrameKey() != key || !ReferenceEquals(originalLandscape, artwork)) return;
                StoreFrame(key, artwork, image);
                diskFrameHits++;
            });
        return true;
    }

    private async Task ReadFrameAsync<T>(Func<CancellationToken, Task<T?>> read, Action<T> accept) where T : class
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        T? hit = null;
        await frameRead.RunAsync(async token => hit = await read(token).WaitAsync(token), error =>
        {
            if (error is not null and not OperationCanceledException) App.TraceVisualFailure(error);
            if (!loaded || EffectiveMode() != Surface.Glass || DetachedPlate || optical is not null) return;
            if (error is null && hit is not null)
            {
                try
                {
                    accept(hit);
                }
                catch (Exception failure)
                {
                    ClearCachedFrame();
                    App.TraceVisualFailure(failure);
                }
            }
            Refresh();
        }, budget.Token);
    }

    private void CancelFrameRead()
    {
        indexAttempt = null;
        legacyAttempt = null;
        frameRead.Cancel();
        ClearCachedFrame();
    }

    private bool TryShowCachedFrame()
    {
        if (CurrentIndex() is not { } index || frames.Peek(index) is not { } frame || !Fits(frame))
            return false;
        if (optical is not null) Release();
        if (retirementPending) return false;
        indexAttempt = index;
        frames.Get(index);
        ShowFrame(frame);
        return true;
    }

    private void ShowFrame(CachedFrame frame)
    {
        CancelFirstGlassDraw();
        CancelSource();
        restoredFrame = frame;
        Polarity = frame.Layout.LightPlate ? StagePolarity.Lift : StagePolarity.Deepen;
        frameImage ??= new Image { Stretch = Stretch.Fill, IsHitTestVisible = false };
        if (!artworkLayers.Children.Contains(frameImage)) artworkLayers.Children.Add(frameImage);
        frameImage.Source = frame.Bitmap;
        frameImage.Visibility = Visibility.Visible;
        IsShowingCachedFrame = true;
        frameHits++;
        ApplyLayers();
        FinishGlassFrame();
    }

    private void ClearCachedFrame()
    {
        restoredFrame = null;
        if (!IsShowingCachedFrame) return;
        IsShowingCachedFrame = false;
        frameImage!.Source = null;
        frameImage.Visibility = Visibility.Collapsed;
        SetPresentationReady(false);
    }

    // Let the readable title preview get a frame before a cold device/scene
    // setup. A warm frame can be shown during layout without scheduling a draw.
    private void QueueFirstGlassDraw()
    {
        if (firstDrawQueued) return;
        firstDrawQueued = true;
        CompositionTarget.Rendering += OnFirstGlassFrame;
    }

    private void OnFirstGlassFrame(object? sender, object args)
    {
        CompositionTarget.Rendering -= OnFirstGlassFrame;
        var revision = firstDrawRevision;
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (revision != firstDrawRevision) return;
            firstDrawQueued = false;
            Refresh(allowColdDraw: true);
        }))
            firstDrawQueued = false;
    }

    private void CancelFirstGlassDraw()
    {
        if (!firstDrawQueued) return;
        CompositionTarget.Rendering -= OnFirstGlassFrame;
        firstDrawQueued = false;
        firstDrawRevision++;
    }

    private bool ShouldCacheFrame(FrameKey key, int width, int height) =>
        IsolatedHeroFrameCache.Fits(width, height) && key.ImageEdge >= RequiredImageEdge() &&
        pendingFrame != key && (frames.Peek(key.Index) is not { } frame || !Fits(frame));

    private void QueueFrameReadback(FrameKey key)
    {
        if (!pendingFrame.HasValue) CompositionTarget.Rendering += ReadRenderedFrame;
        pendingFrame = key;
        readAttempts = 0;
        frameReadback = null;
    }

    private void ReadRenderedFrame(object? sender, object args)
    {
        if (pendingFrame is not { } key || CurrentFrameKey() != key || !HasCurrentPresentation
            || optical is not { } renderer || originalLandscape is not { } artwork)
        {
            CancelFrameReadback();
            return;
        }
        var retry = false;
        try
        {
            var buffer = frameReadback ??= GC
                .AllocateUninitializedArray<byte>(checked(key.Index.Width * key.Height * 4));
            var result = renderer.ReadCachedFrame(buffer);
            if (result == 1 && ++readAttempts < 4)
            {
                retry = true;
                return;
            }
            if (result == 0) StoreFrame(key, artwork, new(key.Index.Width, key.Height, buffer));
        }
        catch (Exception error)
        {
            App.TraceVisualFailure(error);
        }
        finally
        {
            // The return above for a busy GPU intentionally leaves the one-shot
            // readback queued, with at most four frame opportunities.
            if (!retry) CancelFrameReadback();
        }
    }

    private void Remember(CachedFrame frame) => frames.Put(frame.Index, frame,
        (long)frame.Bitmap.PixelWidth * frame.Bitmap.PixelHeight * 4);

    private void StoreFrame(FrameKey key, RasterPixels artwork, RasterPixels image)
    {
        if (key.ImageEdge < RequiredImageEdge()) return;
        var layout = new HeroFrameLayout(artwork.Width, artwork.Height,
            Plate?.HorizontalAlignment == HorizontalAlignment.Right,
            key.Polarity == StagePolarity.Lift, key.Geometry);
        Remember(new(key.Index, layout, DisplayBitmaps.Create(image)));
        if (FrameDiskCache is { } cache)
            _ = WriteIndexedFrameAsync(cache, key.Index.StorageKey(), new(layout, image));
    }

    private static async Task WriteIndexedFrameAsync(IsolatedHeroFrameCache cache, string key, HeroFrameImage image)
    {
        try
        {
            await cache.WriteAsync(key, image).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            App.TraceVisualFailure(error);
        }
    }

    private void CancelFrameReadback()
    {
        if (!pendingFrame.HasValue) return;
        CompositionTarget.Rendering -= ReadRenderedFrame;
        pendingFrame = null;
        frameReadback = null;
        optical?.DiscardCachedFrame();
    }
}
