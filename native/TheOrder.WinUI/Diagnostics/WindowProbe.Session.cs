using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using TheOrder.Presentation;
using TheOrder.WinUI.Views;
using TheOrder.WinUI.Materials;

namespace TheOrder.WinUI;

public sealed partial class MainWindow
{
    // Only the diagnostic panel creates this object. Nesting keeps private controls
    // accessible to the probes without publishing a second window API.
    internal sealed partial class WindowProbe(MainWindow window, DiagnosticsPanel panel)
    {
        private const int VisualRequestLimit = 16384;

        private bool fixtureBusy;
        private string direction = "B";
        private string fixtureNonce = "";
        internal FixtureFiles? TestOutput { get; private set; }
        private FixtureFiles Output => TestOutput ?? throw new InvalidOperationException("Test output unavailable.");
        private string? fixtureDirectory => TestOutput?.Directory;

        [System.Diagnostics.CodeAnalysis.MemberNotNullWhen(true, nameof(fixtureDirectory))]
        private bool VisualTestActive => Program.IsTest && fixtureDirectory is not null && !window.Stopping && !window.visualStopped;

        private object? firstStartupFrame;
        internal Task? StartupFrameCapture { get; private set; }

        internal void ConfigureVisualFixture(MaterialPolicy policy)
        {
            // Exercise the first no-motion policy application, before any page animation exists.
            policy.ReducedMotion = Program.Flag("REDUCED_MOTION_TEST");
            window.failPageMotionForTest = Program.Flag("PAGE_MOTION_FAILURE_TEST");
            ReadSystemAccentOnce();
            direction = Program.Option("VISUAL_DIRECTION") == "A" ? "A" : "B";
            var directory = Program.Option("VISUAL_CONTROL");
            if (!string.IsNullOrWhiteSpace(directory) && Path.IsPathFullyQualified(directory))
            {
                TestOutput = new(Path.GetFullPath(directory), () => VisualTestActive);
                Directory.CreateDirectory(TestOutput.Directory);
                var previousRequest = Path.Combine(TestOutput.Directory, "request.json");
                try
                {
                    if (File.Exists(previousRequest) && new FileInfo(previousRequest).Length <= VisualRequestLimit)
                    {
                        using var previous = JsonDocument.Parse(File.ReadAllText(previousRequest));
                        fixtureNonce = previous.RootElement.GetProperty("nonce").GetString() ?? "";
                    }
                }
                catch (Exception) { /* An incomplete old Test request has no authority. */ }
                if (window.Root.IsLoaded)
                    StartVisualFixture(window.Root, new RoutedEventArgs());
                else window.Root.Loaded += StartVisualFixture;
            }
            if (panel.Polling)
            {
                var item = TestRailItem("材质", Symbol.Pictures, "visual-gallery");
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(item, "VisualGallery");
                window.Navigation.FooterMenuItems.Add(item);
                var states = TestRailItem("会话", Symbol.Play, "visual-states");
                window.Navigation.FooterMenuItems.Add(states);
            }
        }

        private static RailNavigationItem TestRailItem(string label, Symbol icon, string tag) => new()
        {
            Tag = tag,
            Caption = label,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Graphic = new SymbolIcon(icon) { Width = 23, Height = 23, HorizontalAlignment = HorizontalAlignment.Center }
        };

        private void StartVisualFixture(object sender, RoutedEventArgs e)
        {
            window.Root.Loaded -= StartVisualFixture;
            if (VisualTestActive)
            {
                window.Schedule(TimeSpan.FromMilliseconds(500), OnVisualFixture);
                CompositionTarget.Rendering += RecordFirstStartupFrame;
                File.WriteAllText(Path.Combine(fixtureDirectory, "fixture-ready.json"), JsonSerializer.Serialize(new
                {
                    ready = true,
                    isolatedTest = true
                }));
            }
        }

        private void RecordFirstStartupFrame(object? sender, object e)
        {
            CompositionTarget.Rendering -= RecordFirstStartupFrame;
            var logoBounds = window.StartupLogoStage.TransformToVisual(window.Root).TransformBounds(
                new Windows.Foundation.Rect(0, 0, window.StartupLogoStage.ActualWidth, window.StartupLogoStage.ActualHeight));
            var ringCenter = window.StartupRing.TransformToVisual(window.Root).TransformPoint(
                new Windows.Foundation.Point(window.StartupRing.ActualWidth / 2, window.StartupRing.ActualHeight / 2));
            firstStartupFrame = new
            {
                theme = window.Root.ActualTheme.ToString(),
                loading = window.StartupSurface.Visibility == Visibility.Visible,
                titleBarHasExtraContent = window.TitleBarHasExtraContent,
                backdrop = window.windowBackdrop.UsingMica ? "Mica" : "Solid",
                background = window.OpaqueCanvas.Visibility == Visibility.Visible
                    ? (window.OpaqueCanvas.Background as SolidColorBrush)?.Color.ToString()
                    : null,
                caption = window.AppWindow.TitleBar.PreferredTheme.ToString(),
                logo = (window.StartupLogo.Source as Microsoft.UI.Xaml.Media.Imaging.BitmapImage)?.UriSource?.Segments
                    .LastOrDefault(),
                logoSize = logoBounds.Width,
                logoCenter = new { x = logoBounds.X + logoBounds.Width / 2, y = logoBounds.Y + logoBounds.Height / 2 },
                ringCenter = new { x = ringCenter.X, y = ringCenter.Y }
            };
            var captureOrbit = Program.Flag("STARTUP_CAPTURE");
            if (window.StartupSurface.Visibility == Visibility.Visible && (captureOrbit || CaptureStartupTransition))
                StartupFrameCapture = CaptureStartupFramesAsync(captureOrbit);
        }

        private bool CaptureStartupTransition => VisualTestActive &&
            Program.Flag("STARTUP_FADE_CAPTURE");

        internal async Task CaptureStartupHomeFadeAsync()
        {
            if (!CaptureStartupTransition) return;
            try
            {
                await window.NextStartupFrameAsync();
                await Task.Delay(104);
                if (window.startupHomeFade is not null) await CaptureWindowAsync("startup-home-fade");
            }
            catch (Exception error)
            {
                App.TraceVisualFailure(error);
            }
        }

        private async Task CaptureStartupFramesAsync(bool captureOrbit)
        {
            try
            {
                // This runs only in the isolated visual fixture. The real startup never waits for the sweep.
                await CaptureWindowAsync("startup");
                if (!captureOrbit || !Views.InteractionMotion.Enabled || window.materialPolicy?.HighContrast == true)
                    return;

                var deadline = System.Diagnostics.Stopwatch.StartNew();
                while (window.startupLogoLighting is null && deadline.ElapsedMilliseconds < 1000)
                    await Task.Delay(16);
                if (window.startupLogoLighting is not { } lighting) return;

                var elapsed = lighting.GetCurrentTime();
                var captureClock = System.Diagnostics.Stopwatch.StartNew();
                foreach (var step in new[] { 0, 2, 4, 6, 8, 10, 12 })
                {
                    var target = TimeSpan.FromMilliseconds(step * StartupLightStepMilliseconds + 24);
                    var delay = target - elapsed - captureClock.Elapsed;
                    if (delay > TimeSpan.Zero) await Task.Delay(delay);
                    await CaptureWindowAsync($"startup-orbit-{step}");
                }
            }
            catch (Exception error)
            {
                App.TraceVisualFailure(error);
            }
        }

        internal void StopVisualFixture()
        {
            window.Root.Loaded -= StartVisualFixture;
            if (fixtureDirectory is not null) CompositionTarget.Rendering -= RecordFirstStartupFrame;
            gallery?.Dispose();
            gallery = null;
        }

        private async void OnVisualFixture(object? sender, object e)
        {
            if (fixtureBusy || !VisualTestActive || !window.Sessions.Ready || !window.startupReady) return;
            var request = Path.Combine(fixtureDirectory, "request.json");
            if (!File.Exists(request) || new FileInfo(request).Length > VisualRequestLimit) return;
            fixtureBusy = true;
            try
            {
                using var document = JsonDocument.Parse(await File.ReadAllTextAsync(request));
                var root = document.RootElement;
                var nonce = root.GetProperty("nonce").GetString() ?? "";
                if (nonce == fixtureNonce || nonce.Length is 0 or > 80) return;
                fixtureNonce = nonce;
                var action = root.GetProperty("action").GetString();
                if (action == "exit")
                {
                    if (App.Instance is { } app) await app.RequestExitAsync();
                    return;
                }

                await RunVisualCommandAsync(action, root);
                await Task.Delay(350);
                panel.Refresh();
                await Output.WriteAsync("receipt.json", new
                {
                    nonce,
                    action,
                    success = true,
                    evidence = VisualEvidence(),
                    runtime = panel.Runtime
                });
            }
            catch (Exception exception)
            {
                if (Program.TestFlag("WALKTHROUGH_TEST"))
                    await File.WriteAllTextAsync(Path.Combine(fixtureDirectory, "walkthrough-fixture-error.txt"),
                        exception.ToString());
                if (Program.TestFlag("PLAYGROUND_FIXTURE"))
                    await File.WriteAllTextAsync(Path.Combine(fixtureDirectory, "playground-fixture-error.txt"),
                        exception.ToString());
                await Output.WriteAsync("receipt.json", new
                {
                    nonce = fixtureNonce,
                    success = false,
                    error = exception.GetType().Name
                });
            }
            finally
            {
                fixtureBusy = false;
            }
        }

        private object PageMotionEvidence() => new
        {
            failed = window.pageMotionFailed,
            failure = window.pageMotionFailure,
            animationCount = window.pageAnimationCount,
            opacity = window.Root.XamlRoot is null ? 1f : ElementCompositionPreview.GetElementVisual(window.PageContent).Opacity,
            entrance = InteractionMotion.PageEvidence(window.PageContent)
        };

        private bool SkipCaptureTreeProbe => VisualTestActive &&
            Program.Flag("CAPTURE_SKIP_TREE_PROBE");

        internal string CurrentScreen => visualScreen ?? window.ViewModel.Page.ToString();

        internal object VisualEvidence() => new
        {
            contentLanguage = ContentLanguage.Current,
            direction,
            isolatedTest = VisualTestActive,
            galleryVisible = visualScreen is not null,
            visualScreen = CurrentScreen,
            startup = new
            {
                ready = window.startupReady,
                failed = window.StartupHasFailed,
                libraryLoaded = window.ViewModel.IsLoaded,
                sessionsReady = window.Sessions.Ready,
                loading = window.StartupSurface.Visibility == Visibility.Visible,
                firstFrame = firstStartupFrame,
                logoLightPlayed = window.startupLogoLightPlayed
            },
            pageMotion = PageMotionEvidence(),
            material = window.materialPolicy?.Evidence(),
            gallery = gallery?.ResourceCounts,
            materialMode = window.material.Preference.Mode,
            effectiveMaterialMode = window.EffectiveMaterialMode.ToString(),
            controlledAdvanced = true,
            diagnosticsPolling = panel.Polling,
            backdrop = window.SystemBackdrop?.GetType().Name ?? "Solid",
            gameVideos = window.DetailsPage.GameVideoEvidence,
            catalogPreparation = window.catalog.Presentations.Metrics,
            stages = new
            {
                library = window.LibraryView.StageEvidence,
                details = window.DetailsPage.StageEvidence,
                online = window.OnlineView.StageEvidence
            },
            shell = ShellEvidence(),
            round3 = LayoutEvidence(),
            managed = MaterialManagedEvidence(),
            displayBitmaps = Views.DisplayBitmaps.Evidence(window.catalog.Images),
            bitmapSurfaces = SkipCaptureTreeProbe ? (int?)null : bitmapTreeProbe.Read(() => CountMaterialBitmaps(window.Root)),
            pendingNavigation = window.Navigating,
            pendingDetails = window.ViewModel.IsDetailsLoading,
            staleCovers = SkipCaptureTreeProbe ? (int?)null : staleTreeProbe.Read(() => PerformanceRun.CountStaleCoverSources(window.Root)),
            captureTreeProbeSkipped = SkipCaptureTreeProbe,
            updates = new
            {
                window.Settings.Updates.SelectedChannel,
                window.Settings.Updates.SupportsChannelSwitch,
                window.Settings.Updates.InstallText,
                window.Settings.Updates.IsChannelChange,
                window.Settings.Updates.CurrentVersion,
                latest = window.Settings.Updates.Latest?.Version,
                window.Settings.Updates.Message,
                window.Settings.Updates.Highlights,
                window.Settings.Updates.CanCheck,
                window.Settings.Updates.CanInstall,
                window.Settings.Updates.CanCancel,
                window.Settings.Updates.IsBusy,
                window.Settings.Updates.Progress,
                badgeVisible = window.StatusView.HasNotice("app-update")
            },
            nextMoe = PersonalFixture.Evidence(window),
            settings = window.SettingsView.LayoutEvidence(),
            treeProbe = new
            {
                bitmapFailures = bitmapTreeProbe.Failures,
                bitmapError = bitmapTreeProbe.LastError,
                staleFailures = staleTreeProbe.Failures,
                staleError = staleTreeProbe.LastError
            },
            glassWindowVisible = window.AppWindow.IsVisible,
            glassWindowActive = MaterialWindowActive,
            accent = TestAccentEvidence(),
            widthDip = window.Root.ActualWidth,
            heightDip = window.Root.ActualHeight,
            dpiScale = window.Root.XamlRoot?.RasterizationScale,
            foregroundSource = "existing SessionPresentation and WorkspaceViewModel"
        };

        // Explicit Test-only, bounded command fixture. It calls the same page/query
        // operations as the UI, never launches games or accepts arbitrary code.

        private object LayoutEvidence() => new
        {
            assembly = typeof(MainWindow).Assembly.ManifestModule.ModuleVersionId,
            version = typeof(MainWindow).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            library = window.LibraryView.VisualLayoutEvidence(),
            focus = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(window.Root.XamlRoot)?.GetType().Name,
            textScale = new Windows.UI.ViewManagement.UISettings().TextScaleFactor,
            shell = "continuous canvas; independent toolbar; no enclosing glass",
            fixtureOnly = VisualTestActive
        };
    }
}
