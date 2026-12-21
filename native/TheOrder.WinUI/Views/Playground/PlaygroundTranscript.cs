using System.Collections.Immutable;
using System.Collections.ObjectModel;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using TheOrder.Application.Playground;
using TheOrder.Presentation;
using Windows.System;

namespace TheOrder.WinUI.Views;

// A virtualized row keeps one current message. Subscribers only need the previous
// value for this notification, never a second snapshot between renders.
internal sealed class PlaygroundMessageItem(PlaygroundMessage message,
    Func<PlaygroundSource, Task> openSource, Func<Guid, Task> retry)
{
    public PlaygroundMessage Message { get; private set; } = message;
    public Func<PlaygroundSource, Task> OpenSource { get; } = openSource;
    public Func<Guid, Task> Retry { get; } = retry;
    public event Action<PlaygroundMessage>? Changed;

    public bool Update(PlaygroundMessage value)
    {
        if (Message == value) return false;
        var previous = Message;
        Message = value;
        Changed?.Invoke(previous);
        return true;
    }
}

// A transcript owns exactly one virtualized list. Only its selection, latest
// message and the user's scroll intent can authorize a queued scroll to the end.
internal sealed class PlaygroundTranscript : IDisposable
{
    private readonly ListView messages;
    private readonly MessageRows rows;
    private bool disposed;
    private ScrollViewer? viewer;
    private readonly PlaygroundScrollFollow follow = new();
    private PlaygroundScrollTicket? queuedLatestScroll;
    private long scrollExtentToken, scrollViewportToken;
    private bool draggingScrollbar, manipulating;
    private long inputUntil;
    private int inputDirection;
    private double lastOffset;

    public IReadOnlyList<PlaygroundMessageItem> Rows => rows;

    public PlaygroundTranscript(ListView messages, Func<PlaygroundSource, Task> openSource, Func<Guid, Task> retry)
    {
        this.messages = messages;
        rows = new(openSource, retry);
        messages.ItemsSource = rows;
        messages.Loaded += MessageListLoaded;
        messages.Unloaded += MessageListUnloaded;
        messages.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(MessageWheelChanged), true);
        messages.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(MessageKeyDown), true);
        messages.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(MessagePointerPressed), true);
        messages.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(MessagePointerEnded), true);
        messages.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(MessagePointerEnded), true);
        messages.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(MessagePointerEnded), true);
    }

    public bool Select(Guid? conversation, bool showLatest = true)
    {
        bool changed = follow.ConversationId != conversation;
        follow.Select(conversation);
        if (changed || !showLatest) ClearInput();
        if (!showLatest) follow.Suspend();
        return changed;
    }

    public PlaygroundScrollIntent? CaptureIntent() => follow.CaptureIntent();

    public bool AcceptTurn(PlaygroundScrollIntent intent)
    {
        if (!follow.AcceptOwnTurn(intent)) return false;
        ClearInput();
        return true;
    }

    public bool UpdateReply(PlaygroundMessage reply)
    {
        if (reply.ConversationId != follow.ConversationId ||
            rows.Count == 0 || rows[^1].Message.Id != reply.Id)
            return false;
        if (rows[^1].Update(reply)) QueueFollowLatest();
        return true;
    }

    public void Refresh(ImmutableArray<PlaygroundMessage> snapshot, bool followAccepted)
    {
        bool changed = rows.Refresh(follow.ConversationId, snapshot);
        bool latestChanged = follow.SetLatest(rows.LastOrDefault()?.Message.Id);
        if (changed || latestChanged || followAccepted) QueueFollowLatest();
    }

    public void ShowMessage(Guid id)
    {
        if (rows.FirstOrDefault(x => x.Message.Id == id) is { } row)
            messages.ScrollIntoView(row, ScrollIntoViewAlignment.Leading);
    }

    private void MessageListLoaded(object sender, RoutedEventArgs e)
    {
        if (disposed) return;
        DetachViewer();
        viewer = VisualTree.Find<ScrollViewer>(messages);
        if (viewer is null) return;
        lastOffset = viewer.VerticalOffset;
        scrollExtentToken = viewer.RegisterPropertyChangedCallback(ScrollViewer.ScrollableHeightProperty,
            MessageViewportChanged);
        scrollViewportToken = viewer.RegisterPropertyChangedCallback(ScrollViewer.ViewportHeightProperty,
            MessageViewportChanged);
        viewer.ViewChanged += MessageViewChanged;
        viewer.DirectManipulationStarted += MessageManipulationStarted;
        viewer.DirectManipulationCompleted += MessageManipulationCompleted;
        QueueFollowLatest();
    }

    private void MessageListUnloaded(object sender, RoutedEventArgs e)
    {
        follow.Invalidate();
        ClearInput();
        DetachViewer();
    }

    private void DetachViewer()
    {
        if (viewer is null) return;
        viewer.UnregisterPropertyChangedCallback(ScrollViewer.ScrollableHeightProperty, scrollExtentToken);
        viewer.UnregisterPropertyChangedCallback(ScrollViewer.ViewportHeightProperty, scrollViewportToken);
        viewer.ViewChanged -= MessageViewChanged;
        viewer.DirectManipulationStarted -= MessageManipulationStarted;
        viewer.DirectManipulationCompleted -= MessageManipulationCompleted;
        viewer = null;
    }

    private void MessageViewportChanged(DependencyObject sender, DependencyProperty property)
    {
        if (!disposed && viewer is { } scroll &&
            follow.ObserveLayout(scroll.ScrollableHeight, scroll.ViewportHeight))
            QueueFollowLatest();
    }

    private void ClearInput()
    {
        inputUntil = 0;
        inputDirection = 0;
        draggingScrollbar = manipulating = false;
    }

    private void BeginInput(int direction)
    {
        follow.Suspend();
        inputDirection = direction;
        inputUntil = Environment.TickCount64 + 1500;
    }

    private void MessageWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        int delta = e.GetCurrentPoint(messages).Properties.MouseWheelDelta;
        if (delta == 0) return;
        BeginInput(delta > 0 ? -1 : 1);
        QueueUserEndCheck();
    }

    private void MessageKeyDown(object sender, KeyRoutedEventArgs e)
    {
        int direction = e.Key switch
        {
            VirtualKey.Up or VirtualKey.PageUp or VirtualKey.Home => -1,
            VirtualKey.Down or VirtualKey.PageDown or VirtualKey.End => 1,
            VirtualKey.Space => Keyboard.IsDown(VirtualKey.Shift)
                ? -1
                : 1,
            _ => 0
        };
        if (direction == 0) return;
        BeginInput(direction);
        QueueUserEndCheck();
    }

    private void MessagePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        // Scrollbar drags have no wheel/key event. Text selection and clicking
        // normal message actions do not themselves change the reading choice.
        for (var node = e.OriginalSource as DependencyObject; node is not null &&
            node != messages; node = VisualTreeHelper.GetParent(node))
            if (node is Microsoft.UI.Xaml.Controls.Primitives.ScrollBar)
            {
                draggingScrollbar = true;
                BeginInput(0);
                return;
            }
    }

    private void MessagePointerEnded(object sender, PointerRoutedEventArgs e)
    {
        if (!draggingScrollbar) return;
        draggingScrollbar = false;
        ResumeMessageFollowAtEnd();
    }

    private void MessageManipulationStarted(object? sender, object e)
    {
        manipulating = true;
        BeginInput(0);
    }

    private void MessageManipulationCompleted(object? sender, object e)
    {
        manipulating = false;
        ResumeMessageFollowAtEnd();
    }

    private void MessageViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (viewer is not { } scroll) return;
        double offset = scroll.VerticalOffset;
        if (draggingScrollbar || manipulating || Environment.TickCount64 <= inputUntil)
        {
            if (draggingScrollbar || manipulating)
            {
                if (offset < lastOffset - .5)
                    inputDirection = -1;
                else if (offset > lastOffset + .5) inputDirection = 1;
            }
            if (inputDirection < 0 && offset < lastOffset - .5)
                follow.Suspend();
            else if (inputDirection > 0 && !draggingScrollbar && !manipulating)
                ResumeMessageFollowAtEnd();
        }
        lastOffset = offset;
    }

    private void QueueUserEndCheck()
    {
        long generation = follow.Generation;
        messages.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (!disposed && follow.Generation == generation)
                ResumeMessageFollowAtEnd();
        });
    }

    private void ResumeMessageFollowAtEnd()
    {
        if (inputDirection <= 0 || draggingScrollbar || manipulating ||
            viewer is not { ViewportHeight: > 0 } scroll
            || scroll.ScrollableHeight - scroll.VerticalOffset > 80)
            return;
        bool wasFollowing = follow.Following;
        follow.ResumeAtEnd();
        if (!wasFollowing) QueueFollowLatest();
    }

    public void QueueFollowLatest()
    {
        if (disposed || viewer is null || !messages.IsLoaded || !follow.TryCapture(out var ticket))
            return;
        var pending = queuedLatestScroll;
        queuedLatestScroll = ticket;
        if (pending is null && !messages.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            FollowLatest))
            queuedLatestScroll = null;
    }

    private void FollowLatest()
    {
        if (queuedLatestScroll is not { } current) return;
        queuedLatestScroll = null;
        if (disposed || !follow.IsCurrent(current)
            || viewer is not { } scroll || !messages.IsLoaded || draggingScrollbar || manipulating)
            return;
        if (rows.LastOrDefault()?.Message.Id == current.LastMessageId)
            scroll.ChangeView(null, scroll.ScrollableHeight, null, true);
    }

    private sealed class MessageRows(Func<PlaygroundSource, Task> openSource, Func<Guid, Task> retry)
        : ObservableCollection<PlaygroundMessageItem>
    {
        public bool Refresh(Guid? selected, ImmutableArray<PlaygroundMessage> snapshot)
        {
            // Replace another conversation with one reset. Keep individual changes
            // for the same conversation so the reader does not lose their place.
            if (selected is null)
            {
                if (Count == 0) return false;
                Clear();
                return true;
            }
            bool replace = Count == 0 || this[0].Message.ConversationId != selected;
            IList<PlaygroundMessageItem> rows = replace ? Items : this;
            bool changed = replace && Count != 0;
            if (changed) rows.Clear();
            int index = 0;
            foreach (var message in snapshot)
            {
                if (message.ConversationId != selected) continue;
                if (index == rows.Count)
                {
                    rows.Add(new(message, openSource, retry));
                    changed = true;
                }
                else changed |= rows[index].Update(message);
                index++;
            }
            while (Count > index)
            {
                RemoveAt(Count - 1);
                changed = true;
            }
            if (replace && changed)
            {
                OnPropertyChanged(new(nameof(Count)));
                OnPropertyChanged(new("Item[]"));
                OnCollectionChanged(new(System.Collections.Specialized.NotifyCollectionChangedAction.Reset));
            }
            return changed;
        }
    }

    internal object ScrollEvidence => new
    {
        follow.Following,
        follow.Generation,
        follow.ConversationId,
        follow.LastMessageId,
        offset = viewer?.VerticalOffset,
        extent = viewer?.ScrollableHeight,
        viewport = viewer?.ViewportHeight,
        latestScrollQueued = queuedLatestScroll is not null
    };

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        follow.Invalidate();
        DetachViewer();
        messages.Loaded -= MessageListLoaded;
        messages.Unloaded -= MessageListUnloaded;
    }
}
