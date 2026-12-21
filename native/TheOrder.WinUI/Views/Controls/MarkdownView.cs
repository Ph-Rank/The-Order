using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using TheOrder.Presentation;

namespace TheOrder.WinUI.Views;
// Native AST renderer: no HTML, scripting, browser or credential-bearing requests.
public sealed class MarkdownView : StackPanel, IImageHost
{
    internal static readonly FontFamily Monospace =
        new(TheOrder.Platform.Windows.WindowsCompatibility.IsWindows11(Environment.OSVersion.Version)
        ? "Cascadia Mono"
        : "Consolas");
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text),
        typeof(string), typeof(MarkdownView), new PropertyMetadata("", (d, e) => ((MarkdownView)d).Render()));

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value ?? "");
    }

    public IImagePipeline Images { get; set; } = null!;
    public Func<string, Task>? OpenLink { get; set; }
    // Bundled help opts in. Regular Markdown has no access to these resources or navigation actions.
    internal Func<string, string, FrameworkElement?>? CreateEmbeddedFigure { get; set; }
    internal Func<string, Action?>? ResolveArticleLink { get; set; }
    private int images;
    private (string Text, IImagePipeline? Images, Func<string, Task>? Link, ElementTheme Theme)? rendered;

    internal int RenderCount { get; private set; }

    public MarkdownView()
    {
        Spacing = 12;
        Loaded += (_, _) => Render();
        ActualThemeChanged += (_, _) => Render();
    }

    private void Render()
    {
        var key = (Text: Text ?? "", Images, OpenLink, ActualTheme);
        if (rendered == key) return;
        rendered = key;
        RenderCount++;
        Children.Clear();
        images = 0;
        new MarkdownLayout(this).Render(key.Text);
    }

    internal CoverPresenter? Picture(string? url)
    {
        if (images >= 12 || !MarkdownContent.AllowedLink(url) || !url!.StartsWith("https://", StringComparison.Ordinal)
            || Images is null || ImageAddress.Remote(url, "markdown") is not { } key)
            return null;
        images++;
        return new()
        {
            SourceKey = key,
            MaxWidth = 640,
            Height = 280,
            PreserveEntireImage = true,
            HorizontalAlignment = HorizontalAlignment.Left
        };
    }

    internal Hyperlink? Link(string? value, bool automatic)
    {
        if (!automatic && value is not null && ResolveArticleLink?.Invoke(value) is { } navigate)
        {
            var link = new Hyperlink();
            link.Click += (_, _) => navigate();
            return link;
        }
        if (automatic && !MarkdownContent.AllowedLink(value)) return null;
        var url = MarkdownContent.ResolveLink(value);
        if (url is null) return null;
        var external = new Hyperlink();
        external.Click += async (_, _) =>
        {
            try
            {
                if (OpenLink is not null)
                    await OpenLink(url);
                else await Windows.System.Launcher.LaunchUriAsync(new Uri(url));
            }
            catch { /* Keep the readable text; no automatic navigation retry. */ }
        };
        return external;
    }
}
