using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using TheOrder.Application;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;

public interface IImageHost { IImagePipeline Images { get; } }
public sealed class CoverPresenter : Grid
{
    private readonly Image image = new() { Stretch = Stretch.Fill };
    private readonly Canvas imageCanvas = new();
    private readonly FontIcon placeholder = new() { Glyph = "\uE8F1", FontSize = 32 };
    private readonly ImageRequestSlot request = new();
    private bool loaded, imageRevealScheduled;
    private string? requestedKey;
    private int requestedEdge, displayedEdge;
    private RasterPixels? displayedPixels;
    private RasterPixels? croppedPixels;
    private double croppedAspect;
    private CoverViewport cachedCrop = new(0, 0, 1, 1);
    private bool preserveEntireImage;
    private CompositionRoundedRectangleGeometry? imageGeometry;
    private CompositionGeometricClip? imageClip;
    public IImagePipeline? Pipeline {get;set;}
    internal string SourceStatus {get;private set;}="not-started";
    internal bool HasImage=>image.Source is not null;
    internal bool RetainImageOnUnload { get; init; }
    internal event Action? SourceStateChanged;
    internal void RetryFailed()
    {
        if (HasImage || SourceKey is null || SourceStatus == "loading") return;
        requestedKey = null; requestedEdge = 0; Start();
    }
    internal static Action<CoverPresenter, string, int, long, CancellationToken, bool?>? ObserveLoad { get; set; }
    internal Task PendingImage { get; private set; } = Task.CompletedTask;
    public static readonly DependencyProperty SourceKeyProperty = DependencyProperty.Register(nameof(SourceKey), typeof(string), typeof(CoverPresenter), new PropertyMetadata(null, OnSourceChanged));
    public string? SourceKey { get => (string?)GetValue(SourceKeyProperty); set => SetValue(SourceKeyProperty, value); }
    public static readonly DependencyProperty ImageCornerRadiusProperty = DependencyProperty.Register(nameof(ImageCornerRadius), typeof(double), typeof(CoverPresenter), new PropertyMetadata(8d, OnCornerRadiusChanged));
    public double ImageCornerRadius { get => (double)GetValue(ImageCornerRadiusProperty); set => SetValue(ImageCornerRadiusProperty, value); }
    public int MinimumEdge { get; set; } = 16;
    // Posters fill their frame using a detail-aware source window. Portraits,
    // Markdown images and the selection preview can explicitly retain all art.
    public bool PreserveEntireImage { get => preserveEntireImage; set { preserveEntireImage = value; ApplyImageClip(); } }
    public CoverPresenter()
    {
        imageCanvas.Children.Add(image); Children.Add(placeholder); Children.Add(imageCanvas);
        Loaded += (_, _) =>
        {
            loaded = true;
            if (displayedPixels is not null) ApplyImageClip();
            Start();
        };
        Unloaded += OnUnloaded;
        SizeChanged += (_, _) => { if (loaded) { ApplyImageClip(); Start(); } };
    }
    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        loaded = false;
        if (RetainImageOnUnload && HasImage)
        {
            // A detached continue card owns one thumbnail. Cancel any pending
            // resize and remember the edge of the image that actually finished.
            StopImageReveal();
            request.Clear();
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
        // Invalidate the old generation immediately, including while layout is zero-sized.
        if ((string?)args.OldValue != (string?)args.NewValue) presenter.Reset();
        presenter.Start();
    }
    internal bool PerformanceSourceCurrent => image.Source is null || requestedKey == SourceKey;
    private static void OnCornerRadiusChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) => ((CoverPresenter)sender).ApplyImageClip();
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
                image.Width = pixels.Width * scale; image.Height = pixels.Height * scale;
                offset = new Vector2((float)((width - image.Width) / 2), (float)((height - image.Height) / 2));
                Canvas.SetLeft(image, offset.X); Canvas.SetTop(image, offset.Y);
                width = image.Width; height = image.Height;
            }
            else
            {
                var aspect = width / height;
                if (!ReferenceEquals(pixels, croppedPixels) || Math.Abs(aspect - croppedAspect) > .001)
                { cachedCrop = CoverCropping.Plan(pixels, aspect); croppedPixels = pixels; croppedAspect = aspect; }
                var crop = cachedCrop;
                var scale = Math.Max(width / pixels.Width, height / pixels.Height);
                image.Width = pixels.Width * scale; image.Height = pixels.Height * scale;
                Canvas.SetLeft(image, -crop.X * scale); Canvas.SetTop(image, -crop.Y * scale);
            }
        }
        if (!double.IsFinite(ImageCornerRadius) || ImageCornerRadius <= 0) { ReleaseImageClip(); return; }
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
        imageClip.Dispose(); imageClip = null;
        imageGeometry?.Dispose(); imageGeometry = null;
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
        requestedKey = null; requestedEdge = displayedEdge = 0; request.Clear(); image.Source = null; displayedPixels = null; croppedPixels = null;
        ApplyImageClip(); placeholder.Visibility = Visibility.Visible;
        SourceStatus = SourceKey is null ? "no-source" : "not-started";
        SetSourceToolTip(SourceKey is null ? "来源尚未提供封面" : "正在准备封面");
        SourceStateChanged?.Invoke();
    }
    private void SetSourceToolTip(string? text)
    {
        // WinUI disconnects the tooltip owner during Unloaded. Register the next hint on load.
        if (loaded && IsLoaded && XamlRoot is not null) ToolTipService.SetToolTip(this, text);
    }
    private void Start()
    {
        if (!loaded) return;
        if (SourceKey is not { } key) { Reset(); return; }
        if (ActualWidth <= 0 || ActualHeight <= 0) return;
        DependencyObject? ancestor = this;
        while (ancestor is not null && ancestor is not IImageHost) ancestor = VisualTreeHelper.GetParent(ancestor);
        var pipeline=Pipeline??(ancestor as IImageHost)?.Images;
        if (pipeline is null) {SourceStatus="missing-pipeline";return;}
        var edge = ThumbnailSizing.Edge(ActualWidth, ActualHeight, XamlRoot?.RasterizationScale ?? 1, MinimumEdge);
        if (requestedKey == key && requestedEdge == edge) return;
        if (requestedKey == key && displayedPixels is not null) request.Clear();
        else Reset();
        requestedKey = key; requestedEdge = edge;
        if (pipeline.TryGet(key, edge, out var pixels) && pixels is not null)
        {
            ShowPixels(pipeline, pixels, edge);
            SourceStatus = "memory";
            SetSourceToolTip(null);
            SourceStateChanged?.Invoke();
            return;
        }
        var lease = request.Begin(key);
        SourceStatus="loading";
        SourceStateChanged?.Invoke();
        PendingImage = LoadAsync(pipeline, key, edge, lease.Generation, lease.Cancellation);
    }
    private void ShowPixels(IImagePipeline pipeline, RasterPixels pixels, int edge)
    {
        image.Source = DisplayBitmaps.Get(pipeline, pixels);
        displayedPixels = pixels;
        displayedEdge = edge;
        ApplyImageClip();
        placeholder.Visibility = Visibility.Collapsed;
    }
    private async Task LoadAsync(IImagePipeline pipeline, string key, int edge, long version, CancellationToken cancellation)
    {
        ObserveLoad?.Invoke(this, key, edge, version, cancellation, null);
        var painted = false;
        try
        {
            var result = await pipeline.LoadAsync(key, edge, cancellation);
            if(request.IsCurrent(key,version))SourceStatus=result.Status;
            if (!loaded || !request.IsCurrent(key, version) || cancellation.IsCancellationRequested || SourceKey != key || result.Pixels is not { } pixels) return;
            var reveal = displayedPixels is null && result.Status != "memory";
            ShowPixels(pipeline, pixels, edge);
            painted = true;
            if (reveal && InteractionMotion.Enabled)
            {
                imageRevealScheduled = true;
                InteractionMotion.RevealContent(image, .42f);
            }
        }
        catch (Exception e) { if (request.IsCurrent(key, version)) { SourceStatus=e.GetType().Name; if (displayedPixels is null) placeholder.Visibility = Visibility.Visible; } }
        finally
        {
            ObserveLoad?.Invoke(this, key, edge, version, cancellation, painted);
            if (request.IsCurrent(key, version))
            {
                SetSourceToolTip(HasImage ? null : "封面暂时未能加载，可重试；其他资料保留。");
                SourceStateChanged?.Invoke();
            }
        }
    }
}
