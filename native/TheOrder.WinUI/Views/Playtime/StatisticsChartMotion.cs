using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;

namespace TheOrder.WinUI.Views;

// Play a finite reveal when fresh marks reach the viewport. Resizing and scrolling
// back to marks already seen keep the finished chart in place.
internal sealed class StatisticsChartMotion
{
    private readonly FrameworkElement chart;
    private Rect viewport;
    private bool pending;
    private Func<Storyboard>? prepare;
    private Storyboard? playing;

    internal StatisticsChartMotion(FrameworkElement chart)
    {
        this.chart = chart;
        chart.EffectiveViewportChanged += (_, args) =>
        {
            viewport = args.EffectiveViewport;
            TryShow();
        };
        chart.Unloaded += (_, _) =>
        {
            viewport = default;
            playing?.Stop();
            playing = null;
        };
    }

    internal void DataChanged()
    {
        pending = true;
        prepare = null;
    }

    internal void Prepared(Func<Storyboard>? reveal)
    {
        playing?.Stop();
        playing = null;
        prepare = pending ? reveal : null;
        TryShow();
    }

    private void TryShow()
    {
        if (prepare is not { } reveal || !chart.IsLoaded || viewport.Width <= 0
            || !(Math.Min(viewport.Bottom, chart.ActualHeight) - Math.Max(viewport.Top, 0) >= 32))
            return;
        prepare = null;
        pending = false;
        if (!InteractionMotion.Enabled) return;
        try
        {
            playing = reveal();
            playing.Begin();
        }
        catch (Exception error)
        {
            App.TraceVisualFailure(error);
        }
    }

    internal static void Add(Storyboard sequence, DependencyObject target, string property,
        double from, double to, int milliseconds, bool dependent = false)
    {
        var animation = new DoubleAnimation
        {
            From = from,
            To = to,
            Duration = TimeSpan.FromMilliseconds(milliseconds),
            FillBehavior = FillBehavior.Stop,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            EnableDependentAnimation = dependent
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        sequence.Children.Add(animation);
    }
}
