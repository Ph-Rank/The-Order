using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using TheOrder.Application;
using TheOrder.Platform.Windows;
using TheOrder.Presentation;

namespace TheOrder.WinUI;

public sealed partial class MainWindow
{
    private async Task RunRepresentativePlateauAsync()
    {
        string output = Path.GetFullPath(Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_PERFORMANCE_OUTPUT")!);
        string stage = "startup"; int cycle = 0, round = -1;
        try
        {
            if (!performanceFixture || !minimalPerformanceDiagnostics || Program.Profile?.Manifest.ProfileKind != NativeProfileKind.Test
                || Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_PERFORMANCE_FULL_GC_DIAGNOSTIC") == "1"
                || Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_PERFORMANCE_FIXED_REPLAY") == "1")
                throw new InvalidOperationException("Isolated minimal Test fixture required");
            NativeProfilePaths.Validate(new(NativeProfileKind.Test, output));
            var plan = PerformancePlateauPlan.Load();
            string mode = Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_PERFORMANCE_PLATEAU_MODE") ?? "";
            if (mode is not ("dry" or "formal") || !ViewModel.IsLoaded || ViewModel.Items.Count != 10000 || ViewModel.Query != new LibraryQuery())
                throw new InvalidOperationException("Explicit mode and unfiltered 10k library required");
            string library = Path.Combine(plan.Profile, "library.json");
            string Hash() => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(library)));
            if (Hash() != plan.LibrarySha256) throw new InvalidOperationException("Frozen library hash changed");
            Directory.CreateDirectory(output);
            using var stream = new StreamWriter(Path.Combine(output, "plateau-events.jsonl"), false) { AutoFlush = true };
            void Emit(object value) => stream.WriteLine(JsonSerializer.Serialize(value));
            int warmCycles = mode == "formal" ? 2 : 1, warmPace = mode == "formal" ? 1250 : 1000;
            int measurementSeconds = mode == "formal" ? 7200 : 120;
            var experiment = Stopwatch.StartNew(); var measurement = new Stopwatch();
            double nextSample = 0, nextSurface = 0; int actions = 0;
            var items = libraryPage.PlateauItems;
            var warmed = new HashSet<string>();
            async Task Drain()
            {
                var clock = Stopwatch.StartNew();
                do {
                    await Task.Delay(200); var m = images.Metrics;
                    if (m.Outstanding == 0 && m.ActiveDecodes == 0 && m.PendingOperations == 0 && m.PendingWaiters == 0
                        && !navigating && !ViewModel.IsSearching && !ViewModel.IsDetailsLoading) return;
                } while (clock.Elapsed.TotalSeconds < 20);
                throw new InvalidOperationException("Image/navigation work did not drain");
            }
            async Task Reset()
            {
                await Navigate(WorkspacePage.Library);
                if (ViewModel.Layout != "grid") await ViewModel.ChangeAppearanceAsync(ViewModel.Theme, "grid");
                AppWindow.Show(); await Task.Delay(250);
                await libraryPage.PlateauScrollAsync(0, 0); await Drain();
            }
            void Sample(string tag, bool boundary = false)
            {
                var gc = GC.GetGCMemoryInfo(); var m = images.Metrics;
                bool surfaceDue = boundary || experiment.Elapsed.TotalSeconds >= nextSurface;
                object? surface = surfaceDue ? libraryPage.PlateauSurfaceState() : null;
                if (surfaceDue) nextSurface = experiment.Elapsed.TotalSeconds + 60;
                bool comparable = ViewModel.Page == WorkspacePage.Library && ViewModel.Layout == "grid" && ViewModel.Draft is null
                    && !navigating && !ViewModel.IsDetailsLoading && m.Outstanding == 0 && m.ActiveDecodes == 0 && m.PendingOperations == 0 && m.PendingWaiters == 0;
                if (boundary && !comparable) throw new InvalidOperationException("Boundary not comparable");
                Emit(new { kind = boundary ? "boundary" : "sample", tag, mode, stage, cycle, round,
                    qpcTicks = Stopwatch.GetTimestamp(), qpcFrequency = Stopwatch.Frequency,
                    experimentSeconds = experiment.Elapsed.TotalSeconds, measurementSeconds = measurement.Elapsed.TotalSeconds,
                    gcCommitted = gc.TotalCommittedBytes, managedHeap = GC.GetTotalMemory(false), gcHeapAfterLastCollection = gc.HeapSizeBytes,
                    gcFragmented = gc.FragmentedBytes, gcIndex = gc.Index, gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2),
                    images = m, library = libraryPage.PlateauState(), surfaces = surface,
                    pendingNavigation = navigating, pendingDetails = ViewModel.IsDetailsLoading, page = ViewModel.Page.ToString(),
                    comparable, theme = Root.ActualTheme.ToString(), dpi = Root.XamlRoot.RasterizationScale,
                    width = AppWindow.Size.Width, height = AppWindow.Size.Height });
                nextSample = experiment.Elapsed.TotalSeconds + 15;
            }
            async Task Step(bool warm)
            {
                if (round % 12 == 0) await ViewModel.ChangeAppearanceAsync(ViewModel.Theme, ViewModel.Layout == "grid" ? "list" : "grid");
                await libraryPage.PlateauScrollAsync((round % 11) / 10d, round);
                bool details = warm || round % 3 == 0;
                if (details) {
                    await Navigate(WorkspacePage.Details, items[round].Id); await Task.Delay(100);
                    if (ViewModel.Page != WorkspacePage.Details || ViewModel.SelectedId != items[round].Id || ViewModel.Draft is null)
                        throw new InvalidOperationException("Details identity mismatch");
                    await Navigate(WorkspacePage.Library); await Task.Delay(100);
                    if (warm) warmed.Add(items[round].Id);
                }
                if (round % 20 == 0) { AppWindow.Hide(); await Sessions.CheckpointAsync(); await Task.Delay(100); AppWindow.Show(); }
                actions++;
                Emit(new { kind = "action", stage, cycle, round, id = items[round].Id, details, layout = ViewModel.Layout,
                    hideRestore = round % 20 == 0, fraction = (round % 11) / 10d, qpcTicks = Stopwatch.GetTimestamp() });
                if (experiment.Elapsed.TotalSeconds >= nextSample) Sample("periodic");
            }
            await Reset(); Sample("initial", true);
            stage = "warmup";
            for (cycle = 1; cycle <= warmCycles; cycle++) {
                await Reset(); var pace = Stopwatch.StartNew();
                for (round = 0; round < items.Length; round++) {
                    await Step(true);
                    var delay = TimeSpan.FromMilliseconds((round + 1) * warmPace) - pace.Elapsed;
                    if (delay > TimeSpan.Zero) await Task.Delay(delay);
                }
                await Reset(); Sample("warm-cycle-end", true);
            }
            if (warmed.Count != 384) throw new InvalidOperationException("Incomplete warm content coverage");
            double warmSeconds = experiment.Elapsed.TotalSeconds;
            stage = "measurement"; cycle = 1; round = 0;
            measurement.Start();
            Emit(new { kind = "MEASUREMENT_START", qpcTicks = Stopwatch.GetTimestamp(), qpcFrequency = Stopwatch.Frequency,
                mode, warmSeconds, warmedEntries = warmed.Count, targetSeconds = measurementSeconds });
            Sample("measurement-start", true);
            while (measurement.Elapsed.TotalSeconds < measurementSeconds) {
                var pace = Stopwatch.StartNew(); await Step(false);
                var delay = TimeSpan.FromMilliseconds(4000) - pace.Elapsed;
                if (delay > TimeSpan.Zero) await Task.Delay(delay);
                if (++round == items.Length) { await Reset(); Sample("measurement-cycle-end", true); cycle++; round = 0; }
            }
            measurement.Stop();
            Emit(new { kind = "MEASUREMENT_END", qpcTicks = Stopwatch.GetTimestamp(), seconds = measurement.Elapsed.TotalSeconds });
            stage = "final-idle"; await Reset(); await Task.Delay(15000); await Drain(); Sample("final", true);
            if (Hash() != plan.LibrarySha256) throw new InvalidOperationException("Library changed");
            WritePerformance(output, "ui-result.json", new { status = "REPRESENTATIVE_PLATEAU_COMPLETED", mode,
                durationSeconds = experiment.Elapsed.TotalSeconds, warmSeconds, measurementSeconds = measurement.Elapsed.TotalSeconds,
                warmedEntries = warmed.Count, actions, images = images.Metrics, libraryUnchanged = true,
                actualXaml = true, forcedGc = false, productionAccess = false,
                surfaceScope = "realized managed image sources only; native surface inventory unavailable without perturbation",
                retention = "384 frozen content references; bounded warm ID set; streamed samples; no sample history" });
        }
        catch (Exception e) { WritePerformance(output, "ui-failure.json", new { e.Message, type = e.GetType().Name, stage, cycle, round, verdict = "EXPERIMENT INCONCLUSIVE" }); }
        finally { if (App.Instance is { } app) await app.RequestExitAsync(); }
    }
}
