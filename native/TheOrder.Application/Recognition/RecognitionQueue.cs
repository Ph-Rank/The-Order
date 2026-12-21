using System.Threading.Channels;

namespace TheOrder.Application;

public sealed record RecognitionJob(Guid Id, string GameId, string Title, RecognitionMode Mode,
    RecognitionJobState State,
    DateTimeOffset CreatedAt, RecognitionResult? Result = null, string? Message = null);

public sealed record RecognitionProgress(int Total, int Queued, int Processing, int NeedsReview,
    int Completed, int Failed, int Cancelled, int Stale)
{
    public int Processed => NeedsReview + Completed + Failed + Cancelled + Stale;
}

// Own generation, cancellation and bounded scheduling. It can read library identity, never write it.
public sealed class RecognitionQueue : IAsyncDisposable
{
    public const int MaximumJobs = 1000;
    public const int WorkerCount = 2;

    // One reservation from capture through decision. Only workers still in flight or an actionable
    // review own a cancellation source. Both indexes reference the same reservation under gate.
    private sealed class Work(RecognitionJob job, CancellationTokenSource cancellation)
    {
        public RecognitionJob Job = job;

        public CancellationTokenSource Cancellation { get; } = cancellation;
        public bool Settled;
        // A cancellation callback can outlive the worker (or vice versa).
        public bool Signalling;

        public void DisposeIfFinished()
        {
            if (Settled && !Signalling && Job.State != RecognitionJobState.NeedsReview)
                Cancellation.Dispose();
        }
    }

    private readonly IRecognitionLibrarySource library;
    private readonly IRecognitionEngine engine;
    private readonly OnlineAuthContext? auth;
    private readonly object gate = new();
    private readonly Dictionary<Guid, Work> jobs = [];
    private readonly Dictionary<string, Work> current = new(StringComparer.Ordinal);
    private readonly Channel<(Work Job, RecognitionEntrySnapshot Input, bool Online, bool IncludePe)> channel =
        Channel.CreateBounded<(Work, RecognitionEntrySnapshot, bool, bool)>(MaximumJobs);
    private readonly CancellationTokenSource shutdown = new();
    private readonly Task[] workers;
    private bool closed;
    private TaskCompletionSource idle = Completed();
    private int pending;

    public bool ObserverFailed { get; private set; }
    public event Action? Changed;
    internal event Action<Guid?>? ReviewsChanged;

    public RecognitionQueue(IRecognitionLibrarySource library, IRecognitionEngine engine,
        OnlineAuthContext? auth = null)
    {
        this.library = library;
        this.engine = engine;
        this.auth = auth;
        workers = Enumerable.Range(0, WorkerCount).Select(_ => Task.Run(Worker)).ToArray();
    }

    private static TaskCompletionSource Completed()
    {
        var source = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.SetResult();
        return source;
    }

    public RecognitionJob? Find(Guid id)
    {
        lock (gate) return jobs.GetValueOrDefault(id)?.Job;
    }

    public ImmutableArray<RecognitionJob> Snapshot
    {
        get
        {
            lock (gate)
                return [.. jobs.Values.Select(w => w.Job).OrderBy(j => j.CreatedAt).ThenBy(j => j.Id)];
        }
    }

    public RecognitionProgress Progress
    {
        get
        {
            lock (gate)
            {
                int queued = 0, processing = 0, review = 0, completed = 0, failed = 0, cancelled = 0, stale = 0;
                foreach (var work in jobs.Values)
                    switch (work.Job.State)
                    {
                        case RecognitionJobState.Queued:
                            queued++;
                            break;
                        case RecognitionJobState.NeedsReview:
                            review++;
                            break;
                        case RecognitionJobState.Completed:
                            completed++;
                            break;
                        case RecognitionJobState.Failed:
                            failed++;
                            break;
                        case RecognitionJobState.Cancelled:
                            cancelled++;
                            break;
                        case RecognitionJobState.Stale:
                            stale++;
                            break;
                        default:
                            processing++;
                            break;
                    }
                return new(jobs.Count, queued, processing, review, completed, failed, cancelled, stale);
            }
        }
    }

    public Task WhenIdleAsync(CancellationToken cancellation = default)
    {
        lock (gate) return idle.Task.WaitAsync(cancellation);
    }

    public async Task<Guid> EnqueueAsync(string gameId, RecognitionMode mode, bool online,
        bool includePe = false, CancellationToken cancellation = default)
    {
        var id = Guid.NewGuid();
        Work work;
        Work? replaced;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closed, this);
            if (pending >= MaximumJobs)
                throw new InvalidOperationException(UiText.Get("识别队列已满，请等待当前批次完成。"));
            // Retain bounded completed history, never evict active work or silently discard valid reviews.
            if (jobs.Count >= MaximumJobs)
            {
                var retired = jobs.Values.FirstOrDefault(w => w.Settled &&
                    w.Job.State != RecognitionJobState.NeedsReview);
                if (retired is null) throw new InvalidOperationException(UiText.Get("待核对队列已满，请先处理已有结果。"));
                jobs.Remove(retired.Job.Id);
            }
            if (current.TryGetValue(gameId, out replaced))
                EndLocked(replaced, RecognitionJobState.Stale, UiText.Get("已重新识别，旧结果失效。"));
            // Reserve before any await, so an older capture cannot win.
            work = new(new(id, gameId, gameId, mode, RecognitionJobState.Queued, DateTimeOffset.UtcNow),
                CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, cancellation));
            current[gameId] = jobs[id] = work;
            if (pending++ == 0) idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        if (replaced is not null)
        {
            Signal(replaced);
            Notify(replaced.Job.Id);
        }
        else Notify();
        try
        {
            var token = work.Cancellation.Token;
            var input = (await library.CaptureRecognitionAsync(gameId,
                token).ConfigureAwait(false)) with
            { Mode = mode };
            if (input.Entry.Installations.IsEmpty)
                throw new InvalidDataException(UiText.Get("愿望条目没有本地安装，不参与本地识别。"));
            lock (gate)
            {
                RequireOwnerLocked(work);
                if (input.Entry.Id != gameId) throw new StaleLibraryRequestException();
                work.Job = work.Job with { Title = input.Entry.Name };
            }
            await channel.Writer.WriteAsync((work, input, online, includePe), token).ConfigureAwait(false);
            return id;
        }
        catch (Exception e)
        {
            Finish(work, e);
            if (e is OperationCanceledException) return id;
            throw;
        }
    }

    private static string SafeMessage(Exception e) => e switch
    {
        InvalidDataException or InvalidOperationException => e.Message,
        OperationCanceledException => UiText.Get("识别已取消。"),
        _ => UiText.Get("识别未完成，请重试。")
    };

    // Detach all affected jobs before invoking a single reader. A reader can
    // enqueue a successor synchronously, including for this very same game.
    private bool EndLocked(Work work, RecognitionJobState state, string message)
    {
        work.Job = work.Job with { State = state, Result = null, Message = message };
        if (current.GetValueOrDefault(work.Job.GameId) != work) return false;
        current.Remove(work.Job.GameId);
        work.Signalling = state != RecognitionJobState.Completed;
        work.DisposeIfFinished();
        return work.Signalling;
    }

    private void Signal(Work work)
    {
        try
        {
            work.Cancellation.Cancel();
        }
        catch (AggregateException)
        {
            ObserverFailed = true;
        }
        finally
        {
            lock (gate)
            {
                work.Signalling = false;
                work.DisposeIfFinished();
            }
        }
    }

    public void Cancel(Guid id) => Cancel([id]);

    public void Cancel(IReadOnlyCollection<Guid> ids) =>
        End(ids, RecognitionJobState.Cancelled, UiText.Get("识别已取消。"));

    public void CancelAll() => End(null, RecognitionJobState.Cancelled, UiText.Get("识别已取消。"));

    public RecognitionResult RequireCurrentResult(Guid id)
    {
        lock (gate)
        {
            if (!jobs.TryGetValue(id, out var work) || work.Job is not
                {
                    State: RecognitionJobState.NeedsReview,
                    Result: { } result
                }
                || current.GetValueOrDefault(work.Job.GameId) != work || work.Cancellation.IsCancellationRequested
                || result.AuthGeneration is { } generation && auth is not null && auth.Generation != generation)
                throw new StaleLibraryRequestException();
            return result;
        }
    }

    public CancellationToken DecisionCancellation(Guid id)
    {
        lock (gate)
        {
            _ = RequireCurrentResult(id);
            return jobs[id].Cancellation.Token;
        }
    }

    internal void MarkResolved(IReadOnlyCollection<Guid> ids, string message) =>
        End(ids, RecognitionJobState.Completed, message);

    public void MarkStale(Guid id, string message) => MarkStale([id], message);

    internal void MarkStale(IReadOnlyCollection<Guid> ids, string message) =>
        End(ids, RecognitionJobState.Stale, message);

    // Publish the terminal states together. In particular, observers must never try
    // to admit a shrinking tail of a batch already rejected in its entirety.
    private void End(IReadOnlyCollection<Guid>? ids, RecognitionJobState state, string message)
    {
        if (ids is { Count: 0 }) return;
        List<Work>? retired = null;
        lock (gate)
        {
            foreach (var id in ids ?? current.Values.Select(w => w.Job.Id).ToArray())
                if (jobs.TryGetValue(id, out var work) &&
                    (state != RecognitionJobState.Stale || work.Job.State == RecognitionJobState.NeedsReview)
                    && EndLocked(work, state, message))
                    (retired ??= []).Add(work);
        }
        if (retired is not null)
            foreach (var work in retired) Signal(work);
        Notify(ids is { Count: 1 } ? ids.First() : null);
    }

    internal void InvalidateEnrichment(Guid[] ids)
    {
        if (ids.Length == 0) return;
        lock (gate)
            foreach (var id in ids)
                if (jobs.TryGetValue(id, out var work) && work.Job is
                    {
                        State: RecognitionJobState.NeedsReview,
                        Result: { } result
                    })
                    work.Job = work.Job with
                    {
                        Result = result.WithoutEnrichment(),
                        Message = UiText.Get("在线补充已失效，本地结果保留。")
                    };
        Notify(ids.Length == 1 ? ids[0] : null);
    }

    private void RequireOwnerLocked(Work work)
    {
        // Another member of the batch may still be signalling its readers.
        work.Cancellation.Token.ThrowIfCancellationRequested();
        if (current.GetValueOrDefault(work.Job.GameId) != work)
            throw new OperationCanceledException();
    }

    private void Update(Work work, RecognitionJobState state)
    {
        lock (gate)
        {
            work.Cancellation.Token.ThrowIfCancellationRequested();
            if (work.Settled || current.GetValueOrDefault(work.Job.GameId) != work) return;
            work.Job = work.Job with { State = state };
        }
        Notify();
    }

    private async Task Worker()
    {
        await foreach (var (work, input, online, includePe) in channel.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            Exception? failure = null;
            try
            {
                var token = work.Cancellation.Token;
                token.ThrowIfCancellationRequested();
                if (!await library.IsRecognitionCurrentAsync(input, token).ConfigureAwait(false))
                    throw new StaleLibraryRequestException();
                lock (gate) RequireOwnerLocked(work);
                var result = await engine.RecognizeAsync(input, work.Job.Id, online, includePe,
                    s => Update(work, s), token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (!await library.IsRecognitionCurrentAsync(input, token).ConfigureAwait(false))
                    throw new StaleLibraryRequestException();
                lock (gate)
                {
                    RequireOwnerLocked(work);
                    if (result.Generation != work.Job.Id || result.Input != input)
                        throw new StaleLibraryRequestException();
                    if (result.AuthGeneration is { } epoch && auth is not null && auth.Generation != epoch)
                        result = result.WithoutEnrichment();
                    work.Job = work.Job with { State = RecognitionJobState.NeedsReview, Result = result };
                }
            }
            catch (Exception e)
            {
                failure = e;
            }
            finally
            {
                Finish(work, failure);
            }
        }
    }

    private void Finish(Work work, Exception? failure)
    {
        lock (gate)
        {
            work.Settled = true;
            if (failure is not null && work.Job.State is not (RecognitionJobState.Stale or
                RecognitionJobState.Cancelled))
            {
                var state = failure is StaleLibraryRequestException ? RecognitionJobState.Stale
                    : failure is OperationCanceledException
                        ? RecognitionJobState.Cancelled
                        : RecognitionJobState.Failed;
                work.Job = work.Job with { State = state, Result = null, Message = SafeMessage(failure) };
            }
            if (work.Job.State != RecognitionJobState.NeedsReview)
            {
                if (current.GetValueOrDefault(work.Job.GameId) == work) current.Remove(work.Job.GameId);
                work.DisposeIfFinished();
            }
        }
        // Idle is a publication boundary. All synchronous result observers must finish first.
        Notify(work.Job.Id);
        lock (gate)
            if (--pending == 0) idle.TrySetResult();
    }

    private void Notify(Guid? review)
    {
        foreach (Action<Guid?> handler in ReviewsChanged?.GetInvocationList() ?? [])
            try
            {
                handler(review);
            }
            catch (Exception)
            {
                ObserverFailed = true;
            }
        Notify();
    }

    private void Notify()
    {
        // A presentation subscriber must not terminate a worker or strand pending work.
        foreach (Action handler in Changed?.GetInvocationList() ?? [])
            try
            {
                handler();
            }
            catch (Exception)
            {
                ObserverFailed = true;
            }
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (closed) return;
            closed = true;
        }
        try
        {
            shutdown.Cancel();
        }
        catch (AggregateException)
        {
            ObserverFailed = true;
        }
        channel.Writer.TryComplete();
        await Task.WhenAll(workers).ConfigureAwait(false);
        await WhenIdleAsync().ConfigureAwait(false);
        lock (gate)
        {
            foreach (var work in current.Values) work.Cancellation.Dispose();
            current.Clear();
        }
        shutdown.Dispose();
    }
}
