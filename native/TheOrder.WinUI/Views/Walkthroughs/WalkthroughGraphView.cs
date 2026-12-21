using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using TheOrder.Presentation;
using Windows.Storage.Streams;

namespace TheOrder.WinUI.Views;

// A local, private, short-lived renderer. The page receives guide projections,
// never credentials, paths, a host object or general-purpose native commands.
internal sealed class WalkthroughGraphView : Grid, IDisposable
{
    private const string Host = "theorder-guide.invalid", DocumentUrl = "https://theorder-guide.invalid/index.html";
    private static readonly string[] Assets = ["index.html", "graph.js", "graph.css", "dagre.min.js", "shape-routing.js"];
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly Grid browser = new();
    private readonly TextBlock message = new() { Text = "正在准备流程图…", TextWrapping = TextWrapping.Wrap };
    private readonly Button retry = new() { Content = "重试流程图", Visibility = Visibility.Collapsed };
    private readonly Button fallback = new() { Content = "使用路线列表", Visibility = Visibility.Collapsed };
    private readonly StackPanel loading = new()
    {
        Spacing = 12,
        VerticalAlignment = VerticalAlignment.Center,
        HorizontalAlignment = HorizontalAlignment.Center,
        MaxWidth = 400
    };
    private PrivateBrowser? web;
    private WalkthroughDocument? document;
    private WalkthroughFlowGraph? graph;
    private ElementTheme theme;
    private string initialSection = "";
    private int revision, nodes, edges, blockedRequests;
    private bool active, disposed, hideCollections;
    private string state = "idle";
    private string? probe;
    public event Action<int, int>? ReadRequested;
    public event Action? FallbackRequested;

    public WalkthroughGraphView()
    {
        Children.Add(browser);
        loading.Children.Add(message);
        loading.Children.Add(retry);
        loading.Children.Add(fallback);
        Children.Add(loading);
        retry.Click += (_, _) =>
        {
            Stop();
            if (active) _ = StartAsync();
        };
        fallback.Click += (_, _) => FallbackRequested?.Invoke();
        Loaded += (_, _) =>
        {
            if (active && web is null) _ = StartAsync();
        };
        Unloaded += (_, _) =>
        {
            if (!IsLoaded) Stop();
        };
    }

    public void Show(WalkthroughDocument value, ElementTheme actualTheme, string section)
    {
        bool rebuild = !ReferenceEquals(document, value) || graph is null;
        bool changed = rebuild || theme != actualTheme;
        document = value;
        theme = actualTheme;
        initialSection = section;
        active = true;
        if (rebuild) graph = WalkthroughFlowGraph.Build(value);
        if (changed)
        {
            revision++;
            // The document can change after JS is ready but before its first render.
            if (state is "drawing" or "ready") SendGraph();
        }
        if (IsLoaded && web is null) _ = StartAsync();
    }

    public void Hide()
    {
        active = false;
        Stop();
    }

    private async Task StartAsync()
    {
        if (disposed || !active || document is null || web is not null) return;
        revision++;
        state = "loading";
        probe = null;
        nodes = edges = blockedRequests = 0;
        message.Text = "正在准备流程图…";
        loading.Visibility = Visibility.Visible;
        retry.Visibility = fallback.Visibility = Visibility.Collapsed;
        var current = web = new PrivateBrowser(browser);
        try
        {
            var assets = Path.Combine(AppContext.BaseDirectory, "Assets", "GuideGraph");
            foreach (var file in Assets)
                if (!File.Exists(Path.Combine(assets, file))) throw new FileNotFoundException();

            var core = await current.OpenAsync("GuideGraph", Fail);
            if (core is null) return;
            ConfigureGraph(core, current, assets);
            await current.LoadDocumentAsync(DocumentUrl, ReceiveGraphMessage, TimeSpan.FromSeconds(15));
        }
        catch (Exception)
        {
            if (web == current && !disposed) Fail();
        }
    }

    private void ConfigureGraph(CoreWebView2 core, PrivateBrowser current, string assets)
    {
        core.Settings.IsZoomControlEnabled = false;
        core.SetVirtualHostNameToFolderMapping(Host, assets, CoreWebView2HostResourceAccessKind.Deny);
        var environment = core.Environment;
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += (_, args) =>
        {
            if (!current.Closed && IsGraphAsset(args.Request.Uri)) return;
            if (!current.Closed) blockedRequests++;
            args.Response = environment.CreateWebResourceResponse(null, 403, "Blocked", "Content-Type: text/plain");
        };
        core.NewWindowRequested += (_, args) => args.Handled = true;
        core.NavigationCompleted += (_, args) =>
        {
            if (!current.Closed && !args.IsSuccess) Fail();
        };
    }

    private static bool IsGraphAsset(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https" && uri.Host == Host &&
        uri.Port == 443 && uri.Query.Length == 0 && uri.UserInfo.Length == 0 &&
        uri.AbsolutePath.StartsWith('/') && Assets.Contains(uri.AbsolutePath[1..], StringComparer.Ordinal);

    private void ReceiveGraphMessage(JsonElement message)
    {
        if (web is not { } current || disposed || !active) return;
        string? kind = message.GetProperty("kind").GetString();
        if (kind == "ready")
        {
            state = "drawing";
            SendGraph();
            return;
        }
        int requested = message.GetProperty("revision").GetInt32();
        if (requested != revision) return;
        switch (kind)
        {
            case "rendered":
                int n = message.GetProperty("nodes").GetInt32();
                int e = message.GetProperty("edges").GetInt32();
                if (n is < 0 or > WalkthroughFlowGraph.MaximumNodes || e is < 0 or > WalkthroughFlowGraph.MaximumEdges)
                    return;
                nodes = n;
                edges = e;
                state = "ready";
                loading.Visibility = Visibility.Collapsed;
                current.Reveal(.72f);
                break;
            case "display":
                hideCollections = message.GetProperty("hideCollections").GetBoolean();
                break;
            case "inspect" or "read":
                string? id = message.GetProperty("edgeId").GetString();
                if (id is null || id.Length > 16 || graph?.Edges.FirstOrDefault(e => e.Id == id) is not { } edge)
                    return;
                if (kind == "inspect") Inspect(edge);
                else DispatcherQueue.TryEnqueue(() =>
                {
                    if (web == current && requested == revision && active && !disposed)
                        ReadRequested?.Invoke(edge.RouteIndex, edge.Start);
                });
                break;
        }
    }

    private void SendGraph()
    {
        if (web?.Core is not { } core || document is null || graph is null) return;
        core.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            kind = "graph",
            revision,
            guideId = document.Summary.Id,
            initialSection,
            hideCollections,
            theme = theme == ElementTheme.Light ? "light" : "dark",
            graph,
            sections = document.Sections.Select(s => new { s.Key, title = s.Title.Display })
        }, Json));
    }

    private void Inspect(WalkthroughFlowEdge edge)
    {
        if (document is null || web?.Core is not { } core) return;
        var segment = document.Segments[edge.RouteIndex];
        int budget = 48000, taken = 0;
        string Limited(string value)
        {
            var text = MediaFields.Prefix(value, Math.Min(4000, budget));
            budget -= text.Length;
            return text;
        }
        var records = new List<object>();
        foreach (var step in segment.Steps.Skip(edge.Start).Take(Math.Min(edge.Count, 60)))
        {
            if (budget < 1000) break;
            records.Add(new
            {
                index = edge.Start + taken,
                step.Kind,
                display = Limited(step.Text.Display),
                original = Limited(step.Text.Original),
                alternatives = step.Alternatives.Take(24).Select(a => Limited(a.Display)).ToArray(),
                step.Achievement
            });
            taken++;
        }
        core.PostWebMessageAsJson(JsonSerializer.Serialize(new
        {
            kind = "inspection",
            revision,
            edgeId = edge.Id,
            from = Limited(graph!.Nodes.First(n => n.Id == edge.From).Label),
            to = Limited(graph.Nodes.First(n => n.Id == edge.To).Label),
            condition = Limited(segment.Condition.Display),
            steps = records,
            more = taken < edge.Count || budget < 1000
        }, Json));
    }

    private void Fail()
    {
        Stop();
        state = "failed";
        message.Text = "流程图暂时无法加载。可以重试，或使用路线列表继续阅读。";
        loading.Visibility = Visibility.Visible;
        retry.Visibility = fallback.Visibility = Visibility.Visible;
    }

    private void Stop()
    {
        var previous = web;
        web = null;
        previous?.Dispose();
        state = "idle";
        probe = null;
    }

    internal object Evidence => new
    {
        state,
        nodes,
        edges,
        revision,
        blockedRequests,
        hasBrowser = web?.Core is not null,
        inPrivate = web?.Core?.Profile.IsInPrivateModeEnabled,
        width = ActualWidth,
        height = ActualHeight,
        hideCollections,
        probe
    };

    internal async Task ProbeForFixtureAsync(string? action = null, string? id = null)
    {
        if (!Program.IsTest || web?.Core is not { } core)
            throw new InvalidOperationException();
        if (action is not null)
        {
            if (action is "inspect" or "read")
            {
                if (graph?.Edges.Any(e => e.Id == id) != true) throw new InvalidDataException();
            }
            else if (action == "filter")
            {
                if (id != "" && document?.Sections.Any(s => s.Key == id) != true) throw new InvalidDataException();
            }
            else if (action == "collections")
            {
                if (id is not ("0" or "1")) throw new InvalidDataException();
            }
            else if (action == "fit")
            {
                if (id is not ("all" or "width")) throw new InvalidDataException();
            }
            else if (action == "picker")
            {
                if (id is not ("0" or "1")) throw new InvalidDataException();
            }
            else throw new InvalidDataException();
            await core.ExecuteScriptAsync("window.guideGraphTest(" + JsonSerializer.Serialize(new
            {
                kind = action,
                edgeId = id,
                key = id,
                hidden = id == "1",
                all = id == "all"
            }, Json) + ")");
        }
        await Task.Delay(100);
        if (web?.Core != core) return;
        var snapshot = await core.ExecuteScriptAsync("window.guideGraphEvidence()");
        if (web?.Core == core) probe = snapshot;
    }

    internal async Task CaptureForFixtureAsync(string path)
    {
        if (!Program.IsTest || web?.Core is not { } core)
            throw new InvalidOperationException();
        using var stream = new InMemoryRandomAccessStream();
        await core.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream);
        stream.Seek(0);
        using var reader = stream.AsStreamForRead();
        using var file = File.Create(path);
        await reader.CopyToAsync(file);
    }

    public void Dispose()
    {
        if (disposed) return;
        active = false;
        disposed = true;
        Stop();
        document = null;
        graph = null;
    }
}
