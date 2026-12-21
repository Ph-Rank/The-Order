using System.Text;
using System.Text.Json;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.Web.WebView2.Core;
using Windows.Storage.Streams;

using static TheOrder.WinUI.Views.MediaDetailControls;

namespace TheOrder.WinUI.Views;

// Public PV only. No OAuth, game/profile bridge, remote HTML or video downloads.
// A single private WebView exists only while the user expands PV; collapse releases it.
internal sealed class AnimeAvailabilityView : StackPanel, IDisposable
{
    private readonly TextBlock playerStatus = Text(13);
    private readonly SmoothExpander pv = MediaDetailControls.Expand("预告片 · PV");
    private readonly StackPanel pvBody = new() { Spacing = 10 };
    private readonly Grid host = new()
    {
        MaxWidth = 960,
        HorizontalAlignment = HorizontalAlignment.Center,
        Visibility = Visibility.Collapsed
    };
    private readonly Button retry = new()
    {
        Content = "重新加载 PV",
        Visibility = Visibility.Collapsed
    };
    private readonly ExternalLinkButton original = new();
    private CompositionRoundedRectangleGeometry? playerGeometry;
    private CompositionGeometricClip? playerClip;
    private PointerEventHandler? wheelHandler;
    private PointerEventHandler? interceptWheel;
    private int nativeWheels;
    private int? mediaId;
    private AniListTrailer? trailer;
    private PrivateBrowser? web;
    private bool disposed;
    private string state = "idle";
    private int? error;
    private IRandomAccessStream? document;
    private string? playerProbe;

    public AnimeAvailabilityView(string automationPrefix = "Anime")
    {
        Spacing = 12;
        Children.Add(pv);
        AutomationProperties.SetAutomationId(this, automationPrefix + "Availability");
        AutomationProperties.SetAutomationId(retry, automationPrefix + "RetryPV");
        AutomationProperties.SetAutomationId(original, automationPrefix + "PVOriginal");
        AutomationProperties.SetAutomationId(pv, automationPrefix + "PV");
        if (automationPrefix != "Anime") pv.Header = "播放影像 · YouTube";
        ActionHeading(pv, "\uE768");
        var actions = new TagFlowPanel
        {
            HorizontalSpacing = 10,
            VerticalSpacing = 8,
            CenterInlineItems = false,
            Children = { original, retry }
        };
        SetPlayerMessage("");
        AutomationProperties.SetLiveSetting(playerStatus, AutomationLiveSetting.Polite);
        pvBody.Children.Add(actions);
        pvBody.Children.Add(playerStatus);
        pvBody.Children.Add(host);
        pv.Content = pvBody;
        retry.Click += async (_, _) =>
        {
            Stop();
            await StartAsync();
        };
        original.Click += async (_, _) =>
        {
            if (trailer is { } value) await OpenLinkAsync(value.Url);
        };
        pv.Expanding += async (_, _) =>
        {
            if (!disposed && web is null) await StartAsync();
        };
        pv.Collapsed += (_, _) => Stop();
        host.SizeChanged += (_, _) => FitPlayer();
        pvBody.SizeChanged += (_, _) =>
        {
            if (pvBody.ActualWidth > 0) host.Width = Math.Min(960, pvBody.ActualWidth);
            FitPlayer();
        };
        Unloaded += (_, _) =>
        {
            if (!IsLoaded) Stop();
        };
    }

    public void Show(int? id, bool isAnime, AniListTrailer? value, bool canLoad = true)
    {
        if (disposed) return;
        if (mediaId != id || trailer != value || !isAnime)
        {
            Stop();
            pv.IsExpanded = false;
        }
        mediaId = id;
        trailer = value;
        Visibility = isAnime && value is not null ? Visibility.Visible : Visibility.Collapsed;
        pv.IsEnabled = canLoad;
        original.Content = value?.Site == "dailymotion" ? "Dailymotion" : "YouTube";
        AutomationProperties.SetName(original, "在原平台打开预告片");
        ToolTipService.SetToolTip(original, value?.Url);
        if (value is { CanEmbed: false }) SetPlayerMessage("此视频仅支持在原平台播放。");
        if (canLoad && pv.IsExpanded && value?.CanEmbed == true && web is null && state != "failed")
            _ = StartAsync();
    }

    private async Task OpenLinkAsync(string url)
    {
        try
        {
            if (!AniListPlayback.SafeExternalUrl(url) || !await Windows.System.Launcher.LaunchUriAsync(new Uri(url)))
                throw new InvalidOperationException();
        }
        catch
        {
            if (!disposed) SetPlayerMessage("暂时无法打开原平台，请稍后重试。");
        }
    }

    private void FitPlayer()
    {
        if (host.ActualWidth <= 0 || web is null) return;
        host.Height = Math.Max(200, host.ActualWidth * 9 / 16);
        var visual = ElementCompositionPreview.GetElementVisual(host);
        playerGeometry ??= visual.Compositor.CreateRoundedRectangleGeometry();
        playerClip ??= visual.Compositor.CreateGeometricClip(playerGeometry);
        playerGeometry.Size = new((float)host.ActualWidth, (float)host.Height);
        playerGeometry.CornerRadius = new(10);
        visual.Clip = playerClip;
    }

    internal async Task StartAsync()
    {
        if (disposed || web is not null || trailer is not { CanEmbed: true } value ||
            !AniListPlayback.ValidTrailer(value))
            return;
        state = "loading";
        error = null;
        retry.Visibility = Visibility.Collapsed;
        SetPlayerMessage("正在载入播放器…");
        host.Visibility = Visibility.Visible;
        var current = web = new PrivateBrowser(host);
        var view = current.View;
        view.DefaultBackgroundColor = Microsoft.UI.Colors.Transparent;
        view.MinWidth = view.MinHeight = 200;
        RouteWheel(view);
        pv.IsExpanded = true;
        FitPlayer();
        try
        {
            var core = await current.OpenAsync("PublicPV", () => Fail("播放器暂时不可用，请重新加载或在原站观看。"));
            if (core is null) return;
            ConfigurePlayer(core, current, value);
            await current.LoadDocumentAsync(AniListPlayback.DocumentUrl, ReceivePlayerMessage, TimeSpan.FromSeconds(20));
        }
        catch (TimeoutException) when (state == "loading")
        {
            if (web == current) Fail("播放器加载超时，请重试或在原站观看。");
        }
        catch (Exception)
        {
            if (web == current && !disposed)
                Fail("无法加载播放器。请确认已安装 Microsoft Edge WebView2，并检查网络；仍可在原站观看。");
        }
    }

    private void ConfigurePlayer(CoreWebView2 core, PrivateBrowser current, AniListTrailer value)
    {
        var bytes = Encoding.UTF8.GetBytes(AniListPlayback.PlayerDocument(value));
        document = new MemoryStream(bytes, writable: false).AsRandomAccessStream();
        var environment = core.Environment;
        core.AddWebResourceRequestedFilter(AniListPlayback.DocumentUrl, CoreWebView2WebResourceContext.Document);
        core.WebResourceRequested += (_, args) =>
        {
            if (!current.Closed && args.Request.Uri == AniListPlayback.DocumentUrl && document is not null)
                args.Response = environment.CreateWebResourceResponse(document, 200, "OK",
                    "Content-Type: text/html; charset=utf-8\r\nReferrer-Policy: strict-origin-when-cross-origin\r\nCache-Control: no-store");
        };
        core.NewWindowRequested += async (_, args) =>
        {
            args.Handled = true;
            if (args.IsUserInitiated && !current.Closed && AniListPlayback.SafeExternalUrl(args.Uri))
                await OpenLinkAsync(args.Uri);
        };
    }

    private void ReceivePlayerMessage(JsonElement message)
    {
        if (web is not { } current) return;
        var kind = message.GetProperty("kind").GetString();
        var value = message.GetProperty("value").GetInt32();
        switch (kind)
        {
            case "ready":
                state = "ready";
                break;
            case "state":
                state = value switch
                {
                    1 => "playing",
                    2 => "paused",
                    0 => "ended",
                    3 => "buffering",
                    _ => "ready"
                };
                break;
            case "error":
                error = value;
                state = "failed";
                SetPlayerMessage(AniListPlayback.PlayerError(value));
                retry.Visibility = Visibility.Visible;
                current.FinishLoading();
                return;
            default:
                return;
        }
        SetPlayerMessage("");
        current.Reveal(.66f);
    }

    private void RouteWheel(WebView2 current)
    {
        // Register before attachment/EnsureCoreWebView2Async: WebView2 installs
        // its normal wheel handlers when creating the core browser. Handling here
        // prevents Chromium from consuming vertical wheel input first.
        interceptWheel = (_, args) =>
        {
            if (web?.View != current || disposed || !pv.IsExpanded) return;
            var properties = args.GetCurrentPoint(current).Properties;
            if (!properties.IsHorizontalMouseWheel && properties.MouseWheelDelta != 0)
                args.Handled = true;
        };
        current.AddHandler(UIElement.PointerWheelChangedEvent, interceptWheel, true);
        // Resume at the parent only after WebView2's own input handlers were skipped.
        // Clearing Handled on WebView2 itself is too late: Chromium has consumed
        // the input and interferes with WinUI's native inertia and wheel distance.
        wheelHandler = (_, args) =>
        {
            if (web?.View != current || disposed || !pv.IsExpanded) return;
            var point = args.GetCurrentPoint(current);
            if (point.Properties.IsHorizontalMouseWheel) return;
            if (point.Properties.MouseWheelDelta == 0) return;
            nativeWheels++;
            args.Handled = false;
        };
        host.AddHandler(UIElement.PointerWheelChangedEvent, wheelHandler, true);
    }

    private void SetPlayerMessage(string message)
    {
        playerStatus.Text = message;
        playerStatus.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Fail(string message)
    {
        Stop();
        state = "failed";
        SetPlayerMessage(message);
        retry.Visibility = Visibility.Visible;
    }

    internal void Stop()
    {
        var previous = web;
        web = null;
        if (previous is not null && interceptWheel is not null)
            previous.View.RemoveHandler(UIElement.PointerWheelChangedEvent, interceptWheel);
        if (wheelHandler is not null)
            host.RemoveHandler(UIElement.PointerWheelChangedEvent, wheelHandler);
        interceptWheel = null;
        wheelHandler = null;
        previous?.Dispose();
        document?.Dispose();
        document = null;
        if (playerClip is not null)
        {
            ElementCompositionPreview.GetElementVisual(host).Clip = null;
            playerClip.Dispose();
            playerClip = null;
            playerGeometry?.Dispose();
            playerGeometry = null;
        }
        host.Visibility = Visibility.Collapsed;
        retry.Visibility = Visibility.Collapsed;
        state = "idle";
        error = null;
        playerProbe = null;
        SetPlayerMessage("");
    }

    internal object Evidence => new
    {
        state,
        error,
        hasPlayer = web?.Core is not null,
        inPrivate = web?.Core?.Profile.IsInPrivateModeEnabled,
        mediaId,
        trailer,
        playerWidth = host.ActualWidth,
        playerHeight = host.ActualHeight,
        playerProbe,
        message = playerStatus.Text,
        expanded = pv.IsExpanded,
        initialLoadButton = false,
        playerCentered = host.HorizontalAlignment == HorizontalAlignment.Center,
        playerRounded = playerClip is not null,
        nativeWheels
    };

    public void Expand() => pv.ExpandForNavigation();
    internal void ExpandForFixture() => Expand();
    internal void CollapseForFixture() => pv.IsExpanded = false;

    // Fixed action, available only through the existing Test-scoped fixture.
    internal async Task PlayForFixtureAsync()
    {
        if (web?.Core is { } core && state is "ready" or "paused")
            await core.ExecuteScriptAsync(
                "if(typeof player!=='undefined'&&player&&player.playVideo){player.mute();player.playVideo();}");
    }

    internal async Task ProbeForFixtureAsync()
    {
        if (web is { Core: { } core } current)
        {
            var value = await core.ExecuteScriptAsync(
                "({page:location.href,ready:document.readyState,api:typeof YT," +
                "apiPlayer:typeof YT==='undefined'?null:typeof YT.Player," +
                "callback:typeof window.onYouTubeIframeAPIReady," +
                "iframe:document.querySelector('iframe')?.src??null," +
                "player:typeof player!=='undefined'&&player&&player.getPlayerState" +
                "?({state:player.getPlayerState(),seconds:player.getCurrentTime()," +
                "duration:player.getDuration()}):null})");
            if (web == current) playerProbe = value;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        Stop();
        disposed = true;
        trailer = null;
    }
}
