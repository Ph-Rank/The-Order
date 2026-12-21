using System.Text.Json;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using TheOrder.Presentation;
using TheOrder.WinUI.Views;

namespace TheOrder.WinUI;

internal sealed class MediaControlFixture(MainWindow shell, FixtureFiles output)
{
    // Extends the existing marked Test controller. Invoke real XAML controls,
    // not view-model commands; no launch, auth, files or external URL invocation.
    internal async Task RunAsync(JsonElement request, FilesViewModel files)
    {
        if (!output.Active)
            throw new InvalidOperationException("Isolated Test window required.");
        var id = request.GetProperty("id").GetString() ?? "";
        var mode = request.GetProperty("value").GetString() ?? "";
        var (target, before) = await UseNativeControlAsync(shell.DialogOwner, id, mode);
        if (id == "GamePV" && mode == "inspect") await shell.DetailsPage.ProbeGameVideoForFixtureAsync();
        await Task.Delay(150);
        await output.WriteAsync("acgn-control-evidence.json", new
        {
            before,
            focused = target is Control focusable ? focusable.FocusState.ToString() : null,
            details = shell.DetailsPage.BangumiEvidence,
            page = shell.ViewModel.Page.ToString(),
            globalLaunch = new
            {
                shell.Settings.LaunchDefaults.Saved,
                shell.Settings.LaunchDefaults.HasChanges,
                shell.Settings.LaunchDefaults.Message
            },
            gameLaunch = files.Draft is { } draft ? new
            {
                draft.LocaleMode,
                draft.MagpieMode,
                draft.MuteMode,
                draft.HelpersSummary
            } : null,
            interaction = mode.StartsWith("select", StringComparison.Ordinal)
                ? "Bounded native ComboBox selection; no desktop input"
                : "Real WinUI automation peer; no desktop input",
            productionProfileAccess = false
        });
        if (shell.ViewModel.Page == WorkspacePage.Details && !shell.DetailsPage.HasExclusiveContentBody)
            throw new InvalidOperationException("Details bodies overlap after native control interaction.");
    }

    private static bool IsMediaControl(string id)
    {
        ReadOnlySpan<string> names =
        [
            "GoBack", "GameRelatedJump", "AniListConfirm", "AniListRetry", "AniListCharacters", "AniListStaff",
            "AniListRelations", "AniListJumpEpisodes", "AniListJumpCharacters", "AniListJumpStaff",
            "AniListJumpRelations", "AniListJumpPV", "AniListJumpWatch", "ContentLanguageOriginals",
            "BangumiEpisodesExpander", "WatchLinks", "AnimePV", "MusicAlbumEditions", "MusicAlbumConfirm",
            "MusicAlbumShowTracks", "BookExpand", "BookRelations", "BookSearchSection", "BookSearch", "BookConfirm",
            "BookBack", "BangumiRelatedAnime", "BangumiRelatedMusic", "BangumiRelatedBook", "BangumiRelatedGame",
            "AniListAddRelated", "AniListSavePending", "AniListUserSelections", "AniListRestoreAutomatic",
            "AniListRetryCover", "MusicAlbumAddRelated", "MusicAlbumSavePending", "MusicAlbumRestoreAutomatic",
            "MusicAlbumRetryCover", "MusicListeningExpand", "MusicListeningLoad", "MusicListeningCancel",
            "MusicListeningDetails", "MusicAlbumSources", "BookReadingExpand", "BookReadingRefresh",
            "BookReadingCancel", "BookReadingSources", "GameVideosExpand", "GameVideosRefresh", "GameVideosCancel",
            "GameVideosWithdraw", "GameVideosReset", "GamePV"
        ];
        if (names.Contains(id)) return true;

        ReadOnlySpan<string> prefixes =
        [
            "BangumiRelatedSubject", "NextMoeRelatedWork", "AniListCandidate-", "AniListRelation-", "MusicEdition-",
            "MusicDisc-", "MusicTrackDetails-", "MusicTrackRecording-", "MusicTrackWork-", "BookOpen-",
            "BookPreview-", "BookSaved-", "BangumiEpisodeDescription-", "WatchPlatform-", "MusicArtist-",
            "AniListUserLink-", "GameVideosConfirm-", "GameVideosReject-", "GameVideoPlay-", "GameVideoDefault-",
            "GameVideoReject-", "BookPlatform-"
        ];
        foreach (var prefix in prefixes)
            if (id.StartsWith(prefix, StringComparison.Ordinal)) return true;
        return false;
    }

    private void ValidateMediaControl(string id, string mode)
    {
        bool launchSettings = id is "GlobalLocaleEnabled" or "GlobalMagpieEnabled" or "GlobalMuteEnabled" or
            "SaveGlobalLaunch" or "CancelGlobalLaunch" or "GlobalLocaleToolSection" or "GlobalMagpieToolSection";
        bool gameSettings = id is "GameLaunchOverrides" or "GameLocaleMode" or "GameMagpieMode" or
            "GameMuteMode" or "ResetGameLaunchOverrides" or "SaveInstallation" or "CancelInstallation";
        if (shell.ViewModel.Page != (launchSettings
            ? WorkspacePage.Settings
            : gameSettings ? WorkspacePage.Installations : WorkspacePage.Details))
            throw new InvalidOperationException("Control does not belong to the active Test page.");
        bool launch = launchSettings || gameSettings;
        if (id.Length > 200 || !launch && !IsMediaControl(id))
            throw new InvalidDataException("Unsupported bounded control.");
        if (mode is not ("inspect" or "focus" or "invoke" or "expand" or
            "collapse" or "toggle" or "select0" or "select1" or "select2"))
            throw new InvalidDataException("Unsupported bounded control.");
        if ((mode == "toggle" || mode.StartsWith("select", StringComparison.Ordinal)) && !launch)
            throw new InvalidDataException("Only launch settings accept Test value changes.");
    }

    private static FrameworkElement FindNativeControl(DependencyObject scope, string id, bool selecting)
    {
        var pending = new Stack<DependencyObject>();
        pending.Push(scope);
        var matches = new List<FrameworkElement>();
        int count = 0;
        while (pending.TryPop(out var node))
        {
            if (++count > 8192) throw new InvalidOperationException("Bounded Test tree exceeded.");
            if (node is FrameworkElement element && (element.Visibility != Visibility.Visible || !element.IsLoaded))
                continue;
            if (node is FrameworkElement found && AutomationProperties.GetAutomationId(found) == id &&
                (found is SelectedFirstComboBox) == selecting)
                matches.Add(found);
            for (int n = VisualTreeHelper.GetChildrenCount(node) - 1; n >= 0; n--)
                pending.Push(VisualTreeHelper.GetChild(node, n));
        }
        return matches.Count == 1
            ? matches[0]
            : throw new InvalidOperationException($"Expected one active control, found {matches.Count}.");
    }

    internal async Task<(FrameworkElement Target, object Before)> UseNativeControlAsync(
        DependencyObject scope, string id, string mode)
    {
        ValidateMediaControl(id, mode);
        bool selecting = mode.StartsWith("select", StringComparison.Ordinal);
        var match = FindNativeControl(scope, id, selecting);
        var choice = match as SelectedFirstComboBox;
        FrameworkElement target = (FrameworkElement?)choice?.Trigger ?? match;
        target.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = .2 });
        await Task.Delay(100);
        target.UpdateLayout();
        var peer = FrameworkElementAutomationPeer.CreatePeerForElement(target) ?? (target is Button button
            ? new ButtonAutomationPeer(button)
            : null)
            ?? throw new InvalidOperationException("Native automation peer unavailable.");
        if (!peer.IsEnabled()) throw new InvalidOperationException("Control disabled.");
        var root = target.XamlRoot.Content;
        bool Hit()
        {
            var point = target.TransformToVisual(root)
                .TransformPoint(new(Math.Min(16, target.ActualWidth / 2), Math.Min(16, target.ActualHeight / 2)));
            return target.ActualWidth > 0 && target.ActualHeight > 0 &&
                VisualTreeHelper.FindElementsInHostCoordinates(point, root).Contains(target);
        }
        // A native scroll/restore may still be settling. Wait for the real hit
        // target, never invoke a covered control or retry an already sent click.
        var hit = Hit();
        for (int n = 0; mode == "invoke" && !hit && n < 25; n++)
        {
            await Task.Delay(80);
            target.UpdateLayout();
            hit = Hit();
        }
        var area = peer.GetBoundingRectangle();
        var before = new
        {
            id,
            mode,
            name = peer.GetName(),
            role = peer.GetAutomationControlType().ToString(),
            keyboardFocusable = peer.IsKeyboardFocusable(),
            offscreen = peer.IsOffscreen(),
            hit,
            area.X,
            area.Y,
            area.Width,
            area.Height,
            contentAcceptsPointer = (target as ButtonBase)?.Content is UIElement child
                ? child.IsHitTestVisible
                : (bool?)null
        };
        if (mode == "focus")
        {
            if (target is not Control control || !control.Focus(FocusState.Keyboard))
                throw new InvalidOperationException("Control cannot receive keyboard focus.");
        }
        else if (mode == "invoke")
        {
            if (id.StartsWith("WatchPlatform-", StringComparison.Ordinal) ||
                id.StartsWith("BookPlatform-", StringComparison.Ordinal))
                throw new InvalidOperationException(
                    "External destinations are inspected, not launched by this fixture.");
            if (!hit || peer.GetPattern(PatternInterface.Invoke) is not IInvokeProvider invoke)
                throw new InvalidOperationException("Active hit target and native Invoke pattern required.");
            invoke.Invoke();
        }
        else if (mode is "expand" or "collapse")
        {
            if (peer.GetPattern(PatternInterface.ExpandCollapse) is not IExpandCollapseProvider expand)
                throw new InvalidOperationException("Native ExpandCollapse pattern required.");
            if (mode == "expand") expand.Expand();
            else expand.Collapse();
        }
        else if (mode == "toggle")
        {
            if (peer.GetPattern(PatternInterface.Toggle) is not IToggleProvider toggle)
                throw new InvalidOperationException("Native Toggle pattern required.");
            toggle.Toggle();
        }
        else if (selecting)
        {
            if (choice is null || choice.Options.Count != 3)
                throw new InvalidOperationException("Three-state native launch choice required.");
            // A bounded control selection, distinguished from physical keyboard input.
            choice.OptionIndex = mode[^1] - '0';
        }
        return (target, before);
    }
}
