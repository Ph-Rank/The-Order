using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.Foundation;

namespace TheOrder.WinUI.Views;

// Server-provided public search markup only. No credentials, private context,
// network access, scripts or native bridge enter this renderer.
internal sealed class PlaygroundSearchSuggestionsView : Grid, IDisposable
{
    private readonly TextBlock notice = new()
    {
        Text = "正在准备 Google 搜索建议…",
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap
    };
    private readonly string html;
    private readonly Func<string, Task> openLink;
    private PrivateBrowser? web;
    private bool disposed;
    private int blocked;

    internal string State { get; private set; } = "idle";
    internal int BlockedRequests => blocked;
    internal bool? InPrivate => web?.Core?.Profile.IsInPrivateModeEnabled;

    public PlaygroundSearchSuggestionsView(string html, Func<string, Task> openLink)
    {
        this.html = html;
        this.openLink = openLink;
        MinHeight = 56;
        Height = 116;
        Children.Add(notice);
        // The effective viewport observes all enclosing scrollers. Only an idle
        // card may create a browser, and a recycled card must qualify again.
        Loaded += (_, _) => TryStartVisible();
        EffectiveViewportChanged += (_, _) => TryStartVisible();
        Unloaded += (_, _) =>
        {
            if (!IsLoaded) Close();
        };
        SizeChanged += (_, e) => Height = e.NewSize.Width < 480 ? 164 : 116;
    }

    private void TryStartVisible()
    {
        if (disposed || State != "idle" || !IsLoaded || ActualWidth <= 0 || ActualHeight <= 0 || XamlRoot is null)
            return;
        try
        {
            var bounds = TransformToVisual(null).TransformBounds(new Rect(0, 0, ActualWidth, ActualHeight));
            if (!Intersects(bounds, new Rect(0, 0, XamlRoot.Size.Width, XamlRoot.Size.Height))) return;
            for (var ancestor = VisualTreeHelper.GetParent(this); ancestor is not null; ancestor = VisualTreeHelper
                .GetParent(ancestor))
            {
                if (ancestor is UIElement { Visibility: Visibility.Collapsed }) return;
                if (ancestor is ScrollViewer scroll && !Intersects(bounds, scroll.TransformToVisual(null)
                    .TransformBounds(new Rect(0, 0, scroll.ActualWidth, scroll.ActualHeight))))
                    return;
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or
            System.Runtime.InteropServices.COMException)
        {
            App.TraceVisualFailure(error);
            return;
        }
        _ = StartAsync();
    }

    private static bool Intersects(Rect a, Rect b) => a.X < b.X + b.Width && a.X + a.Width > b.X &&
        a.Y < b.Y + b.Height && a.Y + a.Height > b.Y;

    private async Task StartAsync()
    {
        if (Program.Profile is null || html.Length > 262144)
        {
            State = "unavailable";
            notice.Text = "Google 搜索建议未能呈现；此公开资料答复的展示仍需核验。";
            return;
        }
        State = "loading";
        var current = web = new PrivateBrowser(this);
        try
        {
            var core = await current.OpenAsync("PlaygroundPublicSearch", Fail);
            if (core is null) return;
            core.Settings.IsScriptEnabled = false;
            core.Settings.IsWebMessageEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            var environment = core.Environment;
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += (_, e) =>
            {
                if (web == current) blocked++;
                e.Response = environment.CreateWebResourceResponse(null, 403, "Blocked", "Content-Type: text/plain");
            };
            // WebView2 can represent in-memory HTML as a data URL. Admit only
            // this document, never arbitrary data: links embedded in the markup.
            var htmlPage =
                "<!doctype html><html><head><meta charset=\"utf-8\">" +
                "<meta http-equiv=\"Content-Security-Policy\" content=\"" +
                "default-src 'none'; script-src 'none'; style-src 'unsafe-inline'; " +
                "img-src 'none'; font-src 'none'; connect-src 'none'; frame-src 'none'; " +
                "object-src 'none'; base-uri 'none'; form-action 'none'\">" +
                "<meta name=\"color-scheme\" content=\"light dark\"></head>" +
                "<body style=\"margin:0;background:transparent;font-family:Segoe UI,sans-serif\">" +
                html + "</body></html>";
            string? document = "data:text/html;charset=utf-8;base64," + Convert
                .ToBase64String(System.Text.Encoding.UTF8.GetBytes(htmlPage));
            async Task FollowAsync(string uri, bool userInitiated)
            {
                if (web != current || !userInitiated || !PlaygroundMarkdownView.Allowed(uri)) return;
                try
                {
                    await openLink(uri);
                }
                catch { }
            }
            ulong? navigation = null;
            core.NavigationStarting += async (_, e) =>
            {
                if (web == current && navigation is null && e.Uri == document)
                {
                    navigation = e.NavigationId;
                    document = null;
                    return;
                }
                e.Cancel = true;
                await FollowAsync(e.Uri, e.IsUserInitiated);
            };
            core.NewWindowRequested += async (_, e) =>
            {
                e.Handled = true;
                await FollowAsync(e.Uri, e.IsUserInitiated);
            };
            core.NavigationCompleted += (_, e) =>
            {
                if (web != current || e.NavigationId != navigation) return;
                if (!e.IsSuccess)
                {
                    Fail();
                    return;
                }
                State = "ready";
                notice.Visibility = Visibility.Collapsed;
                current.Reveal(.72f);
            };
            core.Navigate(document);
        }
        catch
        {
            if (web == current && !disposed) Fail();
        }
    }

    private void Fail()
    {
        Close();
        State = "unavailable";
        notice.Text = "Google 搜索建议未能呈现；外部资源已阻止，此答复的展示仍需核验。";
        notice.Visibility = Visibility.Visible;
    }

    private void Close()
    {
        var previous = web;
        web = null;
        previous?.Dispose();
        if (!disposed)
        {
            State = "idle";
            notice.Visibility = Visibility.Visible;
        }
    }

    public void Dispose()
    {
        disposed = true;
        Close();
    }
}
