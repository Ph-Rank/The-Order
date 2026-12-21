using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace TheOrder.WinUI.Views;

// The stage owns the source and renderer. Only this part chooses how to
// combine the still image, optical panel, title plate and rounded mask.
public sealed partial class ArtworkStage
{
    private readonly Image fallbackArt = new() { Stretch = Stretch.UniformToFill, IsHitTestVisible = false };
    private readonly Rectangle fallbackScrim = new() { IsHitTestVisible = false };
    private readonly SwapChainPanel panel = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    // SwapChainPanel's opaque DirectX output can bypass an ancestor clip. A tiny
    // XAML corner mask above it keeps the same rounded silhouette as fallback art.
    private readonly Microsoft.UI.Xaml.Shapes.Path cornerMask = new() { IsHitTestVisible = false };
    private readonly Grid artworkLayers = new();
    private readonly Canvas cornerCanvas = new() { IsHitTestVisible = false };
    private readonly RectangleGeometry cornerOuter = new();
    private readonly PathGeometry cornerInner = new();
    private CompositionRoundedRectangleGeometry? stageGeometry;
    private CompositionGeometricClip? stageClip;

    private void CreateLayers()
    {
        var corners = new GeometryGroup { FillRule = FillRule.EvenOdd };
        corners.Children.Add(cornerOuter);
        corners.Children.Add(cornerInner);
        cornerMask.Data = corners;
        artworkLayers.Children.Add(fallbackArt);
        artworkLayers.Children.Add(fallbackScrim);
        artworkLayers.Children.Add(panel);
        cornerCanvas.Children.Add(cornerMask);
        Children.Add(artworkLayers);
        Children.Add(cornerCanvas);
    }

    private void ApplyLayers()
    {
        cornerMask.Fill = CanvasBrush;
        if (ContainBackdrop && pixels is not null)
        {
            Polarity = ActualTheme == ElementTheme.Light ? StagePolarity.Lift : StagePolarity.Deepen;
            fallbackArt.HorizontalAlignment = HorizontalAlignment.Right;
            fallbackArt.Width = ActualHeight * pixels.Width / pixels.Height;
        }
        else
        {
            fallbackArt.HorizontalAlignment = HorizontalAlignment.Stretch;
            fallbackArt.Width = double.NaN;
        }

        bool art = surface != Surface.HighContrast && fallbackArt.Source is not null && pixelsKey == coverKey;
        bool glass = surface == Surface.Glass &&
            (IsShowingCachedFrame || optical is not null && panel.Visibility == Visibility.Visible);
        bool blend = AdaptiveLandscape && !NaturalLandscape;
        fallbackArt.Visibility = VisibilityFor.When(art && !glass);
        fallbackArt.Opacity = blend ? .9 : 1;
        fallbackScrim.Visibility = VisibilityFor.When(art && !glass && !NaturalLandscape);
        fallbackScrim.Fill = blend ? EdgeGradient() : new SolidColorBrush(Polarity == StagePolarity.Deepen
            ? Color.FromArgb(0x8C, 0, 0, 0)
            : Color.FromArgb(0x80, 255, 255, 255));

        bool overArt = !DetachedPlate && (surface is Surface.Glass or Surface.Standard) && (art || glass);
        ForegroundChanged?.Invoke(overArt ? new SolidColorBrush(Polarity == StagePolarity.Deepen
            ? Microsoft.UI.Colors.White
            : Color.FromArgb(0xE4, 0, 0, 0)) : null);
        Background = Backdrop(art || glass);
        ApplyPlate(art);
    }

    // Fade only the edges of an adaptive picture into the page palette.
    private LinearGradientBrush EdgeGradient()
    {
        var color = (CanvasBrush as SolidColorBrush)?.Color
            ?? (ActualTheme == ElementTheme.Light ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black);
        GradientStop Stop(double offset, byte alpha) => new()
        {
            Offset = offset,
            Color = Color.FromArgb(alpha, color.R, color.G, color.B)
        };
        return new()
        {
            StartPoint = new(0, 0),
            EndPoint = new(0, 1),
            GradientStops = { Stop(0, 0x68), Stop(.18, 0x08), Stop(.60, 0x08), Stop(1, 0xBE) }
        };
    }

    private Brush CanvasBrush => OwnedBrush(ref canvasBrush, "SolidBackgroundFillColorBase");
    private Brush ContrastBrush => OwnedBrush(ref contrastBrush, "SystemColorWindowColor");

    private Brush? Backdrop(bool hasArtwork)
    {
        // Fluent layer and card colors are absent in the high contrast dictionary.
        if (surface == Surface.HighContrast) return ContrastBrush;
        if (surface == Surface.Opaque || !hasArtwork) return OwnedBrush(ref layerBrush, "LayerFillColorDefault");
        if (!ContainBackdrop) return AdaptiveLandscape ? CanvasBrush : null;
        return new SolidColorBrush(Polarity == StagePolarity.Lift
            ? Color.FromArgb(255, 240, 240, 240)
            : Color.FromArgb(255, 23, 25, 35));
    }

    private void ApplyPlate(bool art)
    {
        if (Plate is null) return;
        bool opticalPlate = UsesGlass && coverKey is not null && !imageFailed;
        Plate.CornerRadius = new CornerRadius(Variant == StageVariant.Unrefracted ? 18 : opticalPlate ? 23 : 8);
        if (opticalPlate)
        {
            ClearPlateBackground();
            return;
        }
        Plate.Background = surface switch
        {
            Surface.Standard when !DetachedPlate && art => StandardPlate(),
            Surface.HighContrast => ContrastBrush,
            _ => OwnedBrush(ref contentBrush, "CardBackgroundFillColorDefault")
        };
    }

    private void ClearPlateBackground()
    {
        if (Plate is not null && Plate.Background is not SolidColorBrush { Color.A: 0 })
            Plate.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private AcrylicBrush? standardPlate;
    private (StagePolarity Polarity, bool Adaptive) standardPlateKey;

    private AcrylicBrush StandardPlate()
    {
        var key = (Polarity, AdaptiveLandscape);
        if (standardPlate is not null && standardPlateKey == key) return standardPlate;
        standardPlateKey = key;
        var dark = Polarity == StagePolarity.Deepen;
        return standardPlate = new AcrylicBrush
        {
            TintColor = dark
                ? Windows.UI.Color.FromArgb(255, 32, 32, 32)
                : Windows.UI.Color.FromArgb(255, 250, 250, 250),
            TintOpacity = AdaptiveLandscape ? .32 : .55,
            TintLuminosityOpacity = AdaptiveLandscape ? .40 : .65,
            FallbackColor = dark
                ? Windows.UI.Color.FromArgb(255, 44, 44, 44)
                : Windows.UI.Color.FromArgb(255, 245, 245, 245)
        };
    }

    // Keep dynamic brushes attached to their stage so reevaluation does not affect another surface.
    private Brush? layerBrush, contentBrush, contrastBrush, canvasBrush;

    private static Brush OwnedBrush(ref Brush? cache, string colorKey) =>
        cache ??= (Brush)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            $"<SolidColorBrush xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' Color='{{ThemeResource {colorKey}}}'/>");

    private void ApplyClip()
    {
        if (!loaded || ActualWidth <= 0 || ActualHeight <= 0) return;
        if (!double.IsFinite(StageCornerRadius) || StageCornerRadius <= 0)
        {
            ReleaseClip();
            cornerMask.Visibility = Visibility.Collapsed;
            return;
        }
        var visual = ElementCompositionPreview.GetElementVisual(artworkLayers);
        var radius = Math.Min(StageCornerRadius, Math.Min(ActualWidth, ActualHeight) / 2);
        stageGeometry ??= visual.Compositor.CreateRoundedRectangleGeometry();
        stageClip ??= visual.Compositor.CreateGeometricClip(stageGeometry);
        stageGeometry.Size = new Vector2((float)ActualWidth, (float)ActualHeight);
        stageGeometry.CornerRadius = new Vector2((float)radius);
        visual.Clip = stageClip;
        var bounds = new Windows.Foundation.Rect(0, 0, ActualWidth, ActualHeight);
        cornerOuter.Rect = bounds;
        var rounded = new PathFigure { StartPoint = new(radius, 0), IsClosed = true, IsFilled = true };
        void Line(double x, double y) => rounded.Segments.Add(new LineSegment { Point = new(x, y) });
        void Arc(double x, double y) => rounded.Segments.Add(new ArcSegment
        {
            Point = new(x, y),
            Size = new(radius, radius),
            SweepDirection = SweepDirection.Clockwise
        });
        Line(ActualWidth - radius, 0);
        Arc(ActualWidth, radius);
        Line(ActualWidth, ActualHeight - radius);
        Arc(ActualWidth - radius, ActualHeight);
        Line(radius, ActualHeight);
        Arc(0, ActualHeight - radius);
        Line(0, radius);
        Arc(radius, 0);
        cornerInner.Figures.Clear();
        cornerInner.Figures.Add(rounded);
        cornerMask.Visibility = Visibility.Visible;
    }

    private void ReleaseClip()
    {
        if (stageClip is null) return;
        ElementCompositionPreview.GetElementVisual(artworkLayers).Clip = null;
        stageClip.Dispose();
        stageClip = null;
        stageGeometry?.Dispose();
        stageGeometry = null;
    }
}
