using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using TheOrder.Presentation;
using TheOrder.WinUI.Materials;

namespace TheOrder.WinUI.Views;

// App quality setting (设置 › 材质效果). System rules (MaterialPolicy) always win.
public enum StageVariant { Clear, Continuous, Unrefracted }

public enum StagePolarity { Deepen, Lift }

// Artwork stage: an app-rendered ambient band built from the game's own decoded cover pixels, with one
// Liquid Glass plate. The background is stable (it changes only with cover, size, DPI or policy), so the
// glass is event-driven: one scene revision per change, draws only on geometry change, zero idle work.
// Clear/continuous bodies retain their bounded tint. User choice (2026-10-10):
// the Gallery's second, daily-glass optical profile, with dispersion disabled.
public sealed partial class ArtworkStage : Grid
{
    public const string ClearConfiguration =
        "日常玻璃 · 清透 · 23/20/16/0/.32 · tint α .055/.075 · bound .30/.10 · edge .20 · aligned source";
    public const string ContinuousConfiguration =
        "日常玻璃 · 连续 · 23/20/16/0/.32 · σ12 · tint α .22/.30 · bound .42/.08 · edge .20";
    public const string UnrefractedConfiguration =
        "轻玻璃 · 无折射／无色散 · 圆角18 · σ1 · tint α .055/.075 · bound .30/.10 · edge .04";
    private readonly PageRequest request = new();
    private DispatcherQueueTimer? debounce;
    private OpticalRenderer? optical;
    private OpticalFrame lastFrame;
    private RasterPixels? pixels;
    private RasterPixels? originalLandscape;
    private ImageAddress? requestedImageKey;
    private int requestedImageEdge, loadedImageEdge;
    private (double Width, double Height)? landscapeComposition;

    public bool AdaptiveLandscape { get; set; }
    public bool NaturalLandscape { get; set; }
    private bool detachedPlate;

    public bool DetachedPlate
    {
        get => detachedPlate;
        set
        {
            if (value == detachedPlate) return;
            detachedPlate = value;
            SetPresentationReady(false);
            Invalidate(immediate: true);
        }
    }

    public int SourceWidth => originalLandscape?.Width ?? restoredFrame?.Layout.ArtworkWidth ?? 0;
    public int SourceHeight => originalLandscape?.Height ?? restoredFrame?.Layout.ArtworkHeight ?? 0;
    public event Action? SourceChanged;
    public event Action? PresentationChanged;
    public bool PresentationReady { get; private set; }
    private bool imageFailed;

    internal bool ImageUnavailable => imageFailed && pixelsKey != coverKey;

    internal void RetryFailedImage()
    {
        if (!ImageUnavailable || coverKey is null) return;
        CancelSource();
        imageFailed = false;
        LastFailure = null;
        SetPresentationReady(false);
        SourceChanged?.Invoke();
        Invalidate(immediate: true);
    }

    // A successful draw alone can precede the final XAML arrange. A hero reveals
    // its artwork and foreground together only when this geometry also matches.
    internal bool HasCurrentPresentation
    {
        get
        {
            if (!PresentationReady) return false;
            if (coverKey is null || imageFailed || !UsesGlass) return true;
            if (!loaded || retirementPending) return false;
            if (double.IsFinite(Width) && Math.Abs(Width - ActualWidth) >= .5) return false;
            if (double.IsFinite(Height) && Math.Abs(Height - ActualHeight) >= .5) return false;
            if (IsShowingCachedFrame) return Fits(restoredFrame!);
            return panel.Visibility == Visibility.Visible && SceneFits && geometry == CurrentGeometry();
        }
    }

    private void SetPresentationReady(bool value)
    {
        if (PresentationReady == value) return;
        PresentationReady = value;
        PresentationChanged?.Invoke();
    }

    internal (bool Right, double Cost) SuggestPlacement(double width, double height)
        => originalLandscape is { } artwork ? BannerAesthetics.Placement(artwork, width, height)
            : (restoredFrame?.Layout.PlaceRight ?? false, 0);

    private ImageAddress? pixelsKey;
    // Keep exact dimensions and the pixels used by RenderArtwork together. At
    // 200% DPI a half DIP already changes the render target by one pixel.
    private readonly record struct Scene(RasterPixels Pixels, double Width, double Height, double Scale,
        StageVariant Variant, float Sigma, StagePolarity Polarity, bool Adaptive, bool Contain);

    private Scene? rendered;
    private string? geometry;
    private bool loaded, allowed, highContrast, initFailed, retirementPending;
    private XamlRoot? subscribedRoot;
    private bool SceneFits => rendered is { } scene && scene.Width == ActualWidth && scene.Height == ActualHeight
        && scene.Scale == (XamlRoot?.RasterizationScale ?? 1);
    private bool UsesGlass => surface == Surface.Glass && !DetachedPlate;
    private UIElement? overlay;

    public IImagePipeline? Images { get; set; }
    public Border? Plate { get; set; }
    public StageVariant Variant { get; set; } = StageVariant.Clear;
    public float AmbientSigma { get; set; } = 18;
    public int DecodeEdge { get; set; } = 512;
    private bool containBackdrop;

    public bool ContainBackdrop
    {
        get => containBackdrop;
        set
        {
            if (containBackdrop == value) return;
            containBackdrop = value;
            fallbackArt.Stretch = value ? Stretch.Uniform : Stretch.UniformToFill;
            Invalidate(immediate: true);
        }
    }

    public double StageCornerRadius { get; set; }
    public MaterialMode Mode { get; private set; } = MaterialMode.Auto;
    public StagePolarity Polarity { get; private set; } = StagePolarity.Deepen;
    private enum Surface { Glass, Standard, Opaque, HighContrast }
    private Surface surface = Surface.Standard;
    public string Effective => surface.ToString();
    public string? LastFailure { get; private set; }
    public long SceneRevisions { get; private set; }
    public long Draws { get; private set; }
    public long RenderersCreated { get; private set; }
    public long RenderersReleased { get; private set; }
    public long FrostPasses { get; private set; }
    // Text colour of the plate: polarity-driven over artwork, theme-driven when the stage is opaque/HC.
    public event Action<Brush?>? ForegroundChanged;

    public UIElement? Overlay
    {
        get => overlay;
        set
        {
            if (overlay is not null) Children.Remove(overlay);
            overlay = value;
            if (value is not null) Children.Add(value);
        }
    }

    private ImageAddress? coverKey;

    public ImageAddress? CoverKey
    {
        get => coverKey;
        set
        {
            if (coverKey == value) return;
            SetPresentationReady(false);
            // Retire the old artwork before awaiting another cover. A missing/failed cover must not
            // leave the preceding game's swapchain or fallback bitmap behind the new foreground.
            CancelSource();
            Release();
            fallbackArt.Source = null;
            coverKey = value;
            pixels = null;
            originalLandscape = null;
            landscapeComposition = null;
            pixelsKey = null;
            loadedImageEdge = 0;
            imageFailed = false;
            LastFailure = null;
            surface = EffectiveMode();
            ApplyLayers();
            SourceChanged?.Invoke();
            Invalidate(immediate: true);
        }
    }

    public ArtworkStage()
    {
        CreateLayers();
        Loaded += (_, _) => Reattach();
        // An old Unloaded can arrive after re-parenting the grid header to a list.
        Unloaded += (_, _) =>
        {
            if (!IsLoaded) ReleaseBeforeLeave();
        };
        ActualThemeChanged += (_, _) =>
        {
            if (!ContainBackdrop && !AdaptiveLandscape) return;
            // Theme propagation can raise this event before inherited brushes/ActualTheme settle.
            // Refresh once after propagation, without a polling timer or a new image analysis.
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => Invalidate(immediate: true));
        };
        SizeChanged += (_, _) =>
        {
            ApplyClip();
            if (optical is not null) DrawNow();
            // The first real layout can already have decoded artwork. Use it
            // immediately instead of waiting for the resize debounce.
            Invalidate(immediate: coverKey is not null && !imageFailed
                && (!PresentationReady || requestedImageKey is null));
        };
    }

    // Called by the window policy owner: effects allowed and window visible, plus the user's quality mode.
    public void SetPolicy(bool effectsAllowed, bool contrast, MaterialMode mode)
    {
        if (effectsAllowed == allowed && contrast == highContrast && mode == Mode) return;
        allowed = effectsAllowed;
        highContrast = contrast;
        if (mode != Mode)
        {
            Mode = mode;
            initFailed = false;
        }
        SetPresentationReady(false);
        Invalidate(immediate: true);
    }

    // Before the page leaves the visual tree (proven early-release order for swapchains).
    public void ReleaseBeforeLeave()
    {
        if (loaded)
        {
            loaded = false;
            LayoutUpdated -= OnLayoutUpdated;
            // XamlRoot may already be null by the time Unloaded runs.
            if (subscribedRoot is not null) subscribedRoot.Changed -= OnRootChanged;
            subscribedRoot = null;
        }
        debounce?.Stop();
        SetPresentationReady(false);
        CancelSource();
        Release();
        ReleaseClip();
    }

    // Also used to resume drawing when the header stays in the visual tree.
    public void Reattach()
    {
        if (!IsLoaded) return;
        if (!loaded)
        {
            LayoutUpdated += OnLayoutUpdated;
            loaded = true;
        }
        if (subscribedRoot != XamlRoot)
        {
            if (subscribedRoot is not null) subscribedRoot.Changed -= OnRootChanged;
            subscribedRoot = XamlRoot;
            if (subscribedRoot is not null) subscribedRoot.Changed += OnRootChanged;
        }
        ApplyClip();
        Invalidate(immediate: true);
    }

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (sender.RasterizationScale != rendered?.Scale) Invalidate(immediate: false);
    }

    private void OnLayoutUpdated(object? sender, object e)
    {
        if (IsShowingCachedFrame && !Fits(restoredFrame!))
        {
            Refresh();
            return;
        }
        if (optical is null || Plate is null || !loaded) return;
        if (!SceneFits) Refresh();
        else if (CurrentGeometry() != geometry) DrawNow();
    }

    private (Windows.Foundation.Rect Plate, double Width, double Height) measured;
    private string? measuredKey;

    private string CurrentGeometry()
    {
        var rect = PlateRect();
        var size = (rect, ActualWidth, ActualHeight);
        if (measuredKey is not null && measured == size) return measuredKey;
        measured = size;
        return measuredKey = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{rect.X:F1}/{rect.Y:F1}/{rect.Width:F1}/{rect.Height:F1}/{measured.Width:F1}/{measured.Height:F1}");
    }

    private Windows.Foundation.Rect PlateRect()
    {
        if (Plate is null || Plate.ActualWidth <= 0) return default;
        var p = Plate.TransformToVisual(this).TransformPoint(new Windows.Foundation.Point());
        return new(p.X, p.Y, Plate.ActualWidth, Plate.ActualHeight);
    }

    private void Invalidate(bool immediate)
    {
        if (!loaded) return;
        if (immediate)
        {
            Refresh();
            return;
        }
        debounce ??= CreateDebounce();
        debounce.Stop();
        debounce.Start();
    }

    private DispatcherQueueTimer CreateDebounce()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(120);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => Refresh();
        return timer;
    }

    private Surface EffectiveMode()
    {
        if (highContrast) return Surface.HighContrast;
        if (!allowed || Mode == MaterialMode.Opaque) return Surface.Opaque;
        if (Mode == MaterialMode.Standard || Mode == MaterialMode.Auto && initFailed) return Surface.Standard;
        return Surface.Glass;
    }

    private void Refresh(bool allowColdDraw = false)
    {
        if (!loaded) return;
        // OpticalDestroy can fail to detach. Keep its owner for a later lifecycle retry,
        // and never draw or replace it while retirement is incomplete.
        if (retirementPending)
        {
            Release();
            if (retirementPending) return;
        }
        surface = EffectiveMode();
        if (!UsesGlass) Release();
        if (IsShowingCachedFrame && !Fits(restoredFrame!)) ClearCachedFrame();
        ComposeLandscape();
        if (!IsShowingCachedFrame) UpdateArtworkPolarity();
        ApplyLayers();
        if (coverKey is null || imageFailed)
        {
            SetPresentationReady(true);
            return;
        }
        if (surface == Surface.HighContrast) SetPresentationReady(true);
        if (UsesGlass && optical is null && ActualWidth >= 1
            && TryRestoreFrame(allowColdDraw))
            return;
        if (pixels is null || pixelsKey != coverKey)
        {
            StartLoad();
            return;
        }
        if (AdaptiveLandscape && loadedImageEdge < RequiredImageEdge()) StartLoad();
        if (!UsesGlass)
        {
            SetPresentationReady(true);
            return;
        }
        try
        {
            if (ActualWidth < 1 || ActualHeight < 1) return;
            if (TryShowCachedFrame() || retirementPending) return;
            if (FrameDiskCache is not null && optical is null)
            {
                if (TryLoadLegacyFrame()) return;
                if (!allowColdDraw)
                {
                    QueueFirstGlassDraw();
                    return;
                }
            }
            RenderScene(pixels);
            DrawNow();
        }
        catch (Exception exception)
        {
            Fail(exception);
        }
    }

    private void RenderScene(RasterPixels image)
    {
        if (optical is null)
        {
            optical = new OpticalRenderer(panel);
            RenderersCreated++;
        }
        var scene = new Scene(image, ActualWidth, ActualHeight, XamlRoot?.RasterizationScale ?? 1,
            Variant, AmbientSigma, Polarity, AdaptiveLandscape, ContainBackdrop);
        if (rendered == scene) return;

        var scrim = AdaptiveLandscape ? 0u : Polarity == StagePolarity.Deepen ? 0x38000000u : 0x2EFFFFFFu;
        var background = Polarity == StagePolarity.Lift ? 0xFFF0F0F0u : 0xFF171923u;
        optical.RenderArtwork(image, scene.Width, scene.Height, scene.Scale, AmbientSigma, background, scrim, ContainBackdrop);
        if (Variant is StageVariant.Continuous or StageVariant.Unrefracted)
        {
            optical.Frost(Variant == StageVariant.Unrefracted ? 1 : 12);
            FrostPasses++;
        }
        else if (optical.FrostBytes != 0) optical.Frost(0);
        rendered = scene;
        geometry = null;
        SceneRevisions++;
    }

    private void DrawNow()
    {
        if (optical is null || Plate is null || retirementPending || !SceneFits) return;
        try
        {
            var rect = PlateRect();
            if (rect.Width < 64 || rect.Height < 64)
            {
                panel.Visibility = Visibility.Collapsed;
                geometry = null;
                return;
            }
            // The final title footprint can differ from the initial layout.
            // Rebuild only when it changes the readable polarity, not on idle.
            if (UpdateArtworkPolarity())
            {
                Refresh();
                return;
            }
            var currentGeometry = CurrentGeometry();
            if (geometry == currentGeometry)
            {
                SetPresentationReady(true);
                return;
            }
            if (TryShowCachedFrame() || retirementPending) return;
            var scale = (float)(XamlRoot?.RasterizationScale ?? 1);
            var (width, height) = FramePixelSize(scale);
            var key = CurrentFrameKey();
            if (pendingFrame != key) CancelFrameReadback();
            var cacheFrame = key is { } cacheKey && ShouldCacheFrame(cacheKey, width, height);
            lastFrame = StageFrame(rect, scale);
            optical.Draw(width, height, lastFrame, cacheFrame: cacheFrame);
            geometry = currentGeometry;
            Draws++;
            panel.Visibility = Visibility.Visible;
            if (cacheFrame) QueueFrameReadback(key!.Value);
            FinishGlassFrame();
        }
        catch (Exception exception)
        {
            Fail(exception);
        }
    }

    private OpticalFrame StageFrame(Windows.Foundation.Rect rect, float scale)
    {
        var profile = OpticalProfile.Daily;
        bool lift = Polarity == StagePolarity.Lift;
        bool clear = Variant == StageVariant.Clear;
        bool flat = Variant == StageVariant.Unrefracted;
        float channel = lift ? 250 / 255f : 32 / 255f;
        var (alpha, bound) = (Variant, lift) switch
        {
            (StageVariant.Continuous, true) => (.22f, .42f),
            (StageVariant.Continuous, false) => (.30f, .08f),
            (_, true) => (.055f, .30f),
            (_, false) => (.075f, .10f)
        };
        return new(
            ViewSource: new((float)ActualWidth, (float)ActualHeight, (float)ActualWidth, (float)ActualHeight),
            Lens: OpticalFrame.LensBounds(rect.X, rect.Y, rect.Width, rect.Height),
            Optics: flat ? new(18, 4, 0, 0) : new(23, profile.BevelWidth, profile.Depth, 0),
            Lighting: new(flat ? .10f : profile.Gloss, 0, 0, 0),
            Raster: new(scale, 0, clear ? 1 : 0, 0),
            FrostTint: new(channel, channel, channel, alpha),
            Material: new(1, bound, lift ? 1 : -1, flat ? .04f : .20f));
    }

    private void FinishGlassFrame()
    {
        fallbackArt.Visibility = fallbackScrim.Visibility = Visibility.Collapsed;
        ClearPlateBackground();
        SetPresentationReady(true);
    }

    private void CancelSource()
    {
        requestedImageKey = null;
        request.Cancel();
    }

    private void StartLoad()
    {
        if (coverKey is null) return;
        if (AdaptiveLandscape && (ActualWidth < 1 || ActualHeight < 1)) return;
        if (Images is not { } images)
        {
            ImageFailed("unavailable");
            return;
        }
        var address = coverKey;
        var edge = RequiredImageEdge();
        if (requestedImageKey == address && requestedImageEdge == edge) return;
        requestedImageKey = address;
        requestedImageEdge = edge;
        sourceRequests++;
        _ = request.RunAsync(async token =>
        {
            var result = await images.LoadAsync(address, edge, token);
            if (token.IsCancellationRequested || !loaded) return;
            if (result.Pixels is { } loadedPixels)
                AcceptPixels(address, edge, loadedPixels);
            else ImageFailed("unavailable");
        }, error =>
        {
            if (error is not null && loaded) ImageFailed(error.GetType().Name);
        });
    }

    private int RequiredImageEdge() => AdaptiveLandscape
        ? ArtworkSizing.Edge(ActualWidth, ActualHeight, XamlRoot?.RasterizationScale ?? 1, DecodeEdge)
        : Math.Clamp(DecodeEdge, 512, ArtworkSizing.MaximumEdge);

    private void AcceptPixels(ImageAddress address, int edge, RasterPixels loadedPixels)
    {
        pixels = loadedPixels;
        originalLandscape = AdaptiveLandscape ? loadedPixels : null;
        landscapeComposition = null;
        pixelsKey = address;
        loadedImageEdge = edge;
        SourceChanged?.Invoke();
        ComposeLandscape();
        if (!AdaptiveLandscape)
            Polarity = ContainBackdrop
                ? ActualTheme == ElementTheme.Light ? StagePolarity.Lift : StagePolarity.Deepen
                : MeanLuminance(loadedPixels) > .30 ? StagePolarity.Lift : StagePolarity.Deepen;
        if (Images is { } images) fallbackArt.Source = DisplayBitmaps.Get(images, pixels!);
        Refresh();
    }

    private void ImageFailed(string reason)
    {
        LastFailure = "cover:" + reason;
        // Failure of a higher-resolution upgrade keeps the valid existing frame.
        if (pixelsKey == coverKey && pixels is not null && fallbackArt.Source is not null) return;
        pixels = originalLandscape = null;
        pixelsKey = null;
        fallbackArt.Source = null;
        imageFailed = true;
        ApplyLayers();
        // The host must discard dimensions reserved for an image that never arrived.
        // A successful lower-resolution frame above remains visible on upgrade failure.
        SourceChanged?.Invoke();
        SetPresentationReady(true);
    }

    private void ComposeLandscape()
    {
        if (!AdaptiveLandscape || originalLandscape is null || Images is null || ActualWidth < 1 || ActualHeight < 1)
            return;
        if (NaturalLandscape)
        {
            pixels = originalLandscape;
            containBackdrop = false;
            fallbackArt.Stretch = Stretch.Uniform;
            fallbackArt.Source = DisplayBitmaps.Get(Images, pixels);
            return;
        }
        var key = (ActualWidth, ActualHeight);
        if (landscapeComposition == key) return;
        var plan = BannerSelection.Plan(originalLandscape, ActualWidth / ActualHeight);
        pixels = BannerSelection.ComposeBackdrop(originalLandscape, plan, ActualWidth / ActualHeight);
        landscapeComposition = key;
        containBackdrop = false;
        fallbackArt.Stretch = Stretch.UniformToFill;
        fallbackArt.Source = DisplayBitmaps.Get(Images, pixels);
    }

    private bool UpdateArtworkPolarity()
    {
        if (!AdaptiveLandscape || DetachedPlate || pixels is null || ActualWidth < 1 || ActualHeight < 1)
            return false;
        var rect = PlateRect();
        bool lightText = rect.Width > 0 && rect.Height > 0
            ? ArtworkReadability.PreferLightText(pixels, rect.X / ActualWidth, rect.Y / ActualHeight,
                rect.Width / ActualWidth, rect.Height / ActualHeight)
            : ArtworkReadability.PreferLightText(pixels, .03, .60, .60, .37);
        var chosen = lightText ? StagePolarity.Deepen : StagePolarity.Lift;
        if (chosen == Polarity) return false;
        Polarity = chosen;
        return true;
    }

    // Mean linear luminance over a sparse grid of the decoded cover (once per cover).
    internal static double MeanLuminance(RasterPixels value)
    {
        static double Linear(byte channel)
        {
            var c = channel / 255d;
            return c <= .04045 ? c / 12.92 : Math.Pow((c + .055) / 1.055, 2.4);
        }
        double sum = 0;
        var count = 0;
        var stepX = Math.Max(1, value.Width / 48);
        var stepY = Math.Max(1, value.Height / 48);
        for (var y = 0; y < value.Height; y += stepY)
            for (var x = 0; x < value.Width; x += stepX)
            {
                var i = (y * value.Width + x) * 4;
                sum += .2126 * Linear(value.Bgra[i + 2]) + .7152 * Linear(value.Bgra[i + 1]) +
                    .0722 * Linear(value.Bgra[i]);
                count++;
            }
        return count == 0 ? 0 : sum / count;
    }

    private void Fail(Exception exception)
    {
        LastFailure = exception.GetType().Name + ":0x" + exception.HResult.ToString("X8");
        initFailed = true;
        Release();
        surface = Surface.Standard;
        ApplyLayers();
        SetPresentationReady(true);
    }

    private void Release()
    {
        CancelFirstGlassDraw();
        CancelFrameRead();
        CancelFrameReadback();
        panel.Visibility = Visibility.Collapsed;
        var owner = optical;
        rendered = null;
        geometry = null;
        if (owner is null) return;
        retirementPending = true;
        try
        {
            owner.Dispose();
            optical = null;
            retirementPending = false;
            RenderersReleased++;
        }
        catch (Exception exception)
        {
            LastFailure = "release:" + exception.GetType().Name;
        }
    }
}
