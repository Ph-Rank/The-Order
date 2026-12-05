using System.Diagnostics;
using System.Text.Json;
using TheOrder.Application;
using TheOrder.Platform.Windows;
using TheOrder.Presentation;
using TheOrder.WinUI.Views;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace TheOrder.WinUI;

// Explicit diagnostics + Test profile only. Drives the actual controls and navigation, without external clicks.
public sealed partial class MainWindow
{
    private readonly List<double> performanceUiGaps = [];
    private double performanceLastUiTick;
    private async Task RunPerformanceAfterInitializationAsync()
    {
        try { await initialization!; await RunPerformanceFixtureAsync(); }
        catch (Exception) { ViewModel.ReportUnexpected(); }
    }
    private async Task RunPerformanceFixtureAsync()
    {
        if (Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_PERFORMANCE_PLATEAU") == "1")
        { await RunRepresentativePlateauAsync(); return; }
        if (Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_PERFORMANCE_FIXED_REPLAY") == "1")
        { await RunFixedContentReplayAsync(); return; }
        string output = Path.GetFullPath(Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_PERFORMANCE_OUTPUT")!);
        var originalTheme = ViewModel.Theme; var originalLayout = ViewModel.Layout;
        var samples = new List<object>();
        StreamWriter? sampleStream = null;
        int sampleCount = 0;
        var observed = new PerformanceWeakObservation();
        var coverTrace = Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_PERFORMANCE_COVER_OWNERS") == "1" ? new CoverOwnershipTrace(this) : null;
        var interactions = Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_PERFORMANCE_INTERACTIONS") == "1";
        var frames = new List<double>();
        var timings = new List<object>();
        var previousFrame = TimeSpan.Zero;
        string stage = "startup", priorFrameStage = stage; int currentRound = -1;
        var priorFramePause = GC.GetTotalPauseDuration();
        var longFrames = new List<object>();
        void OnFrame(object? sender, object value)
        {
            if (value is not RenderingEventArgs frame || frame.RenderingTime == previousFrame) return;
            var pause = GC.GetTotalPauseDuration();
            if (previousFrame != TimeSpan.Zero && frames.Count < 32768)
            {
                double gap = (frame.RenderingTime - previousFrame).TotalMilliseconds;
                frames.Add(gap);
                if (gap >= 100) longFrames.Add(new { round = currentRound, from = priorFrameStage, to = stage, gap, gcPauseMs = (pause - priorFramePause).TotalMilliseconds });
            }
            previousFrame = frame.RenderingTime;
            priorFrameStage = stage; priorFramePause = pause;
        }
        try
        {
            if (!output.Contains(Path.DirectorySeparatorChar + ".artifacts" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Artifact output required");
            NativeProfilePaths.Validate(new(NativeProfileKind.Test, output)); Directory.CreateDirectory(output);
            if (minimalPerformanceDiagnostics) sampleStream = new(Path.Combine(output, "ui-samples.jsonl"), false) { AutoFlush = true };
            if (!ViewModel.IsLoaded) throw new InvalidOperationException("Library not usable");
            // Controlled attribution precondition, within the already explicit Test fixture.
            var initialLayout = Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_PERFORMANCE_INITIAL_LAYOUT");
            if (initialLayout is "grid" or "list" && initialLayout != ViewModel.Layout)
                await ViewModel.ChangeAppearanceAsync(ViewModel.Theme, initialLayout);
            double viewModelReadyMs = Program.StartupClock.Elapsed.TotalMilliseconds;
            await Task.Delay(100);
            var viewportWait = Stopwatch.StartNew();
            while (libraryPage.RealizedContainerCount == 0 && viewportWait.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(50);
            if (libraryPage.RealizedContainerCount == 0) throw new InvalidOperationException("Active shelf did not realize a viewport");
            var firstViewport = libraryPage.RuntimeViewport();
            double firstUsableMs = Program.StartupClock.Elapsed.TotalMilliseconds;
            var coverWait = Stopwatch.StartNew();
            while (!libraryPage.PerformanceHasVisibleBitmap() && coverWait.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(50);
            double? firstCoverMs = libraryPage.PerformanceHasVisibleBitmap() ? Program.StartupClock.Elapsed.TotalMilliseconds : null;
            WritePerformance(output, "startup.json", new { status = "USABLE", profileOpenMs = Program.ProfileOpenMilliseconds, viewModelReadyMs, firstUsableMs, firstCoverMs, firstViewport, entries = ViewModel.Items.Count, images = images.Metrics, note = "Process-relative managed entry clock; OS cache uncontrolled. First usable requires loaded query and actual realized viewport; first cover requires an Image surface." });
            int rounds = int.TryParse(Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_PERFORMANCE_ROUNDS"), out var value) ? Math.Clamp(value, 0, 1000) : 120;
            double minutes = double.TryParse(Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_PERFORMANCE_MINUTES"), System.Globalization.CultureInfo.InvariantCulture, out var requestedMinutes) ? Math.Clamp(requestedMinutes, 0, 120) : 0;
            int pace = int.TryParse(Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_PERFORMANCE_PACE_MS"), out var requestedPace) ? Math.Clamp(requestedPace, 0, 10000) : 0;
            bool fullGcDiagnostic = Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_PERFORMANCE_FULL_GC_DIAGNOSTIC") == "1";
            if (fullGcDiagnostic) { await Task.Delay(60000); ObservePerformanceObjects(observed, Root); await PerformanceFullGcAsync(output, "warm", observed); }
            using var measured = Process.GetCurrentProcess();
            var idleCpu = measured.TotalProcessorTime;
            var idleClock = Stopwatch.StartNew();
            if (interactions && rounds > 0)
            {
                await Task.Delay(1500);
                idleClock.Stop();
                idleCpu = measured.TotalProcessorTime - idleCpu;
                CompositionTarget.Rendering += OnFrame;
            }
            var activeCpu = measured.TotalProcessorTime;
            var allocated = GC.GetTotalAllocatedBytes();
            var collections = new[] { GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2) };
            var workloadClock = Stopwatch.StartNew();
            for (int i = 0; i < rounds || workloadClock.Elapsed < TimeSpan.FromMinutes(minutes); i++)
            {
                if (minutes == 0 && i == rounds - 1) coverTrace?.Begin();
                currentRound = i; stage = "layout";
                if (i % 12 == 0) await ViewModel.ChangeAppearanceAsync(ViewModel.Theme, ViewModel.Layout == "grid" ? "list" : "grid");
                stage = "scroll";
                var actionClock = Stopwatch.StartNew();
                var viewport = await libraryPage.PerformanceScrollAsync((i % 11) / 10d, i * 47);
                if (interactions) timings.Add(new { action = "scroll-select-settle", ms = actionClock.Elapsed.TotalMilliseconds });
                if (interactions && i % 5 == 0)
                {
                    var originalQuery = ViewModel.Query;
                    var entryCount = ViewModel.Items.Count;
                    foreach (var (action, query) in new[] {
                        ("search", originalQuery with { Text = "合成作品 00" }),
                        ("filter", originalQuery with { Favorites = true }),
                        ("sort", originalQuery with { Sort = "name" }),
                        ("restore", originalQuery) })
                    {
                        stage = action; var pause = GC.GetTotalPauseDuration(); actionClock.Restart();
                        await ViewModel.SetQueryAsync(query);
                        var modelMs = actionClock.Elapsed.TotalMilliseconds;
                        Root.UpdateLayout();
                        timings.Add(new { action, ms = actionClock.Elapsed.TotalMilliseconds, modelMs, queryMs = ViewModel.LastQueryMilliseconds, gcPauseMs = (GC.GetTotalPauseDuration() - pause).TotalMilliseconds, results = ViewModel.Items.Count });
                        if (ViewModel.Items.Count == 0 || ViewModel.Query != query)
                            throw new InvalidOperationException("Unexpected shelf query result");
                    }
                    if (ViewModel.Items.Count != entryCount) throw new InvalidOperationException("Filter restoration changed library count");
                }
                if (i % 3 == 0)
                {
                    stage = "details-navigation";
                    var id = ViewModel.Items[(i * 47) % ViewModel.Items.Count].Id;
                    actionClock.Restart();
                    await Navigate(WorkspacePage.Details, id);
                    if (interactions)
                    {
                        Root.UpdateLayout();
                        if (ViewModel.Draft?.Source.Id != id || ViewModel.Page != WorkspacePage.Details)
                            throw new InvalidOperationException("Details navigation did not reach requested game");
                        timings.Add(new { action = "details", ms = actionClock.Elapsed.TotalMilliseconds });
                    }
                    await Task.Delay(60);
                    if (fullGcDiagnostic) { ObservePerformanceObjects(observed, Root); if (ViewModel.Draft is { } draft) observed.Observe(draft, "PersonalDraft"); }
                    stage = "return"; actionClock.Restart();
                    await Navigate(WorkspacePage.Library);
                    if (interactions)
                    {
                        var modelMs = actionClock.Elapsed.TotalMilliseconds;
                        Root.UpdateLayout();
                        if (ViewModel.Page != WorkspacePage.Library) throw new InvalidOperationException("Return navigation failed");
                        timings.Add(new { action = "return", ms = actionClock.Elapsed.TotalMilliseconds, modelMs });
                    }
                    await Task.Delay(60);
                }
                if (i % 20 == 0) { stage = "window-hide"; AppWindow.Hide(); stage = "checkpoint"; await Sessions.CheckpointAsync(); stage = "window-show"; AppWindow.Show(); }
                stage = "resource-sample";
                using var process = Process.GetCurrentProcess();
                var gc = GC.GetGCMemoryInfo();
                var sample = new { round = i, elapsedMs = Program.StartupClock.Elapsed.TotalMilliseconds, layout = ViewModel.Layout, viewport, images = images.Metrics,
                    workingSet = process.WorkingSet64, privateBytes = process.PrivateMemorySize64, managedHeap = GC.GetTotalMemory(false), handles = process.HandleCount, threads = process.Threads.Count,
                    gcCommitted = gc.TotalCommittedBytes, gcHeapAfterLastCollection = gc.HeapSizeBytes, gcFragmented = gc.FragmentedBytes,
                    lohSizeAfterLastCollection = gc.GenerationInfo.Length > 3 ? gc.GenerationInfo[3].SizeAfterBytes : 0,
                    allocatedBytes = GC.GetTotalAllocatedBytes(false), gen0 = GC.CollectionCount(0), gen1 = GC.CollectionCount(1), gen2 = GC.CollectionCount(2),
                    imageSurfaces = performanceVisualTreeObservation ? (int?)CountCoverPresenters(Root) : null,
                    staleCoverSources = performanceVisualTreeObservation ? (int?)CountStaleCoverSources(Root) : null, outstandingThreadPool = ThreadPool.PendingWorkItemCount };
                if (sample.staleCoverSources > 0) throw new InvalidOperationException("Recycled cover source mismatch");
                if (fullGcDiagnostic) ObservePerformanceObjects(observed, Root);
                sampleCount++;
                if (sampleStream is not null) await sampleStream.WriteLineAsync(JsonSerializer.Serialize(sample)); else samples.Add(sample);
                if (i % 10 == 0) await Task.Run(() => WritePerformance(output, "progress.json", sample));
                if (pace > 0) await Task.Delay(pace);
            }
            if (interactions && rounds > 0)
            {
                CompositionTarget.Rendering -= OnFrame;
                WritePerformance(output, "interactions.json", new { timings, frames, longFrames, idleMs = idleClock.Elapsed.TotalMilliseconds,
                    idleCpuMs = idleCpu.TotalMilliseconds, activeMs = workloadClock.Elapsed.TotalMilliseconds,
                    activeCpuMs = (measured.TotalProcessorTime - activeCpu).TotalMilliseconds,
                    allocatedBytes = GC.GetTotalAllocatedBytes() - allocated,
                    collections = collections.Select((start, generation) => GC.CollectionCount(generation) - start) });
            }
            coverTrace?.Begin();
            coverTrace?.Mark("before-final-navigation");
            await Navigate(WorkspacePage.Library); await Task.Delay(300);
            coverTrace?.Mark("original-300ms");
            int idleSeconds = int.TryParse(Environment.GetEnvironmentVariable("THE_ORDER_NATIVE_PERFORMANCE_IDLE_SECONDS"), out var requestedIdle) ? Math.Clamp(requestedIdle, 0, 600) : 0;
            var result = await Task.Run(() => new { status = "UI_WORKLOAD_COMPLETED", rounds = sampleCount, durationSeconds = workloadClock.Elapsed.TotalSeconds, requestedMinutes = minutes, paceMs = pace,
                samples, sampleFile = sampleStream is not null ? "ui-samples.jsonl" : null,
                diagnostics = minimalPerformanceDiagnostics ? (performanceVisualTreeObservation ? "minimal" : "external") : "full", performanceVisualTreeObservation, fullGcDiagnostic, idleSeconds,
                images = images.Metrics, uiTickGapsMs = performanceUiGaps, actualXaml = true, productionAccess = false, systemTrayMenuAutomated = false });
            if (coverTrace is not null)
            {
                await Task.Delay(2300);
                coverTrace.Mark("settled");
                WritePerformance(output, "cover-ownership.json", coverTrace.Events);
            }
            if (fullGcDiagnostic) await PerformanceFullGcAsync(output, "work", observed);
            for (int seconds = 0; seconds < idleSeconds; seconds += 10)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, idleSeconds - seconds)));
                using var idleProcess = Process.GetCurrentProcess(); var idleGc = GC.GetGCMemoryInfo();
                File.AppendAllText(Path.Combine(output, "idle-samples.jsonl"), JsonSerializer.Serialize(new { idleSeconds = seconds + 10, elapsedMs = Program.StartupClock.Elapsed.TotalMilliseconds,
                    privateBytes = idleProcess.PrivateMemorySize64, managedHeap = GC.GetTotalMemory(false), gcCommitted = idleGc.TotalCommittedBytes, gcHeapAfterLastCollection = idleGc.HeapSizeBytes,
                    gcFragmented = idleGc.FragmentedBytes, handles = idleProcess.HandleCount, images = images.Metrics,
                    imageSurfaces = performanceVisualTreeObservation ? (int?)CountCoverPresenters(Root) : null,
                    staleCoverSources = performanceVisualTreeObservation ? (int?)CountStaleCoverSources(Root) : null }) + Environment.NewLine);
            }
            if (fullGcDiagnostic) await PerformanceFullGcAsync(output, "idle", observed);
            await Task.Run(() => WritePerformance(output, "ui-result.json", result));
        }
        catch (Exception e)
        {
            if (Directory.Exists(output)) await Task.Run(() => WritePerformance(output, "ui-failure.json", new { type = e.GetType().Name, e.Message, e.HResult, e.StackTrace, stage, currentRound, samples }));
        }
        finally
        {
            sampleStream?.Dispose();
            coverTrace?.Stop();
            if (interactions) CompositionTarget.Rendering -= OnFrame;
            // A Test workload may exercise grid/list, but its original preference is retained.
            if (ViewModel.IsLoaded && (ViewModel.Theme != originalTheme || ViewModel.Layout != originalLayout))
                await ViewModel.ChangeAppearanceAsync(originalTheme, originalLayout);
            if (App.Instance is { } app) await app.RequestExitAsync();
        }
    }
    // Explicit Test fixture only: never used by an official workload or application lifecycle.
    private async Task PerformanceFullGcAsync(string output, string stage, PerformanceWeakObservation observed)
    {
        var settle = Stopwatch.StartNew();
        while ((images.Metrics.PendingOperations != 0 || images.Metrics.PendingWaiters != 0) && settle.Elapsed.TotalSeconds < 10) await Task.Delay(50);
        ObservePerformanceObjects(observed, Root);
        GC.Collect(2, GCCollectionMode.Forced, true, true); GC.WaitForPendingFinalizers(); GC.Collect(2, GCCollectionMode.Forced, true, true);
        await Task.Delay(1000);
        using var process = Process.GetCurrentProcess(); var gc = GC.GetGCMemoryInfo();
        WritePerformance(output, "post-gc-" + stage + ".json", new { stage, fullGcDiagnostic = true, elapsedMs = Program.StartupClock.Elapsed.TotalMilliseconds, privateBytes = process.PrivateMemorySize64,
            managedHeap = GC.GetTotalMemory(false), gcCommitted = gc.TotalCommittedBytes, gcHeapAfterLastCollection = gc.HeapSizeBytes, gcFragmented = gc.FragmentedBytes,
            handles = process.HandleCount, images = images.Metrics, observedOwners = observed.Counts(), imageSurfaces = CountCoverPresenters(Root), staleCoverSources = CountStaleCoverSources(Root) });
    }
    private static void ObservePerformanceObjects(PerformanceWeakObservation observed, DependencyObject root)
    {
        if (root is CoverPresenter) observed.Observe(root, "CoverPresenter");
        if (root is Microsoft.UI.Xaml.Controls.Image { Source: { } source }) observed.Observe(source, source.GetType().Name);
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) ObservePerformanceObjects(observed, VisualTreeHelper.GetChild(root, i));
    }
    private static int CountCoverPresenters(DependencyObject root)
    {
        int count = root is CoverPresenter ? 1 : 0;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) count += CountCoverPresenters(VisualTreeHelper.GetChild(root, i));
        return count;
    }
    private static int CountStaleCoverSources(DependencyObject root)
    {
        int count = root is CoverPresenter cover && !cover.PerformanceSourceCurrent ? 1 : 0;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) count += CountStaleCoverSources(VisualTreeHelper.GetChild(root, i));
        return count;
    }
    private static void WritePerformance(string output, string name, object value) => File.WriteAllText(Path.Combine(output, name), JsonSerializer.Serialize(value, new JsonSerializerOptions { WriteIndented = true }));
}
