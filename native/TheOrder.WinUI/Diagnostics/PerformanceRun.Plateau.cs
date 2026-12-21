using System.Diagnostics;
using System.Text.Json;
using TheOrder.Platform.Windows;
using TheOrder.Presentation;

namespace TheOrder.WinUI;

internal sealed partial class PerformanceRun
{
    private async Task RunRepresentativePlateauAsync()
    {
        string output = Path.GetFullPath(Program.PerformanceOutput!);
        string stage = "startup";
        int cycle = 0, round = -1;
        try
        {
            if (Program.PerformanceOutput is null || !Minimal || !Program.IsTest
                || Program.Flag("PERFORMANCE_FULL_GC_DIAGNOSTIC")
                || Program.Flag("PERFORMANCE_FIXED_REPLAY"))
                throw new InvalidOperationException("Isolated minimal Test fixture required");
            NativeProfilePaths.Validate(new(NativeProfileKind.Test, output));
            var plan = PerformancePlateauPlan.Load();
            string mode = Program.Option("PERFORMANCE_PLATEAU_MODE") ?? "";
            if (mode is not ("dry" or "formal") || !shell.ViewModel.IsLoaded || shell.ViewModel.Items.Count != 10000 ||
                shell.ViewModel.Query != new LibraryQuery())
                throw new InvalidOperationException("Explicit mode and unfiltered 10k library required");
            string library = Path.Combine(plan.Profile, "library.json");
            string Hash() => Sha256Hex.Bytes(File.ReadAllBytes(library));
            if (Hash() != plan.LibrarySha256)
                throw new InvalidOperationException("Frozen library hash changed");
            Directory.CreateDirectory(output);
            using var stream = new StreamWriter(Path.Combine(output, "plateau-events.jsonl"),
                false)
            { AutoFlush = true };
            void Emit(object value) => stream.WriteLine(JsonSerializer.Serialize(value));
            int warmCycles = mode == "formal" ? 2 : 1, warmPace = mode == "formal" ? 1250 : 1000;
            int measurementSeconds = mode == "formal" ? 7200 : 120;
            var experiment = Stopwatch.StartNew();
            var measurement = new Stopwatch();
            double nextSample = 0, nextSurface = 0;
            int actions = 0;
            var items = shell.LibraryView.PlateauItems;
            var warmed = new HashSet<string>();
            void Sample(string tag, bool boundary = false)
            {
                var gc = GC.GetGCMemoryInfo();
                var m = catalog.Images.Metrics;
                bool surfaceDue = boundary || experiment.Elapsed.TotalSeconds >= nextSurface;
                object? surface = surfaceDue ? shell.LibraryView.PlateauSurfaceState() : null;
                if (surfaceDue) nextSurface = experiment.Elapsed.TotalSeconds + 60;
                bool comparable = shell.ViewModel.Page == WorkspacePage.Library && shell.ViewModel.Layout == "grid" &&
                    shell.ViewModel.Draft is null
                    && !shell.Navigating && !shell.ViewModel.IsDetailsLoading && m.Outstanding == 0 &&
                    m.ActiveDecodes == 0 && m.PendingOperations == 0 && m.PendingWaiters == 0;
                if (boundary && !comparable) throw new InvalidOperationException("Boundary not comparable");
                Emit(new
                {
                    kind = boundary ? "boundary" : "sample",
                    tag,
                    mode,
                    stage,
                    cycle,
                    round,
                    qpcTicks = Stopwatch.GetTimestamp(),
                    qpcFrequency = Stopwatch.Frequency,
                    experimentSeconds = experiment.Elapsed.TotalSeconds,
                    measurementSeconds = measurement.Elapsed.TotalSeconds,
                    gcCommitted = gc.TotalCommittedBytes,
                    managedHeap = GC.GetTotalMemory(false),
                    gcHeapAfterLastCollection = gc.HeapSizeBytes,
                    gcFragmented = gc.FragmentedBytes,
                    gcIndex = gc.Index,
                    gen0 = GC.CollectionCount(0),
                    gen1 = GC.CollectionCount(1),
                    gen2 = GC.CollectionCount(2),
                    images = m,
                    library = shell.LibraryView.PlateauState(),
                    surfaces = surface,
                    pendingNavigation = shell.Navigating,
                    pendingDetails = shell.ViewModel.IsDetailsLoading,
                    page = shell.ViewModel.Page.ToString(),
                    comparable,
                    theme = shell.DialogOwner.ActualTheme.ToString(),
                    dpi = shell.DialogOwner.XamlRoot.RasterizationScale,
                    width = shell.AppWindow.Size.Width,
                    height = shell.AppWindow.Size.Height
                });
                nextSample = experiment.Elapsed.TotalSeconds + 15;
            }
            async Task Step(bool warm)
            {
                bool details = warm || round % 3 == 0;
                await ReplayStepAsync(round, items[round].Id, details);
                if (warm) warmed.Add(items[round].Id);
                actions++;
                Emit(new
                {
                    kind = "action",
                    stage,
                    cycle,
                    round,
                    id = items[round].Id,
                    details,
                    layout = shell.ViewModel.Layout,
                    hideRestore = round % 20 == 0,
                    fraction = (round % 11) / 10d,
                    qpcTicks = Stopwatch.GetTimestamp()
                });
                if (experiment.Elapsed.TotalSeconds >= nextSample) Sample("periodic");
            }
            await ResetReplayAsync();
            Sample("initial", true);
            stage = "warmup";
            for (cycle = 1; cycle <= warmCycles; cycle++)
            {
                await ResetReplayAsync();
                var pace = Stopwatch.StartNew();
                for (round = 0; round < items.Length; round++)
                {
                    await Step(true);
                    var delay = TimeSpan.FromMilliseconds((round + 1) * warmPace) - pace.Elapsed;
                    if (delay > TimeSpan.Zero) await Task.Delay(delay);
                }
                await ResetReplayAsync();
                Sample("warm-cycle-end", true);
            }
            if (warmed.Count != 384)
                throw new InvalidOperationException("Incomplete warm content coverage");
            double warmSeconds = experiment.Elapsed.TotalSeconds;
            stage = "measurement";
            cycle = 1;
            round = 0;
            measurement.Start();
            Emit(new
            {
                kind = "MEASUREMENT_START",
                qpcTicks = Stopwatch.GetTimestamp(),
                qpcFrequency = Stopwatch.Frequency,
                mode,
                warmSeconds,
                warmedEntries = warmed.Count,
                targetSeconds = measurementSeconds
            });
            Sample("measurement-start", true);
            while (measurement.Elapsed.TotalSeconds < measurementSeconds)
            {
                var pace = Stopwatch.StartNew();
                await Step(false);
                var delay = TimeSpan.FromMilliseconds(4000) - pace.Elapsed;
                if (delay > TimeSpan.Zero) await Task.Delay(delay);
                if (++round == items.Length)
                {
                    await ResetReplayAsync();
                    Sample("measurement-cycle-end", true);
                    cycle++;
                    round = 0;
                }
            }
            measurement.Stop();
            Emit(new
            {
                kind = "MEASUREMENT_END",
                qpcTicks = Stopwatch.GetTimestamp(),
                seconds = measurement.Elapsed.TotalSeconds
            });
            stage = "final-idle";
            await ResetReplayAsync();
            await Task.Delay(15000);
            await DrainReplayAsync();
            Sample("final", true);
            if (Hash() != plan.LibrarySha256) throw new InvalidOperationException("Library changed");
            WritePerformance(output, "ui-result.json", new
            {
                status = "REPRESENTATIVE_PLATEAU_COMPLETED",
                mode,
                durationSeconds = experiment.Elapsed.TotalSeconds,
                warmSeconds,
                measurementSeconds = measurement.Elapsed.TotalSeconds,
                warmedEntries = warmed.Count,
                actions,
                images = catalog.Images.Metrics,
                libraryUnchanged = true,
                actualXaml = true,
                forcedGc = false,
                productionAccess = false,
                surfaceScope = "realized managed image sources only; native surface inventory unavailable without perturbation",
                retention = "384 frozen content references; bounded warm ID set; streamed samples; no sample history"
            });
        }
        catch (Exception e)
        {
            WritePerformance(output, "ui-failure.json", new
            {
                e.Message,
                type = e.GetType().Name,
                stage,
                cycle,
                round,
                verdict = "EXPERIMENT INCONCLUSIVE"
            });
        }
        finally
        {
            if (App.Instance is { } app) await app.RequestExitAsync();
        }
    }
}
