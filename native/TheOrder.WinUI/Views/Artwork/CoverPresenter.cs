using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

public interface IImageHost { IImagePipeline Images { get; } }

public sealed class CoverPresenter : Grid
{
    private readonly Image image = new() { Stretch = Stretch.Fill };
    private readonly Canvas imageCanvas = new();
    private readonly FontIcon placeholder = new() { Glyph = "\uE8F1", FontSize = 26, Opacity = .52, IsHitTestVisible = false };
    private readonly PageRequest request = new();
    private bool loaded, imageRevealScheduled;
    private ImageAddress? requestedKey;
    private int requestedEdge, displayedEdge;
    private RasterPixels? displayedPixels;
    private RasterPixels? croppedPixels;
    private double croppedAspect;
    private CoverViewport cachedCrop = new(0, 0, 1, 1);
    private bool preserveEntireImage;
    private CompositionRoundedRectangleGeometry? imageGeometry;
    private CompositionGeometricClip? imageClip;

    public IImagePipeline? Pipeline { get; set; }
    internal string SourceStatus { get; private set; } = "not-started";
    // Related items can have no artwork at all. Keep the medium identifiable while a cover
    // is missing, including when the same detail view is used for animation and print.
    internal string? FallbackGlyph
    {
        get => placeholder.Glyph;
        set => placeholder.Glyph = value ?? "\uE8F1";
    }

    internal bool HasImage => image.Source is not null;
    internal bool RetainImageOnUnload { get; set; }
    internal event Action? SourceStateChanged;
    internal bool CanRetry => !HasImage && SourceKey is not null && SourceStatus is not ("loading" or "not-started");

    internal void RetryFailed()
    {
        if (HasImage || SourceKey is null || SourceStatus == "loading") return;
        requestedKey = null;
        requestedEdge = 0;
        Start();
    }

    internal static Action<CoverPresenter, string, int, long, CancellationToken, bool?>? ObserveLoad { get; set; }
    internal Task PendingImage { get; private set; } = Task.CompletedTask;
    public static readonly DependencyProperty SourceKeyProperty = DependencyProperty.Register(nameof(SourceKey),
        typeof(ImageAddress), typeof(CoverPresenter), new PropertyMetadata(null, OnSourceChanged));

    public ImageAddress? SourceKey
    {
        get => (ImageAddress?)GetValue(SourceKeyProperty);
        set => SetValue(SourceKeyProperty, value);
    }

    public double ImageCornerRadius
    {
        get; set
        {
            field = value;
            ApplyImageClip();
        }
    } = 8;

    public int MinimumEdge { get; set; } = 16;

    // Posters fill their frame using a detail-aware source window. Portraits,
    // Markdown images and the selection preview can explicitly retain all art.
    public bool PreserveEntireImage
    {
        get => preserveEntireImage;
        set
        {
            preserveEntireImage = value;
            ApplyImageClip();
        }
    }

    public CoverPresenter()
    {
        imageCanvas.Children.Add(image);
        Children.Add(placeholder);
        Children.Add(imageCanvas);
        Loaded += (_, _) =>
        {
            loaded = true;
            if (displayedPixels is not null) ApplyImageClip();
            Start();
        };
        Unloaded += OnUnloaded;
        SizeChanged += (_, _) =>
        {
            if (loaded)
            {
                ApplyImageClip();
                Start();
            }
        };
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        loaded = false;
        toolTipApplied = false;
        if (RetainImageOnUnload && HasImage)
        {
            // A detached continue card owns one thumbnail. Cancel any pending
            // resize and remember the edge of the image that actually finished.
            StopImageReveal();
            request.Cancel();
            PendingImage = Task.CompletedTask;
            requestedEdge = displayedEdge;
            SourceStatus = "retained";
        }
        else Reset();
        ReleaseImageClip();
    }

    private static void OnSourceChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var presenter = (CoverPresenter)sender;
        // An address change invalidates even a detached or zero-sized presenter.
        if ((ImageAddress?)args.OldValue != (ImageAddress?)args.NewValue) presenter.Reset();
        if (args.NewValue is not null) presenter.Start();
    }

    internal bool PerformanceSourceCurrent => image.Source is null || requestedKey == SourceKey;

    private void ApplyImageClip()
    {
        if (!loaded || ActualWidth <= 0 || ActualHeight <= 0) return;
        var width = ActualWidth;
        var height = ActualHeight;
        var offset = Vector2.Zero;
        // Canvas keeps the enlarged image from changing the card's desired size.
        // All poster clipping uses the fixed viewport, including its lower corners.
        if (displayedPixels is { } pixels)
        {
            if (PreserveEntireImage)
            {
                var scale = Math.Min(width / pixels.Width, height / pixels.Height);
                image.Width = pixels.Width * scale;
                image.Height = pixels.Height * scale;
                offset = new Vector2((float)((width - image.Width) / 2), (float)((height - image.Height) / 2));
                Canvas.SetLeft(image, offset.X);
                Canvas.SetTop(image, offset.Y);
                width = image.Width;
                height = image.Height;
            }
            else
            {
                var aspect = width / height;
                if (!ReferenceEquals(pixels, croppedPixels) || Math.Abs(aspect - croppedAspect) > .001)
                {
                    cachedCrop = CoverCropping.Plan(pixels, aspect);
                    croppedPixels = pixels;
                    croppedAspect = aspect;
                }
                var crop = cachedCrop;
                var scale = Math.Max(width / pixels.Width, height / pixels.Height);
                image.Width = pixels.Width * scale;
                image.Height = pixels.Height * scale;
                Canvas.SetLeft(image, -crop.X * scale);
                Canvas.SetTop(image, -crop.Y * scale);
            }
        }
        if (!double.IsFinite(ImageCornerRadius) || ImageCornerRadius <= 0)
        {
            ReleaseImageClip();
            return;
        }
        var visual = ElementCompositionPreview.GetElementVisual(this);
        imageGeometry ??= visual.Compositor.CreateRoundedRectangleGeometry();
        imageClip ??= visual.Compositor.CreateGeometricClip(imageGeometry);
        imageGeometry.Offset = offset;
        imageGeometry.Size = new Vector2((float)width, (float)height);
        imageGeometry.CornerRadius = new Vector2((float)Math.Min(ImageCornerRadius, Math.Min(width, height) / 2));
        visual.Clip = imageClip;
    }

    private void ReleaseImageClip()
    {
        if (imageClip is null) return;
        ElementCompositionPreview.GetElementVisual(this).Clip = null;
        imageClip.Dispose();
        imageClip = null;
        imageGeometry?.Dispose();
        imageGeometry = null;
    }

    private void StopImageReveal()
    {
        if (!imageRevealScheduled) return;
        InteractionMotion.StopReveal(image);
        imageRevealScheduled = false;
    }

    private void Reset()
    {
        StopImageReveal();
        request.Cancel();
        PendingImage = Task.CompletedTask;
        requestedKey = null;
        requestedEdge = displayedEdge = 0;
        if (displayedPixels is not null)
        {
            image.Source = null;
            displayedPixels = croppedPixels = null;
            placeholder.Visibility = Visibility.Visible;
            ApplyImageClip();
        }
        SourceStatus = SourceKey is null ? "no-source" : "not-started";
        if (SourceKey is null) SetSourceToolTip("来源尚未提供封面");
        SourceStateChanged?.Invoke();
    }

    private string? appliedToolTip;
    private bool toolTipApplied;

    private void SetSourceToolTip(string? text)
    {
        // WinUI disconnects the tooltip owner during Unloaded. Register the next hint on load.
        // Recycled containers re-enter here per realization: write only actual changes.
        if (!loaded || !IsLoaded || XamlRoot is null || text == appliedToolTip && (toolTipApplied || text is null))
            return;
        ToolTipService.SetToolTip(this, text);
        appliedToolTip = text;
        toolTipApplied = true;
    }

    private void Start()
    {
        if (!loaded) return;
        if (SourceKey is not { } address)
        {
            Reset();
            return;
        }
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        var edge = ThumbnailSizing.Edge(ActualWidth, ActualHeight, XamlRoot?.RasterizationScale ?? 1, MinimumEdge);
        if (requestedKey == address && requestedEdge == edge) return;
        var pipeline = Pipeline;
        for (DependencyObject? owner = this; pipeline is null &&
            owner is not null; owner = VisualTreeHelper.GetParent(owner))
            pipeline = (owner as IImageHost)?.Images;
        if (pipeline is null)
        {
            SourceStatus = "missing-pipeline";
            return;
        }
        // A new source was already cleared by OnSourceChanged. On resize keep the
        // displayed thumbnail until a replacement actually arrives.
        requestedKey = address;
        requestedEdge = edge;
        if (pipeline.TryGet(address.Key, edge, out var pixels) && pixels is not null)
        {
            request.Cancel();
            PendingImage = Task.CompletedTask;
            ShowPixels(pipeline, pixels, edge);
            SourceStatus = "memory";
            SetSourceToolTip(null);
            SourceStateChanged?.Invoke();
            return;
        }
        Read(pipeline, address, edge);
    }

    private void Read(IImagePipeline pipeline, ImageAddress address, int edge)
    {
        long version = 0;
        var task = request.RunAsync(async token =>
        {
            version = request.Version;
            SourceStatus = "loading";
            if (!HasImage) SetSourceToolTip("正在准备封面");
            SourceStateChanged?.Invoke();
            token.ThrowIfCancellationRequested();
            ObserveLoad?.Invoke(this, address.Key, edge, version, token, null);
            var painted = false;
            try
            {
                var result = await pipeline.LoadAsync(address, edge, token);
                if (token.IsCancellationRequested) return;
                SourceStatus = result.Status;
                if (result.Pixels is not { } pixels) return;
                var reveal = !HasImage && result.Status != "memory";
                ShowPixels(pipeline, pixels, edge);
                painted = true;
                if (reveal && InteractionMotion.Enabled)
                {
                    imageRevealScheduled = true;
                    InteractionMotion.RevealContent(image, .42f);
                }
            }
            finally
            {
                ObserveLoad?.Invoke(this, address.Key, edge, version, token, painted);
            }
        }, error =>
        {
            if (error is not null) SourceStatus = error.GetType().Name;
            SetSourceToolTip(HasImage ? null : "封面暂时未能加载，可重试；其他资料保留。");
            SourceStateChanged?.Invoke();
        });
        // A synchronous failure may already have started a backup request.
        if (request.Version == version) PendingImage = task;
    }

    private void ShowPixels(IImagePipeline pipeline, RasterPixels pixels, int edge)
    {
        image.Source = DisplayBitmaps.Get(pipeline, pixels);
        displayedPixels = pixels;
        displayedEdge = edge;
        ApplyImageClip();
        placeholder.Visibility = Visibility.Collapsed;
    }
}
