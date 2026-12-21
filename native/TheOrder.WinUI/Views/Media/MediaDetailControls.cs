namespace TheOrder.WinUI.Views;

internal static class MediaDetailControls
{
    internal static TextBlock Text(double size, string value = "") => new()
    {
        Text = value,
        FontSize = size,
        FontWeight = size >= 18 ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        TextWrapping = TextWrapping.Wrap,
        IsTextSelectionEnabled = true
    };

    internal static Button Button(string value) => new()
    {
        Content = value,
        MinHeight = 32,
        HorizontalAlignment = HorizontalAlignment.Left
    };

    internal static Button Button(string value, RoutedEventHandler click, string? id = null)
    {
        var button = Button(value);
        if (id is not null)
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(button, id);
        button.Click += click;
        return button;
    }

    internal static Button Jump(string glyph, string label, RoutedEventHandler click, string id)
    {
        var button = Button(label, click, id);
        button.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["CommandButtonStyle"];
        button.Content = ShellDialog.SymbolLabel(glyph, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
        return button;
    }

    internal static void ShowText(TextBlock label, string? text)
    {
        label.Text = text ?? "";
        label.Visibility = VisibilityFor.When(label.Text.Length > 0);
    }

    internal static void ShowAction(Button button, bool visible, bool enabled)
    {
        button.Visibility = VisibilityFor.When(visible);
        button.IsEnabled = enabled;
    }

    internal static Border MediaHeader(Grid heading, StackPanel labels, TextBlock kind, TextBlock relation)
    {
        kind.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["MediaTypeStyle"];
        labels.VerticalAlignment = VerticalAlignment.Center;
        relation.Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SecondaryTextStyle"];
        relation.Margin = new Thickness(0, 3, 0, 0);
        labels.Children.Add(relation);
        Grid.SetColumn(labels, 1);
        heading.Children.Add(labels);
        return new Border
        {
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SurfaceStyle"],
            Padding = new(22, 18, 22, 18),
            Child = heading
        };
    }

    internal static Border CreditCard(UIElement content) => new()
    {
        Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["CatalogCreditCardStyle"],
        Padding = new(12),
        Child = content
    };

    internal static Border CoverFrame(CoverPresenter image) => new()
    {
        Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["CatalogCreditCardStyle"],
        Padding = new(0),
        HorizontalAlignment = HorizontalAlignment.Left,
        VerticalAlignment = VerticalAlignment.Top,
        Child = image
    };

    internal static ScrollViewer DetailScroll(FrameworkElement content) => new()
    {
        Content = content,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };

    // Keep playable and readable sections visually separate from provenance and matching notes.
    internal static TextBlock ActionHeading(Expander section, string glyph)
    {
        var caption = new TextBlock
        {
            Text = (string)section.Header,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        var icon = new FontIcon
        {
            Glyph = glyph,
            Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["SectionGlyph"],
            FontSize = 17
        };
        var header = new Grid { ColumnSpacing = 12, Children = { icon, caption } };
        header.DefineColumns(GridLength.Auto, ResponsiveGrid.Star);
        Grid.SetColumn(caption, 1);
        section.Header = header;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetLabeledBy(section, caption);
        return caption;
    }

    internal static SmoothExpander Expand(string heading) => new()
    {
        Header = heading,
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Stretch
    };
}

// Music and episodes share the same disclosure affordance. The row owns its expanded state.
internal sealed class MediaRowButton : Button
{
    private readonly string collapsedCaption;
    private readonly TextBlock caption = new() { FontSize = 13 };
    private readonly FontIcon direction = new() { FontSize = 11 };

    internal MediaRowButton(string label)
    {
        collapsedCaption = label;
        Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["CommandButtonStyle"];
        Content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            IsHitTestVisible = false,
            Children = { caption, direction }
        };
        MinHeight = 30;
        Padding = new Thickness(6, 2, 6, 2);
        VerticalAlignment = VerticalAlignment.Top;
        ShowExpanded(false);
    }

    internal void ShowExpanded(bool expanded)
    {
        caption.Text = expanded ? "收起" : collapsedCaption;
        direction.Glyph = expanded ? "\uE70E" : "\uE70D";
    }
}

// The presenter owns load generations, resize and cancellation. React only to
// its current result: the first load may not even have started when a page opens.
internal sealed class RelatedCover
{
    private readonly CoverPresenter image;
    private readonly string revision;
    private readonly Action update;
    private (string? Main, string? Backup) sources;

    public bool UsingBackup { get; private set; }

    public RelatedCover(CoverPresenter image, string revision,
        string fallbackRevision, Panel actions, string retryId, Action? onBackup = null)
    {
        this.image = image;
        this.revision = revision;
        var retry = MediaDetailControls.Button("重试封面", (_, _) => image.RetryFailed(), retryId);
        actions.Children.Add(retry);
        retry.Visibility = Visibility.Collapsed;
        update = () =>
        {
            if ((image.CanRetry || image.SourceKey is null) && !UsingBackup && sources.Backup is { } backup
                && ImageAddress.Remote(backup, fallbackRevision) is { } key)
            {
                UsingBackup = true;
                onBackup?.Invoke();
                image.SourceKey = key;
            }
            retry.Visibility = VisibilityFor.When(image.CanRetry);
        };
        image.SourceStateChanged += update;
    }

    public void Show(string? url = null, string? fallback = null)
    {
        url ??= fallback;
        if (url == fallback) fallback = null;
        if (sources == (url, fallback)) return;
        sources = (url, fallback);
        UsingBackup = false;
        var key = ImageAddress.Remote(url, revision);
        if (key == image.SourceKey)
            update();
        else image.SourceKey = key;
    }
}

// One pending position per scroll viewer. Layout can complete after navigation,
// and restoring keyboard focus can scroll a second time. Neither pass may move
// the page after the user has taken over or a different page has been opened.
internal sealed class DetailPosition
{
    private readonly ScrollViewer view;
    private readonly Func<bool>? settled;
    private double? target;
    private bool queued, correcting;

    public long InputVersion { get; private set; }

    public DetailPosition(ScrollViewer view, UIElement? input = null, Func<bool>? settled = null)
    {
        this.view = view;
        this.settled = settled;
        view.Loaded += (_, _) => Resume();
        ((FrameworkElement)view.Content).SizeChanged += (_, _) => Resume();

        // The native scroller and nested controls may mark the event handled.
        input ??= view;
        Microsoft.UI.Xaml.Input.PointerEventHandler pointer = (_, _) => OnInput();
        input.AddHandler(UIElement.PointerWheelChangedEvent, pointer, true);
        input.AddHandler(UIElement.PointerPressedEvent, pointer, true);
        input.AddHandler(UIElement.KeyDownEvent,
            new Microsoft.UI.Xaml.Input.KeyEventHandler((_, _) => OnInput()), true);
    }

    private void OnInput()
    {
        InputVersion++;
        Cancel();
    }

    public void Cancel() => target = null;

    public void Restore(double offset)
    {
        target = offset;
        correcting = false;
        Resume();
    }

    public void Resume()
    {
        if (target is null || queued) return;
        queued = view.DispatcherQueue.TryEnqueue(Apply);
    }

    private void Apply()
    {
        if (target is not null && view.IsLoaded) view.UpdateLayout();
        queued = false;
        if (!view.IsLoaded || view.ViewportHeight <= 0 || target is not { } offset) return;
        if (correcting)
        {
            target = null;
            view.ChangeView(null, offset, null, true);
            return;
        }
        view.ChangeView(null, offset, null, true);
        if (settled?.Invoke() == false || target != offset) return;
        correcting = true;
        Resume();
    }
}
