using System.Text.Json;
using TheOrder.WinUI.Views;
using TheOrder.Platform.Windows;

namespace TheOrder.WinUI;

internal sealed class WalkthroughFixture(WindowSettings settings, WindowsWalkthroughSessions guides,
    CatalogViews catalog, Task<bool> startupReady, FixtureFiles output)
{
    private Window? walkthroughFixtureWindow;
    private WalkthroughReaderView? walkthroughFixtureView;
    private LocalDocumentReaderView? localReadingFixture;

    internal async Task RunAsync(JsonElement request)
    {
        if (!output.Active
            || !Program.Flag("WALKTHROUGH_TEST"))
            throw new InvalidOperationException("Explicit isolated walkthrough Test capability required");
        if (!await startupReady.WaitAsync(TimeSpan.FromSeconds(30)))
            throw new InvalidOperationException("Test startup incomplete");
        var action = request.GetProperty("value").GetString();
        switch (action)
        {
            case "local-file":
                var filename = request.GetProperty("file").GetString();
                if (filename is not ("sample.txt" or "sample.pdf" or "sample.doc" or "sample.docx" or
                    "sample.xls" or "sample.xlsx" or "sample.png" or "sample.jpeg" or "sample.jpg"))
                    throw new InvalidDataException("Synthetic fixture file required");
                walkthroughFixtureWindow?.Close();
                walkthroughFixtureView?.Dispose();
                localReadingFixture?.Dispose();
                walkthroughFixtureView = null;
                localReadingFixture = new(guides) { Margin = new Thickness(20) };
                walkthroughFixtureWindow = new Window
                {
                    Title = "The Order · 只读文档验证（Test）",
                    Content = new Border
                    {
                        Child = localReadingFixture,
                        Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color
                            .FromArgb(255, 32, 34, 39))
                    }
                };
                walkthroughFixtureWindow.Activate();
                walkthroughFixtureWindow.AppWindow.Resize(new Windows.Graphics.SizeInt32(1600, 1300));
                await localReadingFixture
                    .SetFilesAsync([new(Path.Combine(output.Directory, "documents", filename), filename, "guide")]);
                break;
            case "local-page":
                await (localReadingFixture?.PageForTestAsync(request.GetProperty("page").GetInt32()) ??
                    throw new InvalidOperationException());
                break;
            case "local-zoom":
                localReadingFixture?.ZoomForTest(request.GetProperty("zoom").GetDouble());
                break;
            case "local-size":
                int localWidth = request.GetProperty("width").GetInt32();
                if (localWidth is not (480 or 900)) throw new InvalidDataException();
                double localScale = localReadingFixture?.XamlRoot?.RasterizationScale ?? 1;
                walkthroughFixtureWindow?.AppWindow
                    .Resize(new Windows.Graphics.SizeInt32((int)(localWidth * localScale), (int)(640 * localScale)));
                break;
            case "local-capture":
                string captureName = request.GetProperty("name").GetString() ?? "";
                if (!FixtureFiles.ValidLabel(captureName)) throw new InvalidDataException();
                await output.CaptureAsync(localReadingFixture ?? throw new InvalidOperationException(), captureName);
                break;
            case "local-close":
                walkthroughFixtureWindow?.Close();
                localReadingFixture?.Dispose();
                walkthroughFixtureWindow = null;
                localReadingFixture = null;
                break;
            case "open":
                string work = request.GetProperty("work").GetString() ?? "";
                if (work is not ("198" or "384" or "5882" or "2156" or "53" or "86"))
                    throw new InvalidDataException("Bounded public samples only");
                walkthroughFixtureWindow?.Close();
                walkthroughFixtureView?.Dispose();
                settings.Browsing.Policy.Set(request.TryGetProperty("nsfw", out var nsfw) && nsfw.GetBoolean());
                walkthroughFixtureView = new(guides.Reader, work, () => catalog.Online.AuthGeneration)
                { Margin = new Thickness(24) };
                walkthroughFixtureWindow = new Window
                {
                    Title = "The Order · 网络攻略（Test）",
                    Content = new Border { Child = walkthroughFixtureView }
                };
                if (walkthroughFixtureWindow.Content is Border surface)
                {
                    void Background() => surface.Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(
                        surface.ActualTheme == ElementTheme.Dark
                            ? Windows.UI.Color.FromArgb(255, 21, 23, 29)
                            : Windows.UI.Color.FromArgb(255, 252, 252, 255));
                    surface.ActualThemeChanged += (_, _) => Background();
                    Background();
                }
                walkthroughFixtureWindow.Activate();
                walkthroughFixtureWindow.AppWindow.Resize(new Windows.Graphics.SizeInt32(1800, 1500));
                break;
            case "read":
                await (walkthroughFixtureView?.Model.RefreshAsync() ?? throw new InvalidOperationException());
                break;
            case "select":
                await (walkthroughFixtureView?.Model.SelectAsync(request.GetProperty("guide").GetString() ?? "") ??
                    throw new InvalidOperationException());
                break;
            case "graph":
                walkthroughFixtureView?.SetGraphForFixture(request.GetProperty("enabled").GetBoolean());
                break;
            case "original":
                walkthroughFixtureView?.SetOriginalForFixture(request.GetProperty("enabled").GetBoolean());
                break;
            case "route":
                walkthroughFixtureView?.InvokeRouteForFixture(request.GetProperty("guide").GetString() ?? "");
                break;
            case "theme":
                if (walkthroughFixtureWindow?.Content is FrameworkElement themed)
                    themed.RequestedTheme = request.GetProperty("guide").GetString() == "light"
                        ? ElementTheme.Light
                        : ElementTheme.Dark;
                break;
            case "resize":
                int width = request.GetProperty("width").GetInt32();
                if (width is not (480 or 900 or 1160)) throw new InvalidDataException();
                double scale = walkthroughFixtureView?.XamlRoot?.RasterizationScale ?? 1;
                walkthroughFixtureWindow?.AppWindow
                    .Resize(new Windows.Graphics.SizeInt32((int)(width * scale), (int)(800 * scale)));
                break;
            case "close":
                walkthroughFixtureWindow?.Close();
                walkthroughFixtureView?.Dispose();
                walkthroughFixtureWindow = null;
                walkthroughFixtureView = null;
                break;
            default: throw new InvalidDataException("Unknown walkthrough action");
        }
        await Task.Delay(180);
        if (walkthroughFixtureWindow?.Content is FrameworkElement root) root.UpdateLayout();
        var proof = new
        {
            checkedUtc = DateTimeOffset.UtcNow,
            action,
            isolatedTest = true,
            realCredentials = false,
            surface = walkthroughFixtureView?.LayoutForFixture(),
            local = localReadingFixture?.Evidence
        };
        await output.AppendAsync("walkthrough-evidence.jsonl", proof);
    }
}
