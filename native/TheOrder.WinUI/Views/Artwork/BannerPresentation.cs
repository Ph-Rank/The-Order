using System.Diagnostics;
using Microsoft.UI.Xaml.Media;

namespace TheOrder.WinUI.Views;

// Both heroes publish artwork, plate and text on the same rendering tick.
// The catalog fades the frame in, details expand the host under a fading preview.
internal sealed class BannerPresentation
{
    private enum Phase { Hidden, AwaitingLayout, Scheduled, Expanding, Visible }

    private readonly Grid frame;
    private readonly ArtworkStage stage;
    private readonly FrameworkElement preview;
    private readonly DetailsBannerHost? host;
    private readonly FrameworkElement previewContent;
    private const double RevealMilliseconds = 190;
    private long revealStarted;
    private double startHeight;
    private Phase phase;

    internal bool Pending { get; private set; }
    internal bool Queued => phase == Phase.Scheduled;
    internal bool IsRevealing => phase == Phase.Expanding;
    internal int RevealCount { get; private set; }

    internal BannerPresentation(Grid frame, ArtworkStage stage, FrameworkElement preview)
    {
        this.frame = frame;
        this.stage = stage;
        this.preview = previewContent = preview;
        frame.Loaded += (_, _) =>
        {
            if (host is not null) CompositionTarget.Rendering += OnArrival;
            TryReveal();
        };
        frame.Unloaded += (_, _) =>
        {
            if (frame.IsLoaded) return;
            CompositionTarget.Rendering -= OnArrival;
            Reset();
        };
        stage.PresentationChanged += () =>
        {
            if (host is null && !stage.PresentationReady) Reset();
            TryReveal();
        };
    }

    internal BannerPresentation(DetailsBannerHost host, Grid frame, ArtworkStage stage,
        FrameworkElement preview, FrameworkElement previewContent) : this(frame, stage, preview)
    {
        this.host = host;
        this.previewContent = previewContent;
        frame.SizeChanged += (_, _) =>
        {
            if (IsRevealing) CompleteReveal();
        };
    }

    internal void SetPending(bool value)
    {
        Pending = value;
        if (value)
            Reset();
        else TryReveal();
    }

    internal void Reset()
    {
        if (host is null && phase == Phase.Visible) InteractionMotion.StopReveal(frame);
        TransitionTo(Phase.Hidden);
        frame.Opacity = 0;
        frame.IsHitTestVisible = false;
        if (host is not null)
        {
            host.UsePreviewHeight = true;
            preview.Opacity = previewContent.Opacity = 1;
        }
        preview.Visibility = Visibility.Visible;
    }

    internal void ApplyMotionPolicy()
    {
        if (IsRevealing && !InteractionMotion.Enabled) CompleteReveal();
    }

    // Observe global layout only while the scene is waiting for its final geometry.
    private void TransitionTo(Phase next)
    {
        if (phase == next) return;
        if (phase == Phase.AwaitingLayout) frame.LayoutUpdated -= LayoutChanged;
        if (phase == Phase.Expanding) host!.ClearValue(FrameworkElement.HeightProperty);
        if ((Queued || IsRevealing) && next != Phase.Expanding)
            CompositionTarget.Rendering -= Render;
        phase = next;
        if (next == Phase.AwaitingLayout) frame.LayoutUpdated += LayoutChanged;
        if (next == Phase.Scheduled) CompositionTarget.Rendering += Render;
    }

    private void LayoutChanged(object? sender, object args) => TryReveal();

    // A scene ready before the page's first draw needs only the page transition.
    // Once a preview has been seen, expand it as the artwork becomes available.
    private void OnArrival(object? sender, object args)
    {
        CompositionTarget.Rendering -= OnArrival;
        if (frame.IsLoaded && !Pending && Ready) CompleteReveal();
    }

    private void TryReveal()
    {
        if (phase is not (Phase.Hidden or Phase.AwaitingLayout) || Pending || !frame.IsLoaded) return;
        TransitionTo(Ready ? Phase.Scheduled : Phase.AwaitingLayout);
    }

    private bool Ready => stage.CoverKey is null || stage.HasCurrentPresentation;

    private void Render(object? sender, object args)
    {
        if (IsRevealing)
        {
            var progress = Stopwatch.GetElapsedTime(revealStarted).TotalMilliseconds / RevealMilliseconds;
            if (progress >= 1)
            {
                CompleteReveal();
                return;
            }
            var expansion = progress * progress * (3 - 2 * progress);
            host!.Height = startHeight + (frame.DesiredSize.Height - startHeight) * expansion;
            // The page can itself be translucent during navigation. A background alone
            // cannot hide a second title underneath it, so hand off the two text layers.
            previewContent.Opacity = Math.Max(0, 1 - progress * 4);
            frame.Opacity = progress < .25 ? 0 : 1;
            preview.Opacity = 1 - Math.Max(0, (progress - .25) / .75);
            return;
        }

        // Recheck after layout. A new image or size may have invalidated the draw.
        if (!Queued) return;
        if (!frame.IsLoaded || !Ready)
        {
            TransitionTo(frame.IsLoaded ? Phase.AwaitingLayout : Phase.Hidden);
            return;
        }
        if (host is null)
        {
            CompleteReveal();
            if (!stage.IsShowingCachedFrame) InteractionMotion.RevealContent(frame, .72f);
        }
        else if (stage.CoverKey is null || stage.ImageUnavailable || !InteractionMotion.Enabled || host.ActualHeight <= 0)
            CompleteReveal();
        else
        {
            // A slow first draw must not consume time from the reveal.
            startHeight = host.ActualHeight;
            revealStarted = Stopwatch.GetTimestamp();
            RevealCount++;
            TransitionTo(Phase.Expanding);
        }
    }

    private void CompleteReveal()
    {
        frame.Opacity = 1;
        preview.Visibility = Visibility.Collapsed;
        if (host is not null) host.UsePreviewHeight = false;
        frame.IsHitTestVisible = true;
        TransitionTo(Phase.Visible);
    }
}
