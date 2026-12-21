using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml.Media;
using TheOrder.Platform.Windows;
using TheOrder.Presentation;
using TheOrder.WinUI.Views;

namespace TheOrder.WinUI;

// Streaming, bounded Test-only mechanism experiment. No periodic GC, owner inventory or per-round tree walk.
internal sealed partial class PerformanceRun
{
    // Both workloads exercise the same UI actions. Plans, cadence and evidence formats stay independent.
    private async Task DrainReplayAsync()
    {
        var wait = Stopwatch.StartNew();
        do
        {
            await Task.Delay(200);
            var metrics = catalog.Images.Metrics;
            if (metrics.Outstanding == 0 && metrics.ActiveDecodes == 0 && metrics.PendingOperations == 0 &&
                metrics.PendingWaiters == 0
                && !shell.Navigating && !shell.ViewModel.IsSearching && !shell.ViewModel.IsDetailsLoading)
                return;
        } while (wait.Elapsed.TotalSeconds < 20);
        throw new InvalidOperationException("Boundary work failed to drain");
    }

    private async Task ResetReplayAsync(GameSummary[]? items = null)
    {
        await shell.Navigate(WorkspacePage.Library);
        if (items is not null) shell.LibraryView.SetFixedReplayContent(items);
        if (shell.ViewModel.Layout != "grid")
            await shell.ViewModel.ChangeAppearanceAsync(shell.ViewModel.Theme, "grid");
        shell.AppWindow.Show();
        await Task.Delay(250);
        await shell.LibraryView.ReplayScrollAsync(0, 0);
        await DrainReplayAsync();
        if (items is not null) await Task.Delay(600);
    }

    private async Task ReplayStepAsync(int round, string id, bool details)
    {
        if (round % 12 == 0)
            await shell.ViewModel.ChangeAppearanceAsync(shell.ViewModel.Theme, shell.ViewModel.Layout == "grid" ? "list" : "grid");
        await shell.LibraryView.ReplayScrollAsync((round % 11) / 10d, round);
        if (details)
        {
            await shell.Navigate(WorkspacePage.Details, id);
            await Task.Delay(100);
            if (shell.ViewModel.Page != WorkspacePage.Details || shell.ViewModel.SelectedId != id || shell.ViewModel.Draft is null)
                throw new InvalidOperationException("Details navigation did not reach planned ID");
            await shell.Navigate(WorkspacePage.Library);
            await Task.Delay(100);
        }
        if (round % 20 == 0)
        {
            shell.AppWindow.Hide();
            await shell.Sessions.CheckpointAsync();
            await Task.Delay(100);
            shell.AppWindow.Show();
        }
    }

    private async Task RunFixedContentReplayAsync()
    {
        string output = Path.GetFullPath(Program.PerformanceOutput!);
        string stage = "startup";
        int cycle = 0, round = -1;
        try
        {
            if (Program.PerformanceOutput is null || !Minimal || !Program.IsTest
                || Program.Flag("PERFORMANCE_FULL_GC_DIAGNOSTIC"))
                throw new InvalidOperationException("Minimal Test fixture without forced GC required");
            NativeProfilePaths.Validate(new(NativeProfileKind.Test, output));
            if (!output.Contains(Path.DirectorySeparatorChar + ".artifacts" + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase)
                || !shell.ViewModel.IsLoaded || shell.ViewModel.Items.Count != 10000 || shell.ViewModel.Query != new LibraryQuery())
                throw new InvalidOperationException(
                    "Artifact output and unfiltered deterministic 10k profile required");
            Directory.CreateDirectory(output);
            using var stream = new StreamWriter(Path.Combine(output, "replay-events.jsonl"),
                false)
            { AutoFlush = true };
            void Emit(object value) => stream.WriteLine(JsonSerializer.Serialize(value));
            var fixedItems = shell.ViewModel.Items.Take(48).ToArray();
            var challenge = shell.ViewModel.Items.Skip(8000).Take(48).ToArray();
            if (fixedItems.Select(x => x.Id).Intersect(challenge.Select(x => x.Id)).Any())
                throw new InvalidOperationException("Content sets overlap");
            WritePerformance(output, "replay-plan.json", new
            {
                fixedSet = fixedItems.Select((x, i) => new { index = i, x.Id, x.Name, x.CoverKey }),
                challengeSet = challenge.Select((x, i) => new { index = 8000 + i, x.Id, x.Name, x.CoverKey }),
                roundsPerCycle = 48,
                targetCycleSeconds = 210,
                warmCycles = 2,
                matureCycles = 4,
                challengeCycles = 1,
                idleSeconds = 180,
                detailsRounds = Enumerable.Range(0, 48).Where(i => i % 3 == 0),
                layoutToggleRounds = new[] { 0, 12, 24, 36 },
                hideRestoreRounds = new[] { 0, 20, 40 },
                scrollFractions = Enumerable.Range(0, 48).Select(i => (i % 11) / 10d),
                boundary = "Library/grid/offset=0/first fixed entry selected/Details closed/images drained",
                nativeSnapshots = "Stage ends only; non-GC dump, bounded external handshake; sampler duration reported separately",
                qpcFrequency = Stopwatch.Frequency,
                actualXaml = true,
                productionAccess = false,
                forcedGc = false
            });

            object Sample(string tag)
            {
                using var process = Process.GetCurrentProcess();
                var gc = GC.GetGCMemoryInfo();
                var state = shell.LibraryView.FixedReplayState();
                var surfaces = FixedReplayImageState(shell.DialogOwner);
                int stale = CountStaleCoverSources(shell.DialogOwner);
                var metrics = catalog.Images.Metrics;
                bool comparable = shell.ViewModel.Page == WorkspacePage.Library && shell.ViewModel.Layout == "grid" &&
                    shell.ViewModel.Draft is null
                    && !shell.Navigating && !shell.ViewModel.IsSearching && !shell.ViewModel.IsDetailsLoading && !shell.ViewModel.IsSaving
                    && metrics.Outstanding == 0 && metrics.ActiveDecodes == 0 && metrics.PendingOperations == 0 &&
                    metrics.PendingWaiters == 0 && stale == 0;
                return new
                {
                    kind = "boundary",
                    tag,
                    stage,
                    cycle,
                    qpcTicks = Stopwatch.GetTimestamp(),
                    qpcFrequency = Stopwatch.Frequency,
                    privateBytes = process.PrivateMemorySize64,
                    workingSet = process.WorkingSet64,
                    handles = process.HandleCount,
                    gcCommitted = gc.TotalCommittedBytes,
                    managedHeap = GC.GetTotalMemory(false),
                    gcHeapAfterLastCollection = gc.HeapSizeBytes,
                    gcFragmented = gc.FragmentedBytes,
                    gcGeneration = gc.Generation,
                    gcIndex = gc.Index,
                    gcGen0 = GC.CollectionCount(0),
                    gcGen1 = GC.CollectionCount(1),
                    gcGen2 = GC.CollectionCount(2),
                    generations = gc.GenerationInfo.ToArray(),
                    totalAllocated = GC.GetTotalAllocatedBytes(false),
                    images = metrics,
                    library = state,
                    surfaces,
                    staleCoverSources = stale,
                    page = shell.ViewModel.Page.ToString(),
                    draftPresent = shell.ViewModel.Draft is not null,
                    pendingNavigation = shell.Navigating,
                    pendingDetails = shell.ViewModel.IsDetailsLoading,
                    pendingSearch = shell.ViewModel.IsSearching,
                    pendingThreadPool = ThreadPool.PendingWorkItemCount,
                    theme = shell.DialogOwner.ActualTheme.ToString(),
                    dpiScale = shell.DialogOwner.XamlRoot.RasterizationScale,
                    windowWidth = shell.AppWindow.Size.Width,
                    windowHeight = shell.AppWindow.Size.Height,
                    comparable = comparable ? "COMPARABLE_PENDING_STATE_SIGNATURE" : "NOT_COMPARABLE"
                };
            }
            async Task BoundaryAsync(string tag, bool snapshot)
            {
                await DrainReplayAsync();
                for (int i = 0; i < 3; i++)
                {
                    Emit(Sample(tag));
                    await Task.Delay(800);
                }
                if (snapshot)
                {
                    WritePerformance(output, "snapshot-request.json", new
                    {
                        tag,
                        qpcTicks = Stopwatch.GetTimestamp(),
                        pid = Environment.ProcessId
                    });
                    var wait = Stopwatch.StartNew();
                    while (!File.Exists(Path.Combine(output, tag + "-snapshot.done.json")))
                    {
                        if (wait.Elapsed.TotalSeconds > 75)
                            throw new TimeoutException("External stage snapshot did not finish");
                        await Task.Delay(200);
                    }
                    using var receipt = JsonDocument
                        .Parse(await File.ReadAllTextAsync(Path.Combine(output, tag + "-snapshot.done.json")));
                    if (!receipt.RootElement.GetProperty("success").GetBoolean())
                        throw new InvalidOperationException("External native snapshot failed");
                    Emit(new
                    {
                        kind = "snapshot-hold",
                        tag,
                        qpcTicks = Stopwatch.GetTimestamp(),
                        seconds = wait.Elapsed.TotalSeconds
                    });
                    Emit(Sample(tag + "-after-snapshot"));
                }
            }

            await ResetReplayAsync(fixedItems);
            Emit(Sample("initial"));
            var experiment = Stopwatch.StartNew();
            for (cycle = 1; cycle <= 7; cycle++)
            {
                stage = cycle <= 2 ? "fixed-warmup" : cycle <= 6 ? "fixed-mature" : "new-content";
                var items = cycle == 7 ? challenge : fixedItems;
                var clock = Stopwatch.StartNew();
                Emit(new { kind = "cycle-start", stage, cycle, qpcTicks = Stopwatch.GetTimestamp() });
                await ResetReplayAsync(items);
                for (round = 0; round < 48; round++)
                {
                    await ReplayStepAsync(round, items[round].Id, round % 3 == 0);
                    Emit(new
                    {
                        kind = "action",
                        stage,
                        cycle,
                        round,
                        id = items[round].Id,
                        layout = shell.ViewModel.Layout,
                        details = round % 3 == 0,
                        hideRestore = round % 20 == 0,
                        scrollFraction = (round % 11) / 10d,
                        qpcTicks = Stopwatch.GetTimestamp()
                    });
                    var remaining = TimeSpan.FromSeconds((round + 1) * 202d / 48) - clock.Elapsed;
                    if (remaining > TimeSpan.Zero) await Task.Delay(remaining);
                }
                // Challenge is measured at the SAME fixed viewport as mature replay; new cache entries remain evidence.
                await ResetReplayAsync(fixedItems);
                var slack = TimeSpan.FromSeconds(207) - clock.Elapsed;
                if (slack > TimeSpan.Zero) await Task.Delay(slack);
                await BoundaryAsync("cycle-" + cycle, cycle is 2 or 6 or 7);
                Emit(new
                {
                    kind = "cycle-end",
                    stage,
                    cycle,
                    seconds = clock.Elapsed.TotalSeconds,
                    qpcTicks = Stopwatch.GetTimestamp()
                });
                WritePerformance(output, "replay-progress.json", new
                {
                    stage,
                    cycle,
                    qpcTicks = Stopwatch.GetTimestamp(),
                    elapsedSeconds = experiment.Elapsed.TotalSeconds
                });
            }
            stage = "return-idle";
            Emit(new { kind = "idle-start", qpcTicks = Stopwatch.GetTimestamp() });
            await Task.Delay(180000);
            await BoundaryAsync("idle-end", true);
            WritePerformance(output, "ui-result.json", new
            {
                status = "FIXED_REPLAY_COMPLETED",
                durationSeconds = experiment.Elapsed.TotalSeconds,
                warmCycles = 2,
                matureCycles = 4,
                challengeCycles = 1,
                rounds = 336,
                idleSeconds = 180,
                images = catalog.Images.Metrics,
                actualXaml = true,
                forcedGc = false,
                productionAccess = false,
                applicationSampleRetention = "JSONL streaming; 96 content references only; boundary tree counts without retained nodes"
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
                verdict = "EXPERIMENT INCONCLUSIVE",
                qpcTicks = Stopwatch.GetTimestamp()
            });
        }
        finally
        {
            if (App.Instance is { } app) await app.RequestExitAsync();
        }
    }

    private static object FixedReplayImageState(DependencyObject root)
    {
        int presenters = 0, imagesWithSource = 0, imagesWithoutSource = 0;
        void Count(DependencyObject node)
        {
            if (node is CoverPresenter) presenters++;
            if (node is Image image)
            {
                if (image.Source is null) imagesWithoutSource++;
                else imagesWithSource++;
            }
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                Count(VisualTreeHelper.GetChild(node, i));
        }
        Count(root);
        return new
        {
            presenters,
            imagesWithSource,
            imagesWithoutSource,
            scope = "active Root tree; native/GPU surfaces require separate saved-dump evidence"
        };
    }
}
