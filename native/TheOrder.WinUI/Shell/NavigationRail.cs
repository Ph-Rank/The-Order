using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using TheOrder.Presentation;
using TheOrder.WinUI.Views;

namespace TheOrder.WinUI;

// The selected section follows committed navigation. A click can still be
// rejected by the unsaved-changes dialog before the indicator should move.
internal sealed class NavigationRail
{
    private readonly NavigationView navigation;
    private readonly FrameworkElement indicator;
    private readonly Dictionary<WorkspacePage, RailNavigationItem> items;
    private NavigationViewItem? target;
    private bool queued, translationReady;

    internal NavigationViewItem? DrawnTarget { get; private set; }
    internal float Position { get; private set; } = float.NaN;
    internal long AnimationCount { get; private set; }

    internal NavigationRail(NavigationView navigation, FrameworkElement indicator)
    {
        this.navigation = navigation;
        this.indicator = indicator;
        items = Items().ToDictionary(Destination);
        navigation.SizeChanged += OnNavigationSizeChanged;
    }

    internal static WorkspacePage Destination(NavigationViewItem item) =>
        Enum.Parse<WorkspacePage>((string)item.Tag, ignoreCase: true);

    private IEnumerable<RailNavigationItem> Items() =>
        navigation.MenuItems.Concat(navigation.FooterMenuItems).OfType<RailNavigationItem>();

    internal void Select(WorkspacePage section)
    {
        target = items[section];
        if (!ReferenceEquals(navigation.SelectedItem, target)) navigation.SelectedItem = target;
        QueuePosition();
    }

    private void OnNavigationSizeChanged(object sender, SizeChangedEventArgs args)
    {
        var items = Items().ToArray();
        if (items.Length == 0) return;

        // Leave room for the divider when the primary and footer destinations share a short pane.
        var height = Math.Clamp(Math.Floor((args.NewSize.Height - 8) / items.Length), 56, RailNavigationItem.DefaultHeight);
        foreach (var item in items)
            if (item.Height != height) item.Height = height;

        QueuePosition();
    }

    internal void QueuePosition()
    {
        if (queued || target is null) return;
        queued = navigation.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, PositionRailIndicator);
    }

    private void PositionRailIndicator()
    {
        queued = false;
        if (target is not { IsLoaded: true } current || !navigation.IsHitTestVisible || current.ActualHeight <= 0)
        {
            indicator.Visibility = Visibility.Collapsed;
            return;
        }

        try
        {
            // Transform the layout position in the parent. During a resize the
            // item's own visual includes a transient WinUI reposition animation.
            if (VisualTreeHelper.GetParent(current) is not UIElement parent)
            {
                indicator.Visibility = Visibility.Collapsed;
                return;
            }
            var location = parent.TransformToVisual(navigation).TransformPoint(new(0, current.ActualOffset.Y));
            var y = (float)(location.Y + (current.ActualHeight - indicator.Height) / 2);
            var move = DrawnTarget is not null && !ReferenceEquals(DrawnTarget, current);
            if (!move && y == Position && indicator.Visibility == Visibility.Visible &&
                InteractionMotion.Enabled)
                return;
            if (!translationReady)
            {
                ElementCompositionPreview.SetIsTranslationEnabled(indicator, true);
                translationReady = true;
            }
            var visual = ElementCompositionPreview.GetElementVisual(indicator);
            var end = new Vector3(0, y, 0);
            if (move && InteractionMotion.Enabled)
            {
                using var easing = visual.Compositor.CreateCubicBezierEasingFunction(new(.2f, .65f), new(.3f, 1));
                using var animation = visual.Compositor.CreateVector3KeyFrameAnimation();
                animation.InsertExpressionKeyFrame(0, "this.StartingValue");
                animation.InsertKeyFrame(1, end, easing);
                animation.Duration = TimeSpan.FromMilliseconds(210);
                animation.StopBehavior = AnimationStopBehavior.SetToFinalValue;
                visual.StartAnimation("Translation", animation);
                AnimationCount++;
            }
            else
            {
                visual.StopAnimation("Translation");
                visual.Properties.InsertVector3("Translation", end);
            }
            DrawnTarget = current;
            Position = y;
            indicator.Visibility = Visibility.Visible;
        }
        catch (Exception error)
        {
            App.TraceVisualFailure(error);
            indicator.Visibility = Visibility.Collapsed;
        }
    }
}
