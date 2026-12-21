using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.UI.ViewManagement;

namespace TheOrder.WinUI.Views;

internal enum PageMotion { Fade, Rise, Forward, Back, Reflow }

internal readonly record struct PageFadeEvidence(int Starts, bool Pending, float InitialOpacity,
    int DurationMilliseconds, float Opacity, float TravelX, float TravelY);

internal static class InteractionMotion
{
    internal const int PageDurationMilliseconds = 220;
    private static readonly UISettings settings = new();
    private static readonly ConditionalWeakTable<FrameworkElement, PageEntrance> entrances = new();
    private static bool allowed = true;

    internal static bool HighContrast { get; private set; }
    internal static event Action? PolicyChanged;

    internal static void ApplyPolicy(bool motionAllowed, bool highContrast)
    {
        if (allowed == motionAllowed && HighContrast == highContrast) return;
        allowed = motionAllowed;
        HighContrast = highContrast;
        if (!motionAllowed)
            foreach (var entry in entrances) entry.Value.Stop();
        PolicyChanged?.Invoke();
    }

    internal static bool Enabled
    {
        get
        {
            try
            {
                return allowed && settings.AnimationsEnabled;
            }
            catch
            {
                return false;
            }
        }
    }

    internal static void EnterPage(FrameworkElement element, PageMotion motion = PageMotion.Fade,
        Action? started = null, Action<Exception>? failed = null)
    {
        element.Visibility = Visibility.Visible;
        if (!Enabled)
        {
            StopPage(element);
            return;
        }
        entrances.GetValue(element, static host => new(host)).Begin(HighContrast ? PageMotion.Fade : motion, started, failed);
    }

    internal static void StopPage(FrameworkElement element)
    {
        if (entrances.TryGetValue(element, out var entrance)) entrance.Stop();
    }

    internal static PageFadeEvidence? PageEvidence(FrameworkElement element) =>
        entrances.TryGetValue(element, out var entrance) ? entrance.Evidence : null;

    internal static void RevealContent(FrameworkElement element, float startOpacity = .5f)
    {
        if (!Enabled) return;
        if (element.IsLoaded)
        {
            FadeIn(element, startOpacity, 180);
            return;
        }
        element.Loaded += OnLoaded;
        void OnLoaded(object sender, RoutedEventArgs args)
        {
            element.Loaded -= OnLoaded;
            FadeIn(element, startOpacity, 180);
        }
    }

    internal static void StopReveal(FrameworkElement element)
    {
        try
        {
            ElementCompositionPreview.GetElementVisual(element).StopAnimation("Opacity");
        }
        catch (Exception error)
        {
            App.TraceVisualFailure(error);
        }
    }

    private static void FadeIn(FrameworkElement element, float startOpacity, int milliseconds)
    {
        if (!element.IsLoaded || !Enabled) return;
        try
        {
            var visual = ElementCompositionPreview.GetElementVisual(element);
            using var easing = visual.Compositor.CreateCubicBezierEasingFunction(new(.18f, .65f), new(.28f, 1));
            using var animation = visual.Compositor.CreateScalarKeyFrameAnimation();
            animation.InsertKeyFrame(0, startOpacity);
            animation.InsertKeyFrame(1, 1, easing);
            animation.Duration = TimeSpan.FromMilliseconds(milliseconds);
            animation.StopBehavior = Microsoft.UI.Composition.AnimationStopBehavior.SetToFinalValue;
            visual.StartAnimation("Opacity", animation);
        }
        catch (Exception error)
        {
            App.TraceVisualFailure(error);
        }
    }

    internal static void SetReposition(FrameworkElement element, bool enabled)
    {
        element.Transitions = enabled && Enabled
            ? new TransitionCollection { new RepositionThemeTransition { IsStaggeringEnabled = false } }
            : null;
    }

    private sealed class PageEntrance(FrameworkElement host)
    {
        private float initialOpacity;
        private int duration;
        private Visual? visual;
        private Vector3 travel;
        private bool translationEnabled;
        private bool pending;
        private int starts;
        private Action? started;
        private Action<Exception>? failed;

        internal PageFadeEvidence Evidence => new(starts, pending, initialOpacity, duration,
            visual?.Opacity ?? 1, travel.X, travel.Y);

        internal void Begin(PageMotion motion, Action? onStarted, Action<Exception>? onFailure)
        {
            started = onStarted;
            failed = onFailure;
            try
            {
                // Set the start opacity before the first commit of the destination.
                // Begin the clock after layout so a slow measure cannot consume the fade.
                visual ??= ElementCompositionPreview.GetElementVisual(host);
                visual.StopAnimation("Opacity");
                // Reflow keeps the same collection in view. Give the new layout a lighter entrance.
                duration = motion == PageMotion.Reflow ? 160 : PageDurationMilliseconds;
                initialOpacity = motion == PageMotion.Reflow ? .72f : .38f;
                visual.Opacity = initialOpacity;
                travel = motion switch
                {
                    PageMotion.Reflow => new(0, 7, 0),
                    PageMotion.Rise => new(0, 12, 0),
                    PageMotion.Forward => new(22, 0, 0),
                    PageMotion.Back => new(-16, 0, 0),
                    _ => Vector3.Zero
                };
                if (!translationEnabled && travel != Vector3.Zero)
                {
                    ElementCompositionPreview.SetIsTranslationEnabled(host, true);
                    translationEnabled = true;
                }
                if (translationEnabled)
                {
                    visual.StopAnimation("Translation");
                    visual.Properties.InsertVector3("Translation", travel);
                }
                if (pending) return;
                pending = true;
                CompositionTarget.Rendering += OnRendering;
                host.Unloaded += OnUnloaded;
            }
            catch (Exception error)
            {
                Fail(error);
            }
        }

        private void OnRendering(object? sender, object args)
        {
            Unsubscribe();
            if (!Enabled || !host.IsLoaded || host.Visibility != Visibility.Visible)
            {
                Stop();
                return;
            }
            try
            {
                var target = visual!;
                using var easing = target.Compositor.CreateCubicBezierEasingFunction(new(.14f, .76f), new(.22f, 1));
                using var animation = target.Compositor.CreateScalarKeyFrameAnimation();
                animation.InsertKeyFrame(0, initialOpacity);
                animation.InsertKeyFrame(1, 1, easing);
                animation.Duration = TimeSpan.FromMilliseconds(duration);
                animation.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                target.Opacity = 1;
                target.StartAnimation("Opacity", animation);
                if (travel != Vector3.Zero)
                {
                    // Move only the content. The rail, title bar and scroll coordinates stay put.
                    using var slide = target.Compositor.CreateVector3KeyFrameAnimation();
                    slide.InsertKeyFrame(0, travel);
                    slide.InsertKeyFrame(1, Vector3.Zero, easing);
                    slide.Duration = animation.Duration;
                    slide.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                    target.Properties.InsertVector3("Translation", Vector3.Zero);
                    target.StartAnimation("Translation", slide);
                }
                started?.Invoke();
                starts++;
                started = null;
                failed = null;
            }
            catch (Exception error)
            {
                Fail(error);
            }
        }

        private void OnUnloaded(object sender, RoutedEventArgs args)
        {
            if (!host.IsLoaded) Stop();
        }

        private void Unsubscribe()
        {
            if (!pending) return;
            CompositionTarget.Rendering -= OnRendering;
            host.Unloaded -= OnUnloaded;
            pending = false;
        }

        internal void Stop()
        {
            Unsubscribe();
            started = null;
            failed = null;
            if (visual is not { } target) return;
            visual = null;
            try
            {
                target.StopAnimation("Opacity");
                target.Opacity = 1;
                if (translationEnabled)
                {
                    target.StopAnimation("Translation");
                    target.Properties.InsertVector3("Translation", Vector3.Zero);
                }
            }
            catch (Exception error)
            {
                App.TraceVisualFailure(error);
            }
        }

        private void Fail(Exception error)
        {
            var report = failed;
            Stop();
            if (report is null)
                App.TraceVisualFailure(error);
            else report(error);
        }
    }
}
