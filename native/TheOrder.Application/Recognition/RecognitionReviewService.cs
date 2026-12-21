using System.Threading.Channels;

namespace TheOrder.Application;

// The decision application layer owns writes, including the user-authorized import policy.
// The engine and worker queue never receive write authority.
public sealed partial class RecognitionReviewService : IAsyncDisposable
{
    private readonly OfflineLibraryClient offline;
    private readonly RecognitionQueue queue;
    private readonly IRecognitionReviewStorage storage;
    private readonly IRecognitionReviewCodec codec;
    private readonly IRecognitionEvidenceReader evidence;
    private readonly IRecognitionRanker ranker;
    private readonly IRecognitionCatalog catalog;
    private readonly OnlineAuthContext auth;
    private ImmutableArray<RecognitionReview> reviews = [];
    private readonly object gate = new();
    private readonly SemaphoreSlim persistence = new(1, 1), decision = new(1, 1), initialization = new(1, 1);
    private readonly Channel<bool> dirty = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite
    });
    private readonly CancellationTokenSource lifetime = new();
    private readonly Task pump;
    private bool disposed;
    private volatile ReviewInitializationState initializationState;

    public string? PersistenceError { get; private set; }
    public string? CapacityError { get; private set; }
    public ReviewInitializationState InitializationState => initializationState;
    public bool Loaded => InitializationState is ReviewInitializationState.Ready or ReviewInitializationState.Failed;
    public event Action? Changed;

    public RecognitionReviewService(OfflineLibraryClient offline, RecognitionQueue queue,
        IRecognitionReviewStorage storage,
        IRecognitionReviewCodec codec, IRecognitionEvidenceReader evidence, IRecognitionRanker ranker,
        IRecognitionCatalog catalog,
        OnlineAuthContext auth)
    {
        this.offline = offline;
        this.queue = queue;
        this.storage = storage;
        this.codec = codec;
        this.evidence = evidence;
        this.ranker = ranker;
        this.catalog = catalog;
        this.auth = auth;
        queue.ReviewsChanged += OnQueueChanged;
        pump = Task.Run(PersistLoop);
    }

    public ImmutableArray<RecognitionReview> Snapshot { get { lock (gate) return reviews; } }

    public async Task InitializeAsync(CancellationToken cancellation)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        cancellation = stopping.Token;
        using var initializationLease = await SemaphoreLease.EnterAsync(initialization,
            cancellation).ConfigureAwait(false);
        try
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (Loaded) return;
                PersistenceError = null;
                initializationState = ReviewInitializationState.Initializing;
            }
            var state = ReviewInitializationState.Ready;
            ImmutableArray<RecognitionReview> opening;
            try
            {
                opening = await Task.Run(() => RestoreAsync(cancellation), cancellation).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
                DataIsolationException)
            {
                opening = [];
                state = ReviewInitializationState.Failed;
                PersistenceError = UiText.Get("历史核对队列无法安全读取，原文件已保留；本次建议暂不持久保存。");
            }
            List<Guid> rejected;
            lock (gate)
            {
                cancellation.ThrowIfCancellationRequested();
                // Queue owns the bounded pending state and generations. Read its latest snapshot
                // under the publication gate instead of replaying potentially obsolete events.
                // No live result has entered reviews while initialization was pending.
                Publish(opening);
                rejected = MergeQueueLocked();
                initializationState = state;
            }
            if (rejected.Count > 0) queue.MarkStale(rejected, new ReviewCapacityException().Message);
            if (!disposed) dirty.Writer.TryWrite(true);
            Notify();
        }
        catch
        {
            lock (gate)
                if (initializationState == ReviewInitializationState.Initializing)
                    initializationState = ReviewInitializationState.Uninitialized;
            throw;
        }
    }

    private async Task<ImmutableArray<RecognitionReview>> RestoreAsync(CancellationToken cancellation)
    {
        var stored = await storage.ReadAsync(cancellation).ConfigureAwait(false);
        var history = codec.PrepareAdmission(codec.Read(stored));
        if (history.IsEmpty) return history;
        // Restored results never carry commit authority. Compare them to one
        // published library snapshot instead of queuing a request for every row.
        var library = offline.Required().Snapshot;
        return codec.PrepareAdmission([.. history.Select(review =>
        {
            cancellation.ThrowIfCancellationRequested();
            if (library.Find(review.GameId) is not { } entry)
                return review with { Status = RecognitionReviewStatus.Stale, Message = UiText.Get("原条目已不存在，请核对后忽略。") };
            var previous = review.Result?.SourceFingerprint ?? review.HistoricalFingerprint;
            return previous is not null && previous != RecognitionFingerprint.Identity(entry)
                ? review with { Status = RecognitionReviewStatus.Stale, Message = UiText.Get("本地名称、安装或关联已变化，请重新识别。") }
                : review;
        })]);
    }

    // Publish one ordered snapshot only after admission. Keep unchanged rows by reference,
    // so readers and the wire budget can share the same immutable results.
    private static readonly IComparer<RecognitionReview> NewestFirst = Comparer<RecognitionReview>.Create((a, b) =>
        a.CreatedAt == b.CreatedAt ? a.Id.CompareTo(b.Id) : b.CreatedAt.CompareTo(a.CreatedAt));

    private void Publish(ImmutableArray<RecognitionReview> admitted) => reviews = admitted.Sort(NewestFirst);

    private List<Guid> MergeQueueLocked(Guid? changed = null)
    {
        // An id is a wakeup, not authority. Resolve it under the publication lock
        // so a delayed notification can only observe the latest job. Only startup
        // and bulk cancellations need the whole queue.
        ImmutableArray<RecognitionJob> jobs = changed is not { } id ? queue.Snapshot
            : queue.Find(id) is { } current ? [current] : [];
        var proposed = reviews;
        foreach (var job in jobs)
        {
            var old = proposed.FirstOrDefault(r => r.Id == job.Id);
            switch (job.State)
            {
                case RecognitionJobState.NeedsReview when job.Result is { } result &&
                    (old is null || old.Status == RecognitionReviewStatus.NeedsReview && old.Result != result):
                    var row = new RecognitionReview(job.Id, job.GameId, job.Title, job.CreatedAt,
                        RecognitionReviewStatus.NeedsReview,
                        result.AlgorithmVersion, result, [], Message: result.EnrichmentMessage);
                    proposed = old is null ? proposed.Insert(0, row) : proposed.Replace(old, row);
                    break;
                case RecognitionJobState.Stale when old is not null &&
                    (old.Status != RecognitionReviewStatus.Stale || old.Message != job.Message):
                    proposed = proposed.Replace(old, old with
                    {
                        Status = RecognitionReviewStatus.Stale,
                        Message = job.Message
                    });
                    break;
                case RecognitionJobState.Completed or RecognitionJobState.Cancelled when old is not null:
                    proposed = proposed.Remove(old);
                    break;
            }
        }
        if (proposed == reviews) return [];
        try
        {
            Publish(codec.PrepareAdmission(proposed));
            CapacityError = null;
            return [];
        }
        catch (ReviewCapacityException e)
        {
            CapacityError = e.Message;
            return [.. proposed.Select(r => r.Id).Except(reviews.Select(r => r.Id))];
        }
    }

    private void OnQueueChanged(Guid? changed)
    {
        List<Guid> rejected;
        lock (gate)
        {
            if (!Loaded || disposed) return;
            var before = reviews;
            rejected = MergeQueueLocked(changed);
            if (before != reviews) dirty.Writer.TryWrite(true);
        }
        if (rejected.Count > 0) queue.MarkStale(rejected, new ReviewCapacityException().Message);
        Notify();
    }

    public async Task RefreshValidityAsync(CancellationToken cancellation)
    {
        var active = Snapshot.Where(r => r.Status == RecognitionReviewStatus.NeedsReview)
            .Select(r => r.Result!).ToArray();
        if (active.Length > 0)
        {
            Guid[] stale;
            try
            {
                stale = await offline.Required().StaleResultsAsync(active, cancellation).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                stale = [.. active.Select(r => r.Generation)];
            }
            queue.MarkStale(stale, UiText.Get("条目、请求或凭据已变化，请重新识别。"));
            var credential = auth.Generation;
            queue.InvalidateEnrichment([.. active.Where(r => r.AuthGeneration is { } epoch && epoch != credential)
                .Select(r => r.Generation)]);
        }
        // OnQueueChanged already persists actual changes. Only retry a failed write here.
        if (PersistenceError is not null && InitializationState == ReviewInitializationState.Ready && !disposed)
            dirty.Writer.TryWrite(true);
    }

    public async Task FlushAsync(CancellationToken cancellation = default)
    {
        using var persistenceLease = await SemaphoreLease.EnterAsync(persistence, cancellation).ConfigureAwait(false);
        ImmutableArray<RecognitionReview> snapshot;
        lock (gate)
        {
            if (!Loaded) return;
            snapshot = reviews;
        }
        await SaveSnapshotAsync(snapshot, cancellation).ConfigureAwait(false);
    }

    private async Task SaveSnapshotAsync(ImmutableArray<RecognitionReview> snapshot, CancellationToken cancellation)
    {
        if (InitializationState != ReviewInitializationState.Ready)
            throw new IOException(UiText.Get("历史队列尚未安全读取，拒绝覆盖。"));
        var bytes = await Task.Run(() => codec.Write(snapshot), cancellation).ConfigureAwait(false);
        await storage.WriteAsync(bytes, cancellation).ConfigureAwait(false);
        PersistenceError = null;
    }

    private async Task PersistLoop()
    {
        await foreach (var notification in dirty.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            // Coalesce state/progress bursts. No percentage or persistence success is fabricated.
            await Task.Delay(50).ConfigureAwait(false);
            while (dirty.Reader.TryRead(out _)) { }
            try
            {
                await FlushAsync().ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
                DataIsolationException)
            {
                if (InitializationState == ReviewInitializationState.Ready)
                    PersistenceError = UiText.Get("核对建议未能保存，已有文件保留；请检查隔离目录后重试。");
                Notify();
            }
        }
    }

    private void Notify()
    {
        foreach (var handler in Changed?.GetInvocationList() ?? [])
            try
            {
                ((Action)handler)();
            }
            catch (Exception) { /* A failed view observer must not corrupt persisted review state. */ }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        await initialization.WaitAsync().ConfigureAwait(false);
        initialization.Release();
        await decision.WaitAsync().ConfigureAwait(false);
        decision.Release();
        queue.ReviewsChanged -= OnQueueChanged;
        dirty.Writer.TryComplete();
        await pump.ConfigureAwait(false);
        lifetime.Dispose();
    }
}
