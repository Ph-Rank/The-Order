namespace TheOrder.Application;

public sealed partial class RecognitionReviewService
{
    public Task<ClientResult> IgnoreAsync(Guid id, CancellationToken cancellation) => IgnoreAsync([id], cancellation);

    public async Task<ClientResult> IgnoreAsync(ImmutableHashSet<Guid> ids, CancellationToken cancellation)
    {
        if (ids.IsEmpty) return new(ClientOutcome.Success, "");
        using var decisionLease = await SemaphoreLease.EnterAsync(decision, cancellation).ConfigureAwait(false);
        try
        {
            await InitializeAsync(cancellation).ConfigureAwait(false);
            using (await SemaphoreLease.EnterAsync(persistence, cancellation).ConfigureAwait(false))
            {
                var before = Snapshot;
                var kept = before.RemoveAll(r => ids.Contains(r.Id));
                if (kept.Length == before.Length) throw new StaleLibraryRequestException();
                await SaveSnapshotAsync(kept, cancellation).ConfigureAwait(false);
                // Other results may have arrived during I/O. Remove only the captured IDs.
                lock (gate) reviews = reviews == before ? kept : reviews.RemoveAll(r => ids.Contains(r.Id));
                queue.MarkResolved(ids, UiText.Get("已忽略本次建议；以后仍可重新识别。"));
            }
            Notify();
            return new(ClientOutcome.Success, UiText.Get("已忽略这一次核对建议。"));
        }
        catch (Exception e) when (ClientResult.WriteFailure(e) is { } failure)
        {
            return failure;
        }
    }

    public Task<ClientResult> ApplyAsync(Guid reviewId, string candidateId, CancellationToken cancellation) =>
        DecideAsync(cancellation, token => ApplyCandidateAsync(reviewId, candidateId, automatic: false, token));

    public Task<ClientResult> ApplyAutomaticAsync(Guid reviewId, CancellationToken cancellation) =>
        DecideAsync(cancellation, token => ApplyCandidateAsync(reviewId, "", automatic: true, token));

    public Task<ClientResult> ManualLinkAsync(string gameId, string workId, CancellationToken cancellation) =>
        NextMoeProtocol.TryParseWork(workId, out var id)
        ? DecideAsync(cancellation, async token =>
        {
            var input = await offline.CaptureRecognitionAsync(gameId, token).ConfigureAwait(false);
            return await LinkAsync(input, id, token).ConfigureAwait(false);
        })
        : Task.FromResult(new ClientResult(ClientOutcome.ValidationFailure,
            "请填写目录作品编号，或 KunGal 的 https://www.kungal.com/galgame/编号 链接。"));

    public async Task<RecognitionTitleMatches> FindByTitleAsync(string gameId, string title,
        CancellationToken cancellation)
    {
        title = title.Trim();
        if (title.Length is < 1 or > 512) throw new OnlineException(OnlineFailure.InvalidRequest);
        var input = await offline.CaptureRecognitionAsync(gameId, cancellation).ConfigureAwait(false);
        var account = await auth.CaptureAsync(cancellation).ConfigureAwait(false);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation, account.Changed, lifetime.Token);
        var page = await catalog.SearchAsync(title, null, stop.Token).ConfigureAwait(false);
        stop.Token.ThrowIfCancellationRequested();
        return auth.Accept(account, () => new RecognitionTitleMatches(input, account,
            [.. page.Items.DistinctBy(work => work.Id).Take(20)], page.NextCursor is not null));
    }

    public Task<ClientResult> LinkTitleMatchAsync(RecognitionTitleMatches matches, string workId,
        CancellationToken cancellation)
        => matches.Results.Any(candidate => candidate.Id == workId)
            ? DecideAsync(cancellation, token => LinkAsync(matches.Input, workId, token, search: matches.Auth))
            : Task.FromResult(new ClientResult(ClientOutcome.Conflict, UiText.Get("请重新查找并选择要关联的作品。")));

    // All user and automatic decisions share this lock with IgnoreAsync. Resolve
    // the evidence and authority for the chosen operation only after admission.
    private async Task<ClientResult> DecideAsync(CancellationToken cancellation,
        Func<CancellationToken, Task<ClientResult>> apply)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellation, lifetime.Token);
        using var lease = await SemaphoreLease.EnterAsync(decision, stopping.Token).ConfigureAwait(false);
        try
        {
            await InitializeAsync(stopping.Token).ConfigureAwait(false);
            return await apply(stopping.Token).ConfigureAwait(false);
        }
        catch (OnlineException e)
        {
            return new(ClientOutcome.ValidationFailure, e.Message);
        }
        catch (ObjectDisposedException)
        {
            return new(ClientOutcome.Conflict, UiText.Get("书架已重新加载或关闭，请重新识别后决定。"));
        }
        catch (Exception e) when (ClientResult.WriteFailure(e) is { } failure)
        {
            return failure;
        }
    }

    private Task<ClientResult> ApplyCandidateAsync(Guid id, string workId, bool automatic, CancellationToken token)
    {
        if (Snapshot.FirstOrDefault(r => r.Id == id)?.Status != RecognitionReviewStatus.NeedsReview)
            throw new StaleLibraryRequestException();
        var result = queue.RequireCurrentResult(id);
        if (automatic)
            workId = AutomaticRecognitionPolicy.Select(result)?.Work.Id
                ?? throw new InvalidDataException(UiText.Get(
                    "没有可安全自动应用的候选，请在识别与核对中选择。排序分须严格大于 0.9，且没有版本或身份冲突。"));
        var candidate = result.Candidates.FirstOrDefault(c => c.Work.Id == workId) ??
            throw new StaleLibraryRequestException();
        if (candidate.Vetoed)
            throw new InvalidDataException(candidate.VersionNeedsConfirmation
                ? UiText.Get("版本信息不足，需要确认；不能直接应用。")
                : UiText.Get("此候选存在身份冲突，不能直接应用；请核对版本后使用手动关联。"));
        if (result.SourceFingerprint != RecognitionFingerprint.Identity(result.Input.Entry))
            throw new StaleLibraryRequestException();
        return LinkAsync(result.Input, workId, token, result, automatic);
    }

    private async Task<ClientResult> LinkAsync(RecognitionEntrySnapshot input, string workId,
        CancellationToken cancellation, RecognitionResult? review = null, bool automatic = false,
        OnlineAuthSnapshot? search = null)
    {
        if (!CatalogIds.IsNextMoe(workId))
            throw new InvalidDataException(UiText.Get("目录作品编号须为 1 至 20 位数字。"));
        var account = search ?? await auth.CaptureAsync(cancellation).ConfigureAwait(false);
        var reviewChanged = review is null ? default : queue.DecisionCancellation(review.Generation);
        using var operation = CancellationTokenSource.CreateLinkedTokenSource(cancellation, account.Changed, reviewChanged);
        var token = operation.Token;
        var library = offline.Required();
        await using var transaction = await library.BeginRecognitionCommitAsync(input, token).ConfigureAwait(false);

        // A title search and automatic recognition authorize exactly the chosen id.
        // Explicit manual links still allow catalog-verified canonical redirects.
        var work = await catalog.DetailsAsync(workId, true, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if ((automatic || search is not null) && work.Id != workId)
            throw new InvalidDataException(UiText.Get("候选作品编号已变化，保留本地条目，请重新核对。"));
        if (review is not null)
            await CheckCandidateAsync(review, work, automatic, token).ConfigureAwait(false);

        var receipt = await library.CommitLinkAsync(input.Entry.Id, work, transaction, preserveName: true,
            preserveMergedName: true, cancellation: token, verifyBeforeCommit: VerifyAsync).ConfigureAwait(false);
        return await ResolveAsync(input.Entry.Id, review?.Generation, ClientResult.FromCommit(receipt))
            .ConfigureAwait(false);

        async Task VerifyAsync()
        {
            if (review is not null)
            {
                queue.RequireCurrentResult(review.Generation);
                var actual = await evidence.ReadAsync(input.EvidenceEntry, review.Local.IncludePe, token)
                    .ConfigureAwait(false);
                if (actual.Fingerprint != review.Local.Fingerprint)
                {
                    queue.MarkStale(review.Generation, UiText.Get("本地识别证据已变化，请重新识别。"));
                    throw new StaleLibraryRequestException();
                }
                queue.RequireCurrentResult(review.Generation);
            }
            auth.Accept(account, () =>
            {
                token.ThrowIfCancellationRequested();
                return true;
            });
        }
    }

    private async Task CheckCandidateAsync(RecognitionResult result, WorkMetadata work, bool automatic,
        CancellationToken token)
    {
        var releases = await catalog.ReleasesAsync(work.Id, token).ConfigureAwait(false);
        // Keep the competitors' original bounded release evidence. Dropping it can veto a
        // still-valid competitor and fabricate uniqueness when the selected work changes.
        IEnumerable<WorkMetadata> context = automatic
            ? result.Candidates.Select(c => c.Work.Id == work.Id ? work : c.Work)
                .Concat(result.AdditionalCompetitors)
            : [work];
        var releaseContext = automatic ? result.ReleaseContext.SetItem(work.Id, releases)
            : ImmutableDictionary<string, ImmutableArray<ReleaseIdentity>>.Empty.Add(work.Id, releases);
        var ranked = await Task.Run(() => ranker.Rank(result.Identity.Evidence, context, releaseContext, token),
            token).ConfigureAwait(false);
        var current = ranked.FirstOrDefault(c => c.Work.Id == work.Id);
        if (current is null || current.Vetoed)
            throw new InvalidDataException(UiText.Get("最新详情与本地证据存在冲突，请重新核对。"));
        if (!automatic) return;
        if (AutomaticRecognitionPolicy.ConflictsWithManualBinding(result.Input.Entry.CollectionBindings, work))
            throw new InvalidDataException(UiText.Get("候选与手动绑定的网站编号冲突，请核对后选择作品。"));
        if (ranked[0].Work.Id != work.Id || !current.HighConfidence ||
            !AutomaticRecognitionPolicy.Eligible(current))
            throw new InvalidDataException(UiText.Get("最新详情已不满足唯一且大于 0.9 的自动应用条件，请手动核对。"));
    }

    private async Task<ClientResult> ResolveAsync(string gameId, Guid? reviewId, ClientResult presented)
    {
        // The durable library result is authoritative even if review cleanup subsequently fails.
        try
        {
            if (reviewId is { } resolved)
            {
                lock (gate) reviews = reviews.RemoveAll(r => r.Id == resolved);
                queue.MarkResolved([resolved], UiText.Get("已保存关联。"));
            }
            else
            {
                var message = UiText.Get("已手动关联，旧建议失效。");
                Guid[] superseded;
                lock (gate)
                {
                    superseded = [.. reviews.Where(r => r.GameId == gameId).Select(r => r.Id)];
                    var proposed = reviews.Select(r => r.GameId == gameId
                        ? r with
                        {
                            Status = RecognitionReviewStatus.Stale,
                            Message = message
                        } : r);
                    var admitted = codec.PrepareAdmission([.. proposed]);
                    Publish(admitted);
                }
                queue.MarkStale(superseded, message);
            }
            await FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or
            DataIsolationException)
        {
            PersistenceError = UiText.Get("关联已经保存，但核对队列更新失败。");
            presented = new(ClientOutcome.CommittedWithWarning, PersistenceError);
        }
        Notify();
        return presented;
    }
}
