using System.Collections.Immutable;

namespace TheOrder.Presentation;

public sealed partial class RecognitionViewModel : ObservableState, IAsyncDisposable
{
    private readonly OfflineLibraryClient offline;
    private readonly RecognitionQueue queue;
    private readonly RecognitionReviewService reviews;
    private readonly IRecognitionCatalog catalog;
    private readonly OnlineAuthContext auth;
    private readonly WorkspaceViewModel workspace;
    private readonly IMediaIdentityDecisions identityDecisions;
    private readonly ViewOperations operations = new();
    private readonly ViewCommand manualBatch = new();
    private readonly PageRequest details = new();
    private long authGeneration;
    private int dirty = 1;
    private bool busy;

    // Keep the immutable review whose cards are on screen. Commands still resolve
    // the current review by id: the queue can retire it before the next UI tick.
    private RecognitionReview? presented;
    private string manualId = "", selectedCandidate = "";

    public RecognitionViewModel(OfflineLibraryClient offline, RecognitionQueue queue, RecognitionReviewService reviews,
        IRecognitionCatalog catalog, OnlineAuthContext auth, WorkspaceViewModel workspace,
        IMediaIdentityDecisions identityDecisions)
    {
        this.offline = offline;
        this.queue = queue;
        this.reviews = reviews;
        this.catalog = catalog;
        this.auth = auth;
        this.workspace = workspace;
        this.identityDecisions = identityDecisions;
        authGeneration = auth.Generation;
        reviews.Changed += OnChanged;
        queue.Changed += OnChanged;
    }

    public bool UseOnline { get; set => Set(ref field, value); } = true;

    // Read only bounded VERSIONINFO evidence. The scanner never runs the executable.
    public bool IncludePe { get; set => Set(ref field, value); } = true;

    public string ManualId
    {
        get => manualId;
        set
        {
            if (Set(ref manualId, value)) Changed(nameof(CanSaveManualPending));
        }
    }

    public bool Busy => busy;
    public string Message { get; private set; } = UiText.Get(
        "导入后自动识别。排序分严格大于 0.9、身份与版本一致且唯一领先时自动应用；歧义或证据不足的结果在作品详情中核对。");
    public string ProgressText { get; private set; } = UiText.Get("尚未开始识别。");
    // Pending imports have not entered RecognitionQueue yet. Keep the whole batch visible,
    // including detail verification, commit and artwork preparation after recognition ends.
    public RecognitionProgress Progress => imports?.Progress ?? queue.Progress;
    public bool HasRecognitionWork => imports?.Active == true ||
        queue.Progress is { Queued: > 0 } or { Processing: > 0 };
    public ImmutableArray<RecognitionReview> Reviews => reviews.Snapshot;
    public IReadOnlyList<RecognitionCandidateCard> Candidates { get; private set; } = [];
    public Guid? SelectedId => presented?.Id;
    public RecognitionCandidateCard? SelectedCandidateItem => Candidates.FirstOrDefault(c => c.Id == selectedCandidate);
    public RecognitionReview? SelectedReview => SelectedId is { } id ? Reviews.FirstOrDefault(r => r.Id == id) : null;
    public string SelectedCandidateId => selectedCandidate;
    public string? DisplayedCandidateId { get; private set; }
    public string? SelectedGameId => SelectedReview?.GameId;
    public string SelectedTitle { get; private set; } = UiText.Get("选择一项核对建议");
    public string LocalFacts { get; private set; } = "";
    public string SelectedMessage { get; private set; } = "";
    public string RemoteFacts { get; private set; } = UiText.Get("选择候选的“查看详情”，按需读取完整资料。");
    public ImageAddress? RemoteCoverKey { get; private set; }
    public IReadOnlyList<CandidateDetailLink> RemoteLinks { get; private set; } = Array.Empty<CandidateDetailLink>();
    public string? PersistenceError => (reviews.PersistenceError ?? reviews.CapacityError) is { } error
        ? RecognitionDisplayText.Message(error)
        : null;
    public bool HasSelection => SelectedId is not null;
    public bool CanApply => !busy && workspace.CanEdit && SelectedReview?.Status == RecognitionReviewStatus.NeedsReview
        && SelectedCandidateItem?.CanApply == true;
    public bool CanConfirmSelection => !busy && workspace.CanEdit && SelectedCandidateItem is not null &&
        !SelectedCandidateHasConflict;
    public bool CanLinkSelectedManually => !busy && workspace.CanEdit && HasSelection &&
        SelectedCandidateItem is not null;
    public bool SelectedCandidateHasConflict => SelectedReview?.Result?.Candidates
        .FirstOrDefault(c => c.Work.Id == selectedCandidate)?.Vetoed == true;
    public string ConfirmSelectionText => SelectedReview?.Status == RecognitionReviewStatus.NeedsReview
        ? UiText.Get("确认应用所选候选")
        : UiText.Get("复核并应用所选候选");
    public ClientResult? LastDecision { get; private set; }
    public RecognitionJobState? LastJobState => queue.Snapshot.LastOrDefault()?.State;

    private void OnChanged() => Interlocked.Exchange(ref dirty, 1);

    public Task InitializeAsync() => Track(async () =>
    {
        if (!offline.Capability.Loaded) return;
        await reviews.InitializeAsync(operations.Token);
        await reviews.RefreshValidityAsync(operations.Token);
        Refresh();
    });

    public void RefreshIfDirty()
    {
        if (operations.Stopped) return;
        if (authGeneration != auth.Generation)
        {
            authGeneration = auth.Generation;
            details.Cancel();
            ResetRemote(UiText.Get("详情不可用：凭据已变化，请重新读取。"));
            _ = Track(async () =>
            {
                await reviews.RefreshValidityAsync(operations.Token);
                Refresh();
            });
            Interlocked.Exchange(ref dirty, 1);
        }
        if (Interlocked.Exchange(ref dirty, 0) != 0) Refresh();
    }

    public void Refresh() => Refresh(SelectedReview);

    private void Refresh(RecognitionReview? selected)
    {
        ProgressText = RecognitionDisplayText.Progress(Progress);
        if (!ReferenceEquals(selected, presented))
        {
            var previous = presented;
            bool hadCandidate = SelectedCandidateItem is not null;
            presented = selected;
            ShowReview(selected);
            if (previous?.Id != SelectedId || hadCandidate && SelectedCandidateItem is null)
            {
                details.Cancel();
                selectedCandidate = "";
                ResetRemote(UiText.Get("选择候选后可查看完整详情。"));
                if (selected is not null) LastDecision = null;
            }
            if (previous?.GameId != selected?.GameId)
            {
                manualId = "";
                manualChoices = null;
                var version = ++manualChoicesVersion;
                if (selected is not null) _ = Track(() => LoadManualChoicesAsync(selected.GameId, version));
            }
        }
        NotifyAll();
    }

    private void ShowReview(RecognitionReview? selected)
    {
        if (selected is null)
        {
            Candidates = [];
            LocalFacts = SelectedMessage = "";
            SelectedTitle = UiText.Get("选择一项核对建议");
            return;
        }
        SelectedTitle = selected.Title;
        SelectedMessage = selected.Status switch
        {
            RecognitionReviewStatus.NeedsRecheck => UiText.Get("历史建议不能直接应用，请重新识别。"),
            RecognitionReviewStatus.Stale => UiText.Get("建议已失效，请重新识别或明确手动关联。"),
            _ => selected.Message is { } message
                ? RecognitionDisplayText.Message(message)
                : UiText.Get("先核对作品与版本，再应用建议。")
        };
        if (selected.Result is { } result)
        {
            LocalFacts = RecognitionDisplayText.LocalFacts(result);
            var candidates = result.Candidates.Select(c =>
                RecognitionDisplayText.Card(c, result.Input.Entry.CollectionBindings, selected.Status)).ToArray();
            if (!Candidates.SequenceEqual(candidates)) Candidates = candidates;
            if (result.Candidates.IsEmpty && selected.Status == RecognitionReviewStatus.NeedsReview &&
                selected.Message is null)
                SelectedMessage = UiText.Get("未获得在线候选。本地线索已保留，可重新识别或核对编号后手动关联。");
        }
        else
        {
            LocalFacts = UiText.Get("历史安装：") + selected.HistoricalFolder + "\n" + (selected.Message is { } message
                ? RecognitionDisplayText.Message(message)
                : "");
            Candidates = selected.HistoricalCandidates
                .Select(c => new RecognitionCandidateCard(c.Id, c.Title, UiText.Format($"历史排序分 {c.Confidence:0.000}"),
                    RecognitionDisplayText.Reason(c.Reason, false), UiText.Get("需要重新识别"), false)).ToArray();
        }
    }

    private void ResetRemote(string message)
    {
        DisplayedCandidateId = null;
        RemoteCoverKey = null;
        RemoteLinks = [];
        RemoteFacts = message;
    }

    public void Select(Guid id) => Select(Reviews.FirstOrDefault(r => r.Id == id));

    public void SelectForGame(string? gameId) => Select(gameId is null
        ? null
        : Reviews.FirstOrDefault(r => r.GameId == gameId));

    private void Select(RecognitionReview? review)
    {
        if (!ReferenceEquals(presented, review)) Refresh(review);
    }

    public void SelectCandidate(string id)
    {
        if (selectedCandidate == id || !Candidates.Any(c => c.Id == id)) return;
        if (NextMoeProtocol.TryParseWork(id, out _))
            _ = OpenDetailsAsync(id);
        else
        {
            details.Cancel();
            selectedCandidate = id;
            ResetRemote(UiText.Get("详情不可用：") + UiText.Get("读取失败，请重试。"));
            NotifyAll();
        }
    }

    public void ReportLocalDetailsFailure() => workspace.ReportUnexpected();

    public void ReportLinkFailure()
    {
        Message = UiText.Get("无法打开浏览器，请使用候选详情中的链接重试。");
        NotifyAll();
    }

    public Task StartAsync(ImmutableArray<string> selected, RecognitionMode mode)
    {
        if (manualBatch.Busy || !offline.Capability.Loaded || operations.Stopped) return Task.CompletedTask;
        if (imports?.Active != true) imports = null;
        return manualBatch.Run(token => Track(() => EnqueueSelectedAsync(selected, mode, token)), Refresh);
    }

    private async Task EnqueueSelectedAsync(ImmutableArray<string> selected, RecognitionMode mode,
        CancellationToken cancellation)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(operations.Token, cancellation);
        await reviews.InitializeAsync(stop.Token);
        var targets = await offline.RecognitionTargetsAsync(selected, mode, stop.Token);
        if (targets.IsEmpty)
        {
            Message = UiText.Get("没有符合条件的本地安装条目。愿望条目不参与本地识别。");
            return;
        }
        int added = 0, failed = 0;
        bool online = UseOnline, pe = IncludePe;
        foreach (string id in targets)
        {
            stop.Token.ThrowIfCancellationRequested();
            try
            {
                await queue.EnqueueAsync(id, mode, online, pe, stop.Token);
                added++;
            }
            catch (Exception e) when (e is InvalidDataException or InvalidOperationException)
            {
                failed++;
            }
        }
        Message = UiText.Format($"已排队 {added} 项") + (failed > 0
            ? UiText.Format($"，{failed} 项未能进入队列。")
            : UiText.Get("。高分建议仍需确认，不会自动更换关联。"));
    }

    public void CancelAll()
    {
        imports?.Cancel();
        manualBatch.Cancel();
        queue.CancelAll();
        Message = UiText.Get("已取消识别及本轮可用建议。");
        Refresh();
    }

    public Task ForgetRemovedAsync(ImmutableArray<string> ids) => Track(async () =>
    {
        var removed = ids.ToHashSet(StringComparer.Ordinal);
        imports?.Forget(removed);
        queue.Cancel([.. queue.Snapshot.Where(j => removed.Contains(j.GameId)).Select(j => j.Id)]);
        await reviews.IgnoreAsync([.. Reviews.Where(r => removed.Contains(r.GameId)).Select(r => r.Id)],
            operations.Token);
        Refresh();
    });

    private Task RetireSupersededAsync(string game, CancellationToken token) =>
        reviews.IgnoreAsync([.. Reviews.Where(r => r.GameId == game && r.Status != RecognitionReviewStatus.NeedsReview)
            .Select(r => r.Id)], token);

    public Task RerunAsync() => SelectedGameId is { } id
        ? StartAsync([id], RecognitionMode.Reidentify)
        : Task.CompletedTask;

    public Task IgnoreAsync() => SelectedId is { } id ? Track(async () =>
    {
        LastDecision = await reviews.IgnoreAsync(id, operations.Token);
        Message = LastDecision.Message;
        Refresh();
    }) : Task.CompletedTask;

    public Task ApplyAsync() => SelectedId is { } id && CanApply
        ? ApplyCapturedAsync(id, selectedCandidate, SelectedGameId)
        : Task.CompletedTask;

    private Task ApplyCapturedAsync(Guid id, string candidate, string? game) =>
        Mutate(c => reviews.ApplyAsync(id, candidate, c), game);

    public Task ConfirmSelectionAsync() => Track(async () =>
    {
        if (!CanConfirmSelection || SelectedGameId is not { } game || SelectedId is not { } original)
            return;
        var candidate = selectedCandidate;
        if (CanApply)
        {
            await ApplyCapturedAsync(original, candidate, game);
            return;
        }
        var authVersion = auth.Generation;
        busy = true;
        Message = UiText.Get("正在重新识别并复核所选作品；原关联和个人编辑会保留。");
        NotifyAll();
        Guid jobId = Guid.Empty;
        try
        {
            jobId = await queue.EnqueueAsync(game, RecognitionMode.Reidentify, UseOnline, IncludePe, operations.Token);
            await queue.WhenIdleAsync(operations.Token);
            await reviews.RefreshValidityAsync(operations.Token);
            var fresh = Reviews.FirstOrDefault(r => r.Id == jobId);
            var match = fresh?.Result?.Candidates.FirstOrDefault(c => c.Work.Id == candidate);
            // Refresh can advance from the original review to its replacement.
            // A different user selection must never inherit this confirmation.
            bool sameSelection = SelectedId == original
                ? selectedCandidate == candidate
                : SelectedId == jobId && (selectedCandidate.Length == 0 || selectedCandidate == candidate);
            if (!sameSelection || auth.Generation != authVersion || fresh?.GameId != game ||
                fresh.Status != RecognitionReviewStatus.NeedsReview || match is not { Vetoed: false })
            {
                Message = UiText.Get("所选作品未通过当前复核，或选择已变化。没有应用旧建议；请查看新的识别结果。");
                return;
            }
            Select(jobId);
            SelectCandidate(candidate);
        }
        finally
        {
            busy = false;
            Refresh();
        }
        if (CanApply && SelectedId == jobId && selectedCandidate == candidate)
            await ApplyCapturedAsync(jobId, candidate, game);
    });

    public Task ManualLinkAsync()
    {
        if (SelectedGameId is not { } id) return Task.CompletedTask;
        var target = ManualId.Trim();
        return Mutate(c => reviews.ManualLinkAsync(id, target, c), id);
    }

    public Task ManualLinkSelectedAsync()
    {
        if (!CanLinkSelectedManually || SelectedGameId is not { } id) return Task.CompletedTask;
        var target = selectedCandidate;
        return Mutate(c => reviews.ManualLinkAsync(id, target, c), id);
    }

    public Task<RecognitionTitleMatches> FindByTitleAsync(string gameId, string title, CancellationToken cancellation)
        => reviews.FindByTitleAsync(gameId, title, cancellation);

    public Task LinkTitleMatchAsync(RecognitionTitleMatches matches, string workId)
    {
        var gameId = matches.Input.Entry.Id;
        return workspace.SelectedId == gameId && workspace.CanEdit
            ? Mutate(token => reviews.LinkTitleMatchAsync(matches, workId, token), gameId, advanceReview: false)
            : Task.CompletedTask;
    }

    public Func<string, string?, Task>? ReviewCompleted { get; set; }

    // The workspace owns the write and its cancellation. Both paths must refresh
    // validity and retire superseded reviews before allowing another decision.
    private async Task<ClientResult> CommitDecisionAsync(string? gameId,
        Func<CancellationToken, Task<ClientResult>> action, CancellationToken token, bool automatic)
    {
        busy = true;
        try
        {
            NotifyAll();
            var decision = await workspace.ApplyLibraryChangeAsync(action, gameId,
                preserveSelection: automatic, cancellation: token);
            LastDecision = decision;
            if (!automatic) Message = decision.Message;
            await reviews.RefreshValidityAsync(token);
            if (decision.IsCommitted && gameId is not null)
                await RetireSupersededAsync(gameId, token);
            else if (automatic && !decision.IsCommitted)
                Message = UiText.Get("自动应用未完成，导入资料保持不变：") + decision.Message;
            return decision;
        }
        finally
        {
            busy = false;
            Refresh();
        }
    }

    private Task Mutate(Func<CancellationToken, Task<ClientResult>> action, string? gameId,
        bool advanceReview = true) => Track(async () =>
    {
        if (busy) return;
        var before = Reviews;
        var decision = await CommitDecisionAsync(gameId, action, operations.Token, automatic: false);
        if (LastDecision?.IsCommitted == true && PrepareImportedArtwork is { } prepare &&
            offline.CurrentSnapshot?.Find(gameId)?.Metadata is { } metadata)
        {
            try
            {
                if (!await prepare(metadata.Id, operations.Token))
                    Message += UiText.Get(" 图片准备未完成，可稍后刷新重试。");
            }
            catch (OperationCanceledException) { }
            catch
            {
                Message += UiText.Get(" 图片准备未完成，可稍后刷新重试。");
            }
            Refresh();
        }
        if (advanceReview && decision.IsCommitted && gameId is not null && ReviewCompleted is { } completed)
        {
            // Follow the order the user saw, skipping entries retired by the save.
            var pending = Reviews.Select(r => r.GameId).ToHashSet(StringComparer.Ordinal);
            pending.Remove(gameId);
            var order = before.Select(r => r.GameId);
            var next = order.SkipWhile(id => id != gameId).Concat(order).FirstOrDefault(pending.Contains);
            await completed(gameId, next);
        }
    });

    public Task OpenDetailsAsync(string candidateId) => Track(async () =>
    {
        if (SelectedId is not { } review || !NextMoeProtocol.TryParseWork(candidateId, out var parsed))
            return;
        selectedCandidate = candidateId = parsed;
        long epoch = auth.Generation;
        await details.RunAsync(async token =>
        {
            ResetRemote(UiText.Get("正在读取候选详情…"));
            NotifyAll();
            var result = await catalog.DetailsAsync(candidateId, false, token);
            if (token.IsCancellationRequested || epoch != auth.Generation || SelectedId != review ||
                selectedCandidate != candidateId)
                return;
            DisplayedCandidateId = candidateId;
            RemoteCoverKey = ImageAddress.Remote(result.CoverUrl, result.FetchedAt);
            RemoteLinks = CandidateDetailLinks.From(result);
            RemoteFacts = RecognitionDisplayText.RemoteFacts(result);
        }, failure =>
        {
            if (failure is OperationCanceledException)
                RemoteFacts = UiText.Get("详情不可用：读取已取消。");
            else if (failure is not null && epoch == auth.Generation && SelectedId == review &&
                selectedCandidate == candidateId)
                RemoteFacts = UiText.Get("详情不可用：") + (failure is OnlineException
                    ? failure.Message
                    : UiText.Get("读取失败，请重试。"));
            NotifyAll();
        }, operations.Token);
    });

    private Task Track(Func<Task> action) => operations.Run(async () =>
    {
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            Message = UiText.Get("操作已取消。");
            NotifyAll();
        }
        catch (Exception e)
        {
            Message = e is OnlineException or InvalidDataException or InvalidOperationException
                ? e.Message
                : UiText.Get("操作未完成，请重试；已有书架不会因此被替换。");
            NotifyAll();
        }
    });

    public async ValueTask DisposeAsync()
    {
        if (operations.Stopped) return;
        var drain = operations.DisposeAsync();
        details.Cancel();
        await drain;
        await queue.DisposeAsync();
        try
        {
            await reviews.FlushAsync();
        }
        catch (Exception e) when (e is IOException or InvalidDataException or DataIsolationException or
            UnauthorizedAccessException)
        { }
        reviews.Changed -= OnChanged;
        queue.Changed -= OnChanged;
        await reviews.DisposeAsync();
    }
}
