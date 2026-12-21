using System.Collections.Immutable;

namespace TheOrder.Presentation;

public sealed partial class RecognitionViewModel
{
    private Task automatic = Task.CompletedTask;
    private ImportBatch? imports;

    // Import supplies exact committed IDs. At most two jobs are active; waiting IDs are
    // bounded by the import limit and do not retain remote payloads.
    public Task StartImportedAsync(ImmutableArray<string> ids)
    {
        if (operations.Stopped || ids.IsDefaultOrEmpty || !offline.Capability.Loaded)
            return Task.CompletedTask;
        var previous = automatic;
        bool start = imports?.Active != true;
        if (start) imports = new(operations.Token);
        var work = imports!;
        int deferred = work.Add(ids);
        if (start)
            ViewCommand.Track(ref automatic, () => Track(() => RunAutomaticImportsAsync(work, previous)));
        Refresh();
        if (deferred > 0)
        {
            Message = UiText.Format($"自动识别待处理上限已到，{deferred} 项保留在书架，请在当前批次结束后补全资料。");
            NotifyAll();
        }
        return Task.CompletedTask;
    }

    // Called only after the library transaction committed and released its mutation gate.
    public Func<string, CancellationToken, Task<bool>>? PrepareImportedArtwork { get; set; }

    public Task WaitForAutomaticRecognitionAsync() => automatic;

    public Task StartUnidentifiedAsync(bool retryPending = false) => Track(async () =>
    {
        // A credential may be saved while its earlier no-key import is still settling.
        // Resume after that batch releases IDs instead of silently losing the retry.
        if (retryPending) await automatic;
        await reviews.InitializeAsync(operations.Token);
        var awaitingReview = reviews.Snapshot.Select(r => r.GameId).ToHashSet(StringComparer.Ordinal);
        var ids = offline.CurrentSnapshot?.Entries.Where(e => e.Metadata is null && !e.Installations.IsEmpty
            && (retryPending || !awaitingReview.Contains(e.Id))).Select(e => e.Id).ToImmutableArray() ?? [];
        await StartImportedAsync(ids);
    });

    private async Task RunAutomaticImportsAsync(ImportBatch work, Task previous)
    {
        using var stop = work.Stop;
        var token = stop.Token;
        try
        {
            // Admit new ids immediately, but do not race an earlier commit or its cleanup.
            await previous;
            token.ThrowIfCancellationRequested();
            await reviews.InitializeAsync(token);
            while (work.Active)
            {
                token.ThrowIfCancellationRequested();
                while (manualBatch.Busy) await manualBatch.Pending.WaitAsync(token);
                var jobs = await EnqueueNextAsync(work, token);
                token.ThrowIfCancellationRequested();
                Message = UiText.Format($"正在自动识别 · 已应用 {work.Applied} · 待核对 {work.Review} · 未完成 {work.Failed}。");
                Refresh();
                await queue.WhenIdleAsync(token);
                foreach (var (job, item) in jobs)
                {
                    if (!work.Owns(item)) continue;
                    var outcome = await ApplyImportedAsync(work, job, item, token);
                    work.Finish(item, outcome);
                    Refresh();
                }
            }
            if (imports != work || token.IsCancellationRequested) return;
            Message = UiText.Format($"自动识别完成：已应用 {work.Applied} 项，{work.Review} 项需核对，{work.Failed} 项未完成。") +
                (work.ArtworkDeferred > 0 ? UiText.Format($" {work.ArtworkDeferred} 项图片准备未完成，可稍后刷新重试。") : "");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            work.Close(token.IsCancellationRequested);
            if (imports == work) Refresh();
        }
    }

    private async Task<List<(Guid Job, LinkedListNode<string> Item)>> EnqueueNextAsync(
        ImportBatch work, CancellationToken token)
    {
        var jobs = new List<(Guid Job, LinkedListNode<string> Item)>(RecognitionQueue.WorkerCount);
        for (int n = 0; n < RecognitionQueue.WorkerCount && work.Take() is { } item; n++)
        {
            try
            {
                // Skip already linked entries without displacing an existing review.
                // The queue captures its own generation after reserving the job.
                var input = await offline.CaptureRecognitionAsync(item.Value, token);
                if (!work.Owns(item)) continue;
                if (input.Entry.Metadata is not null || input.Entry.Installations.IsEmpty)
                    work.Finish(item, RecognitionJobState.Completed, unchanged: true);
                else
                    jobs.Add((await queue.EnqueueAsync(item.Value, RecognitionMode.MissingMetadata,
                        UseOnline, IncludePe, token), item));
            }
            catch (Exception e) when (e is InvalidDataException or InvalidOperationException)
            {
                work.Finish(item, RecognitionJobState.Failed);
            }
        }
        return jobs;
    }

    private async Task<RecognitionJobState> ApplyImportedAsync(ImportBatch work, Guid job,
        LinkedListNode<string> item, CancellationToken token)
    {
        if (queue.Find(job) is not { State: RecognitionJobState.NeedsReview, Result: { } result })
            return RecognitionJobState.Failed;
        if (AutomaticRecognitionPolicy.Select(result) is null)
            return RecognitionJobState.NeedsReview;

        // Never borrow an active save task or modify an unsaved personal draft.
        while (busy || !workspace.CanEdit || workspace.IsDirty)
        {
            if (!work.Owns(item)) return RecognitionJobState.Cancelled;
            await Task.Delay(250, token);
        }
        token.ThrowIfCancellationRequested();
        if (!work.Owns(item)) return RecognitionJobState.Cancelled;
        var decision = await CommitDecisionAsync(item.Value, t => reviews.ApplyAutomaticAsync(job, t),
            token, automatic: true);
        if (!decision.IsCommitted) return RecognitionJobState.NeedsReview;

        if (work.Owns(item) && PrepareImportedArtwork is { } prepare &&
            offline.CurrentSnapshot?.Find(item.Value)?.Metadata is { } metadata)
        {
            Message = UiText.Format($"正在准备作品图片 · 已应用 {work.Applied + 1} 项。");
            Refresh();
            try
            {
                if (!await prepare(metadata.Id, token)) work.ArtworkDeferred++;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                work.ArtworkDeferred++;
            }
        }
        return RecognitionJobState.Completed;
    }

    // Each waiting node is also the ticket for this exact import. A removal and
    // re-import can reuse the same game id while the first lookup is still in flight.
    private sealed class ImportBatch(CancellationToken lifetime)
    {
        private readonly Dictionary<string, LinkedListNode<string>> pending = new(StringComparer.Ordinal);
        private readonly LinkedList<string> waiting = new();
        public readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);

        public bool Active => pending.Count != 0;
        public int Applied, Review, Failed, ArtworkDeferred;
        private int skipped, cancelled;

        public RecognitionProgress Progress => new(pending.Count + Applied + skipped + Review + Failed + cancelled,
            waiting.Count, pending.Count - waiting.Count, Review, Applied + skipped, Failed, cancelled, 0);

        public int Add(ImmutableArray<string> ids)
        {
            int deferred = 0;
            foreach (var id in ids.Distinct(StringComparer.Ordinal))
            {
                if (pending.ContainsKey(id)) continue;
                if (pending.Count >= ScanLimits.ImportCapacity)
                {
                    deferred++;
                    continue;
                }
                pending.Add(id, waiting.AddLast(id));
            }
            return deferred;
        }

        public LinkedListNode<string>? Take()
        {
            var node = waiting.First;
            if (node is not null) waiting.RemoveFirst();
            return node;
        }

        public bool Owns(LinkedListNode<string> item) => pending.GetValueOrDefault(item.Value) == item;

        public void Finish(LinkedListNode<string> item, RecognitionJobState outcome, bool unchanged = false)
        {
            if (!Owns(item)) return;
            pending.Remove(item.Value);
            switch (outcome)
            {
                case RecognitionJobState.Completed when unchanged:
                    skipped++;
                    break;
                case RecognitionJobState.Completed:
                    Applied++;
                    break;
                case RecognitionJobState.NeedsReview:
                    Review++;
                    break;
                default:
                    Failed++;
                    break;
            }
        }

        public void Forget(IEnumerable<string> removed)
        {
            foreach (var id in removed)
                if (pending.Remove(id, out var node))
                {
                    node.List?.Remove(node);
                    cancelled++;
                }
        }

        public void Cancel()
        {
            if (!Active) return;
            Close(cancel: true);
            Stop.Cancel();
        }

        public void Close(bool cancel)
        {
            if (cancel)
                cancelled += pending.Count;
            else Failed += pending.Count;
            waiting.Clear();
            pending.Clear();
        }
    }
}
