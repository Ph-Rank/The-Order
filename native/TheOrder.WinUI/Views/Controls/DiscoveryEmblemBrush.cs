using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Media;
using TheOrder.WinUI.Materials;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace TheOrder.WinUI.Views;

// Keep the rotating light inside the brush. XAML owns its connection to the page
// or refresh button, including window teardown while a request is still pending.
internal sealed partial class DiscoveryEmblemBrush(ElementTheme theme, bool animate, Action<DiscoveryEmblemBrush> fallback) : XamlCompositionBrushBase
{
    private const float Size = 128;
    private MaterialResources? resources;
    internal bool Animated { get; } = animate;
    internal bool Ready { get; private set; }

    protected override void OnConnected()
    {
        if (resources is not null) return;
        var owned = resources = new MaterialResources();
        try
        {
            var compositor = CompositionTarget.GetCompositorForCurrentThread();
            var light = theme == ElementTheme.Light;
            var rest = InteractionMotion.HighContrast ? new UISettings().GetColorValue(UIColorType.Foreground)
                : light ? Color.FromArgb(255, 166, 166, 166) : Color.FromArgb(255, 131, 158, 174);
            var source = owned.Own(compositor.CreateColorBrush(rest));
            var emblem = owned.Own(LoadedImageSurface.StartLoadFromUri(new("ms-appx:///Assets/LoadingMark.png")));
            emblem.LoadCompleted += (_, args) =>
            {
                if (!ReferenceEquals(resources, owned)) return;
                if (args.Status == LoadedImageSourceLoadStatus.Success)
                    Ready = true;
                else
                    UseFallback(new InvalidOperationException($"Loading emblem: {args.Status}"));
            };
            var mask = owned.Own(compositor.CreateSurfaceBrush(emblem));
            mask.Stretch = CompositionStretch.Uniform;
            var brush = owned.Own(compositor.CreateMaskBrush());
            brush.Mask = mask;
            brush.Source = Animated ? Orbit(compositor, owned, source,
                light ? Color.FromArgb(255, 79, 129, 163) : Color.FromArgb(255, 156, 221, 255)) : source;
            CompositionBrush = brush;
        }
        catch (Exception error)
        {
            UseFallback(error);
        }
    }

    private static CompositionSurfaceBrush Orbit(Compositor compositor, MaterialResources owned,
        CompositionColorBrush background, Color highlight)
    {
        var scene = owned.Own(compositor.CreateContainerVisual());
        scene.Size = new(Size);
        var rest = owned.Own(compositor.CreateSpriteVisual());
        rest.RelativeSizeAdjustment = Vector2.One;
        rest.Brush = background;
        scene.Children.InsertAtBottom(rest);

        var orbit = owned.Own(compositor.CreateContainerVisual());
        orbit.Size = new(Size * 2);
        orbit.Offset = new(-Size / 2, -Size / 2, 0);
        orbit.CenterPoint = new(Size, Size, 0);
        scene.Children.InsertAtTop(orbit);
        AddLight(new(.315f, .5f), 71);
        AddLight(new(.685f, .5f), 71);
        AddLight(new(.5f, .315f), 255);

        using var linear = compositor.CreateLinearEasingFunction();
        using var rotation = compositor.CreateScalarKeyFrameAnimation();
        rotation.InsertKeyFrame(0, 0);
        rotation.InsertKeyFrame(1, 360, linear);
        rotation.Duration = TimeSpan.FromMilliseconds(1080);
        rotation.IterationBehavior = AnimationIterationBehavior.Forever;
        orbit.StartAnimation(nameof(Visual.RotationAngleInDegrees), rotation);
        var surface = owned.Own(compositor.CreateVisualSurface());
        surface.SourceVisual = scene;
        surface.SourceSize = scene.Size;
        return owned.Own(compositor.CreateSurfaceBrush(surface));

        void AddLight(Vector2 center, byte alpha)
        {
            var brush = owned.Own(compositor.CreateRadialGradientBrush());
            brush.EllipseCenter = center;
            brush.EllipseRadius = new(.24f, .26f);
            brush.ColorStops.Add(owned.Own(compositor.CreateColorGradientStop(.06f,
                Color.FromArgb(alpha, highlight.R, highlight.G, highlight.B))));
            brush.ColorStops.Add(owned.Own(compositor.CreateColorGradientStop(1,
                Color.FromArgb(0, highlight.R, highlight.G, highlight.B))));
            var layer = owned.Own(compositor.CreateSpriteVisual());
            layer.RelativeSizeAdjustment = Vector2.One;
            layer.Brush = brush;
            orbit.Children.InsertAtTop(layer);
        }
    }

    private void UseFallback(Exception error)
    {
        App.TraceVisualFailure(error);
        DispatcherQueue.TryEnqueue(() => fallback(this));
    }

    protected override void OnDisconnected()
    {
        CompositionBrush = null;
        var owned = resources;
        resources = null;
        Ready = false;
        owned?.Dispose();
    }
}
