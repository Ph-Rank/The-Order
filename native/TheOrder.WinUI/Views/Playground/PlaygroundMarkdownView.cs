using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using TheOrder.Presentation;
using TheOrder.Application.Playground;
using Windows.ApplicationModel.DataTransfer;

namespace TheOrder.WinUI.Views;

// A message-owned renderer. It never fetches images or interprets HTML. Finished
// blocks stay stable while the active tail is coalesced by PlaygroundView.
internal sealed class PlaygroundMarkdownView : StackPanel
{
    private readonly Func<string, Task> openLink;
    private readonly Func<PlaygroundSource, Task>? openSource;
    private readonly PlaygroundCitations citations;
    private readonly List<Border> surfaces = [];
    private readonly List<Border> rules = [];
    private readonly List<Hyperlink> links = [];
    internal static readonly FontFamily Monospace = new("Consolas");
    private bool themePaintQueued;

    internal int RenderedCitations { get; private set; }

    public PlaygroundMarkdownView(string text, Func<string, Task> openLink, PlaygroundCitations citations,
        Func<PlaygroundSource, Task>? openSource = null)
    {
        this.openLink = openLink;
        this.openSource = openSource;
        Spacing = 12;
        this.citations = citations;
        new MarkdownLayout(this).Render(text);
        Loaded += (_, _) => QueuePaint();
        ActualThemeChanged += (_, _) => QueuePaint();
    }

    internal void ClearFormatting()
    {
        RenderedCitations = 0;
        surfaces.Clear();
        rules.Clear();
        links.Clear();
    }

    internal void StyleRule(Border border) => rules.Add(border);

    internal Border Code(string text, ScrollViewer body)
    {
        body.VerticalScrollMode = ScrollMode.Disabled;
        var box = new Grid { RowSpacing = 8 };
        box.DefineRows(GridLength.Auto, GridLength.Auto);
        var copy = new Button
        {
            FontSize = 12,
            Padding = new Thickness(8, 4, 8, 4),
            HorizontalAlignment = HorizontalAlignment.Right
        };
        PlaygroundAppearance.Apply(copy);
        copy.Content = PlaygroundAppearance.IconLabel("\uE8C8", "复制代码", 12);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(copy, "复制代码块");
        copy.Click += (_, _) => Copy(text);
        box.Children.Add(copy);
        Grid.SetRow(body, 1);
        box.Children.Add(body);
        var surface = new Border { Child = box, Padding = new Thickness(12), CornerRadius = new CornerRadius(8) };
        surfaces.Add(surface);
        return surface;
    }

    internal Hyperlink? Link(string? url)
    {
        if (!Allowed(url) || openSource is not null && !citations.AllowsUrl(url!)) return null;
        var link = new Hyperlink();
        links.Add(link);
        link.Click += async (_, _) =>
        {
            try
            {
                await openLink(url!);
            }
            catch { }
        };
        return link;
    }

    internal void Literal(string value, InlineCollection target, bool inLink)
    {
        foreach (var part in citations.Literal(value))
        {
            if (openSource is not null && part.Source is { } source)
            {
                RenderedCitations++;
                if (inLink)
                    target.Add(new Run { Text = part.Text });
                else
                {
                    var marker = new Hyperlink
                    {
                        UnderlineStyle = UnderlineStyle.None,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
                    };
                    // WORD JOINER prohibits an automatic break before the
                    // reference. Unicode superscripts need no UIElement box,
                    // padding or baseline compensation in the native text run.
                    marker.Inlines.Add(new Run { Text = part.Text });
                    links.Add(marker);
                    Microsoft.UI.Xaml.Automation.AutomationProperties
                        .SetName(marker, "引用 " + part.Number + "：" + source.Title);
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(marker,
                        "PlaygroundCitation-" + RenderedCitations);
                    marker.Click += async (_, _) =>
                    {
                        try
                        {
                            await openSource(source);
                        }
                        catch { }
                    };
                    target.Add(marker);
                }
            }
            else target.Add(new Run { Text = part.Source is null ? part.Text : "[未核验引用]" });
        }
    }

    private void Paint()
    {
        foreach (var surface in surfaces)
            surface.Background = PlaygroundAppearance.Brush(this, "PGSurfaceBrush");
        foreach (var rule in rules)
        {
            rule.BorderBrush = PlaygroundAppearance.Brush(this, "PGBorderBrush");
            if (rule.Height == 1) rule.Background = rule.BorderBrush;
        }
        foreach (var link in links)
            link.Foreground = PlaygroundAppearance.Brush(this, "PGTextBrush");
    }

    private void QueuePaint()
    {
        if (themePaintQueued) return;
        themePaintQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            themePaintQueued = false;
            if (IsLoaded) Paint();
        });
    }

    internal void RefreshTheme() => Paint();

    internal static bool Allowed(string? value) => PlaygroundEndpointPolicy.SafePublicUrl(value);

    internal static void Copy(string value)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(value);
            Clipboard.SetContent(package);
        }
        catch { /* Clipboard contention must not affect the saved reply. */ }
    }
}
