using System.Text.Json;
using Microsoft.UI.Windowing;
using TheOrder.Presentation;
using TheOrder.WinUI.Materials;

namespace TheOrder.WinUI;

public sealed partial class MainWindow
{
    internal sealed partial class WindowProbe
    {
        // Stateful probes live only for the duration of this test window.
        private MusicScrollFixture? musicFixture;
        private WalkthroughFixture? walkthroughFixture;
        private AudioFixture? audioFixture;
        private LibraryFixture? libraryFixture;

        internal bool OwnsAudio => audioFixture?.Active == true;

        private async Task PlaygroundFixtureAsync(JsonElement request)
        {
            if (!Program.IsTest || !panel.Enabled
                || !VisualTestActive || !Program.Flag("PLAYGROUND_FIXTURE")
                || !string.Equals(Path.GetPathRoot(Path.GetFullPath(fixtureDirectory)), @"D:\",
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Explicit isolated Playground Test capability on D drive required.");
            if (!await window.startupFinished.Task.WaitAsync(TimeSpan.FromSeconds(30)))
                throw new InvalidOperationException("Test startup incomplete.");
            var view = window.Playground.OpenView();
            await window.Playground.Opening;
            if (window.Playground.Fixture is not { } fixture)
                throw new InvalidOperationException("Offline synthetic provider required.");
            await fixture.RunAsync(request, window, view, Output);
        }

        // Each action comes from a Test-profile request. Unknown commands fail the receipt.
        private Task RunVisualCommandAsync(string? action, JsonElement root) => action switch
        {
            "page" => window.Navigate(ReadOption<WorkspacePage>(root.GetProperty("value"), "Unknown page."),
                root.TryGetProperty("id", out var id) ? id.GetString() : null),
            "theme" => window.ViewModel.ChangeAppearanceAsync(
                ReadOption<NativeTheme>(root.GetProperty("value"), "Unknown theme."), window.ViewModel.Layout),
            "layout" => ChangeFixtureLayoutAsync(root.GetProperty("value").GetString()),
            "materialMode" => window.SetMaterialModeAsync(
                ReadOption<MaterialMode>(root.GetProperty("value"), "Unknown material mode.")),
            "contentLanguage" => ChangeFixtureLanguageAsync(root.GetProperty("value")),
            "replay" => MaterialReplayAsync(root.GetProperty("value")),
            "search" => window.ViewModel.SetQueryAsync(window.ViewModel.Query with { Text = ReadFixtureValue(root) }),
            "saveDraft" => SaveFixtureDraftAsync(),
            "capture" => CaptureWindowAsync(ReadFixtureValue(root)),

            "statistics" => new StatisticsFixture(window, window.statisticsPage, window.Navigation,
                window.AppTitleBar, Output).RunAsync(root),
            "interactions" => InteractionFixtureAsync(root),
            "playground" => PlaygroundFixtureAsync(root),
            "musicScroll" => (musicFixture ??= new(window, window.catalog, Output)).RunAsync(root, window.startupReady),
            "walkthrough" => (walkthroughFixture ??= new(window.Settings, window.guides,
                window.catalog, window.startupFinished.Task, Output)).RunAsync(root),
            "acgnControl" => new MediaControlFixture(window, Output).RunAsync(root, window.files),
            "audioGuardSmoke" => (audioFixture ??= new(window.backgroundAudio, Output)).RunAsync(root),
            "bangumi" => RunBangumiFixtureAsync(root),
            "checkUpdate" => CheckUpdateFixtureAsync(),
            "updateChannel" => ChangeUpdateChannelFixtureAsync(root),
            "automaticUpdate" => window.Settings.Updates.CheckAutomaticallyAsync(),
            "personalFixture" => PersonalFixture.RunAsync(window, root.GetProperty("value").GetString()),
            "artworkRegression" => new ArtworkRegression(window, window.PageContent, Output).RunAsync(),
            "artworkDetails" => new ArtworkRegression(window, window.PageContent, Output).ShowDetailsAsync(ReadFixtureValue(root)),
            { } command when command.StartsWith("p1", StringComparison.Ordinal) =>
                (libraryFixture ??= new(window, window.PageContent, window.files, window.recognition,
                    window.catalog, Output)).RunAsync(root, command),

            "accessibilityProbe" => Output.WriteAsync("accessibility.json", AccessibilityFixture.Evidence(window, window.materialPolicy)),
            "opticalProbe" => Output.WriteAsync("optical-probe.json", OpticalRenderer.Diagnostics()),
            "stageAudit" => Output.WriteAsync("stage-audit.json", window.LibraryView.StageEvidence),
            "heroFrames" => CaptureHeroFramesAsync(root),
            "heroStageAudit" => AuditHeroStageAsync(),
            _ => RunVisualControlAsync(action, root)
        };

        private static string ReadFixtureValue(JsonElement root) => root.GetProperty("value").GetString() ?? "";

        private static T ReadOption<T>(JsonElement element, string message) where T : struct, Enum
        {
            if (!Enum.TryParse<T>(element.GetString(), out var value) || !Enum.IsDefined(value))
                throw new InvalidDataException(message);
            return value;
        }

        private Task ChangeFixtureLayoutAsync(string? layout)
        {
            if (layout is not ("grid" or "list")) throw new InvalidDataException("Unknown layout.");
            return window.ViewModel.ChangeAppearanceAsync(window.ViewModel.Theme, layout);
        }

        private Task ChangeFixtureLanguageAsync(JsonElement language)
            => window.Settings.ContentLanguages.ChangeAsync(new(language.GetProperty("preferred").GetString() ?? "",
                language.GetProperty("fallback").GetString() ?? "original"));

        private async Task SaveFixtureDraftAsync()
        {
            if (!(await window.ViewModel.SaveAsync()).IsCommitted)
                throw new InvalidDataException("Test save did not commit.");
        }

        private async Task CheckUpdateFixtureAsync()
        {
            await window.Navigate(WorkspacePage.Settings);
            await window.Settings.Updates.CheckAsync();
            window.SettingsView.RevealUpdates();
        }

        private async Task ChangeUpdateChannelFixtureAsync(JsonElement root)
        {
            var channel = ReadOption<AppUpdateChannel>(root.GetProperty("value"), "Unknown channel");
            await window.Navigate(WorkspacePage.Settings);
            window.SettingsView.ChooseUpdateChannelTest((int)channel);
            for (var wait = 0; window.Settings.Updates.IsBusy && wait < 100; wait++)
                await Task.Delay(20);
            window.SettingsView.RevealUpdates();
        }

        private async Task RunBangumiFixtureAsync(JsonElement root)
        {
            if (!Program.IsTest || window.ViewModel.Page != WorkspacePage.Details)
                throw new InvalidOperationException("Related works fixture requires isolated Test details.");

            BangumiRelationKind? kind = root.TryGetProperty("kind", out var requestedKind)
                ? ReadOption<BangumiRelationKind>(requestedKind, "Unknown related media kind.")
                : null;
            await window.DetailsPage.BangumiFixtureAsync(ReadFixtureValue(root), kind,
                root.TryGetProperty("subjectId", out var subject) ? subject.GetString() : null);
            await Output.WriteAsync("bangumi-evidence.json", window.DetailsPage.BangumiEvidence);
            if (!window.DetailsPage.HasExclusiveContentBody)
                throw new InvalidOperationException("Details replacement bodies overlap.");
        }

        private async Task CaptureHeroFramesAsync(JsonElement root)
        {
            var artwork = new ArtworkRegression(window, window.PageContent, Output);
            var heroAudit = await artwork.AuditHeroFramesAsync(root.GetProperty("id").GetString());
            await Output.WriteAsync("hero-frames.json", heroAudit);
        }

        private async Task AuditHeroStageAsync()
        {
            var heroStageAudit = await window.DetailsPage.AuditStageAsync();
            await Output.WriteAsync("hero-stage-audit.json", heroStageAudit);
        }

        private Task RunVisualControlAsync(string? action, JsonElement root)
        {
            switch (action)
            {
                case "probe":
                    break;
                case "resize":
                    ResizeVisualFixture(root);
                    break;
                case "hide":
                    window.SetVisualWindowVisible(false);
                    window.AppWindow.Hide();
                    break;
                case "show":
                    window.AppWindow.Show();
                    window.Activate();
                    window.SetVisualWindowVisible(true);
                    break;
                case "solid":
                    window.materialPolicy!.ForceSolid = root.GetProperty("value").GetBoolean();
                    window.ApplyMaterialPolicy();
                    break;
                case "motion":
                    window.materialPolicy!.ReducedMotion = root.GetProperty("value").GetBoolean();
                    window.ApplyMaterialPolicy();
                    break;
                case "glass":
                    var glassValue = ReadFixtureValue(root);
                    if (glassValue is "on" or "off") requestedGlass = glassValue == "on";
                    gallery?.TestCommand(glassValue);
                    break;
                case "accent":
                    SetTestAccent(ReadFixtureValue(root));
                    break;
                case "accentEvent":
                    SimulateSystemAccentEvent(ReadFixtureValue(root));
                    break;
                case "gallery":
                    ShowGallery();
                    break;
                case "galleryNew":
                    gallery?.Dispose();
                    gallery = null;
                    ShowGallery();
                    break;
                case "galleryStep":
                    gallery?.StepPattern(root.GetProperty("value").GetDouble());
                    break;
                case "states":
                    ShowSessionStateFixtures();
                    break;
                case "dialog":
                    ShowPreviewDialog();
                    break;
                case "closeDialog":
                    previewDialog?.Hide();
                    break;
                case "filter":
                    window.LibraryView.ShowVisualFilter();
                    break;
                case "closeFilter":
                    window.LibraryView.HideVisualFilter();
                    break;
                case "focusSearch":
                    window.LibraryView.OpenSearch();
                    break;
                case "scroll":
                    window.LibraryView.ScrollTest(root.GetProperty("value").GetDouble());
                    break;
                case "selection":
                    window.LibraryView.SetSelectionModeTest(root.GetProperty("value").GetBoolean());
                    break;
                case "editName":
                    var name = ReadFixtureValue(root);
                    if (name.Length > 2000 || window.ViewModel.Draft is null)
                        throw new InvalidDataException("Test draft unavailable or name too long.");
                    window.ViewModel.Draft.Name = name;
                    break;
                case "playgroundClean":
                    panel.Visibility = Visibility.Collapsed;
                    break;
                case "treeProbeFault":
                    _ = bitmapTreeProbe.Read(() => throw new System.Runtime.InteropServices.COMException(
                        "Test tree read failure", unchecked((int)0x80004005)));
                    break;
                default:
                    throw new InvalidDataException("Unsupported visual fixture action.");
            }
            return Task.CompletedTask;
        }

        private void ResizeVisualFixture(JsonElement root)
        {
            if (window.AppWindow.Presenter is OverlappedPresenter presenter && presenter.State != OverlappedPresenterState.Restored)
                presenter.Restore();

            var scale = window.Root.XamlRoot.RasterizationScale;
            var area = DisplayArea.GetFromWindowId(window.AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
            int width = Math.Min((int)(Math.Clamp(root.GetProperty("width").GetInt32(), 480, 1600) * scale), area.Width);
            int height = Math.Min((int)(Math.Clamp(root.GetProperty("height").GetInt32(), 480, 1000) * scale), area.Height);
            window.AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(
                area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height));
        }

        private ContentDialog? previewDialog;

        // Root render excludes popup HWNDs and system titlebar. Desktop captures verify those separately.
        private Task CaptureWindowAsync(string label) => FixtureFiles.ValidLabel(label, 80)
            ? Output.CaptureAsync(window.Root, label)
            : throw new InvalidOperationException("Bounded Test capture required");

        private void ShowPreviewDialog()
        {
            if (!VisualTestActive) return;
            previewDialog = new ContentDialog
            {
                XamlRoot = window.Root.XamlRoot,
                RequestedTheme = window.Root.ActualTheme,
                Title = "操作确认 · Test",
                Content = "保持可读正文与系统键盘行为。取消返回原页面。",
                CloseButtonText = "取消",
                PrimaryButtonText = "确认"
            };
            _ = previewDialog.ShowInShellAsync();
        }
    }
}
