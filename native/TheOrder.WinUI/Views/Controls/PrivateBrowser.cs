using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using TheOrder.Platform.Windows;

namespace TheOrder.WinUI.Views;

// One instance per load. Retire it before removing the control so that delayed
// creation, navigation and renderer callbacks cannot affect a replacement.
internal sealed class PrivateBrowser(Grid host) : IDisposable
{
    private TaskCompletionSource? loading;

    public WebView2 View { get; } = new() { Opacity = 0, IsHitTestVisible = false };
    public CoreWebView2? Core => Closed ? null : View.CoreWebView2;
    public bool Closed { get; private set; }

    public async Task<CoreWebView2?> OpenAsync(string name, Action failed)
    {
        host.Children.Insert(0, View);
        var profile = Program.Profile ?? throw new InvalidOperationException();
        profile.ValidateAccess();
        var folder = name switch
        {
            "GuideGraph" => "native-guide-graph-browser-v1",
            "PublicPV" => "native-pv-browser-v1",
            "PlaygroundPublicSearch" => Path.Combine("playground", "browser"),
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
        var root = Path.Combine(profile.Root, folder);
        NativeProfilePaths.CheckChain(root);
        var environment = await CoreWebView2Environment.CreateWithOptionsAsync(null, root,
            new CoreWebView2EnvironmentOptions());
        if (Closed) return null;
        var options = environment.CreateCoreWebView2ControllerOptions();
        options.IsInPrivateModeEnabled = true;
        options.ProfileName = name;
        await View.EnsureCoreWebView2Async(environment, options);
        if (Closed)
        {
            View.Close();
            return null;
        }
        var core = View.CoreWebView2;
        var settings = core.Settings;
        settings.AreHostObjectsAllowed = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultContextMenusEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.IsStatusBarEnabled = false;
        core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
        core.DownloadStarting += (_, args) => args.Cancel = true;
        core.ProcessFailed += (_, _) =>
        {
            if (!Closed) failed();
        };
        return core;
    }

    // Only the local guide and the fixed player document use messages.
    // Public search suggestions never opt into this bridge.
    public async Task LoadDocumentAsync(string url, Action<JsonElement> receive, TimeSpan timeout)
    {
        var core = Core ?? throw new InvalidOperationException();
        loading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        core.NavigationStarting += (_, args) =>
        {
            if (Closed || (args.Uri != url && args.Uri != "about:blank")) args.Cancel = true;
        };
        core.WebMessageReceived += (_, args) =>
        {
            if (Closed || args.Source != url) return;
            try
            {
                var raw = args.WebMessageAsJson;
                if (raw.Length > 16384) return;
                using var message = JsonDocument.Parse(raw);
                receive(message.RootElement);
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or
                KeyNotFoundException or FormatException or OverflowException)
            {
                // A malformed message is not a readiness signal.
            }
        };
        core.Navigate(url);
        try
        {
            await loading.Task.WaitAsync(timeout);
        }
        catch (TimeoutException) when (loading.Task.IsCompleted)
        {
            // The UI thread accepted a ready message before dispatching the timeout.
        }
    }

    public void FinishLoading() => loading?.TrySetResult();

    public void Reveal(float from)
    {
        if (Closed || View.IsHitTestVisible) return;
        View.Opacity = 1;
        View.IsHitTestVisible = true;
        InteractionMotion.RevealContent(host, from);
        FinishLoading();
    }

    public void Dispose()
    {
        if (Closed) return;
        Closed = true;
        FinishLoading();
        host.Children.Remove(View);
        try
        {
            View.Close();
        }
        catch (Exception error)
        {
            App.TraceVisualFailure(error);
        }
    }
}
