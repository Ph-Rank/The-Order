using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Media;

namespace TheOrder.WinUI.Views;

// A tail inside the list, rather than a bottom event on the entire page. The
// same tail works in nested detail sections and in virtualized list footers.
public sealed class ScrollPageFooter : Grid
{
    private readonly LoadingMark progress = new()
    {
        Width = 16,
        Height = 16,
        HorizontalAlignment = HorizontalAlignment.Center
    };
    private readonly Button retry = new() { HorizontalAlignment = HorizontalAlignment.Center };
    private object? page, requested;
    private bool busy, requesting, queued;

    public Func<Task>? LoadNext { get; set; }

    public ScrollPageFooter()
    {
        MinHeight = 24;
        Visibility = Visibility.Collapsed;
        retry.Content = UiText.Get("重试此页");
        AutomationProperties.SetName(progress, UiText.Get("正在读取…"));
        Children.Add(progress);
        Children.Add(retry);
        retry.Click += (_, _) => StartNext();
        // WinUI observes nested viewports. Sample the actual geometry only on
        // a relevant change, including reattaching at an unchanged offset.
        EffectiveViewportChanged += (_, _) => QueueCheck();
        retry.IsEnabledChanged += (_, _) => QueueCheck();
        Loaded += (_, _) => QueueCheck();
    }

    public void Update(object? next, bool loading = false, bool retryRequired = false)
    {
        if (!Equals(page, next)) requested = null;
        page = next;
        if (retryRequired) requested = page;
        busy = loading;
        UpdateVisual();
        // The old footer may still be at the bottom of a previous query.
        // Re-evaluate only after the new rows have been arranged.
        if (page is not null) InvalidateArrange();
    }

    private void UpdateVisual()
    {
        Visibility = page is null ? Visibility.Collapsed : Visibility.Visible;
        var loading = page is not null && (busy || requesting && Equals(requested, page));
        progress.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        progress.IsActive = loading;
        retry.Visibility = page is not null && !loading && Equals(page, requested)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        QueueCheck();
        return size;
    }

    private void QueueCheck()
    {
        if (!IsLoaded || queued || busy || requesting || page is null || Equals(requested, page) || LoadNext is null)
            return;
        queued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            queued = false;
            try
            {
                if (IsLoaded && !busy && !requesting && page is not null && !Equals(requested, page) && AtTail())
                    StartNext();
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException or
                System.Runtime.InteropServices.COMException)
            {
                // A virtualized footer can be detached between measuring and the queued check.
                App.TraceVisualFailure(error);
            }
        });
    }

    private bool AtTail()
    {
        if (ActualHeight <= 0) return false;
        bool inScroller = false;
        for (DependencyObject? node = this; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is UIElement { Visibility: Visibility.Collapsed } or Control { IsEnabled: false })
                return false;
            if (node is not ScrollViewer scroll) continue;
            if (scroll.ViewportHeight <= 0) return false;
            var top = TransformToVisual(scroll).TransformPoint(new(0, 0)).Y;
            if (top + ActualHeight < 0 || top > scroll.ViewportHeight + 12) return false;
            inScroller = true;
        }
        return inScroller;
    }

    private async void StartNext()
    {
        if (busy || requesting || page is null || LoadNext is null) return;
        requested = page;
        requesting = true;
        UpdateVisual();
        try
        {
            await LoadNext();
        }
        catch (Exception error)
        {
            App.TraceVisualFailure(error);
        }
        finally
        {
            requesting = false;
            UpdateVisual();
            QueueCheck();
        }
    }
}
