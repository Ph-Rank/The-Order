namespace TheOrder.Presentation;

public sealed record GameVideoItem(string VideoId, string Name, IgdbVideo[] Relations, bool UserProvided)
{
    public string Classification => UserProvided ? "用户提供 · 未核验" : GameVideos.Classification(Name);
    public string Url => "https://www.youtube.com/watch?v=" + VideoId;
}

public sealed class GameVideoViewModel(GameVideoReader reader, IMediaIdentityDecisions decisions) : ObservableState,
    IDisposable
{
    private readonly PageRequest pendingPage = new();

    public GameVideoSource? Source { get; private set; }
    // Game, evidence and its video revision must survive or retire together.
    private (IgdbGame Game, bool Installed, MediaIdentityDecisionDocument Choices)? edition;

    public IgdbGame? Game => edition?.Game;
    public IgdbGame[] Candidates { get; private set; } = [];

    public (IgdbGame[] Primary, IgdbGame[] Other) CandidateGroups => Source is { } source
        ? GameVideos.GroupCandidates(source, Candidates, mapping) : ([], []);

    public bool IsRejected(IgdbGame game) => mapping?.Rejects(new("IGDB", "Game", game.Id.ToString())) == true;

    public GameVideoItem[] Videos { get; private set; } = [];
    public string Message { get; private set; } = "";
    public bool Busy => pendingPage.Pending;
    public bool UsesWorkLevelMatch => edition is { Installed: false };
    public bool Complete { get; private set; }
    public long Version => pendingPage.Version;
    public string? DefaultVideo => VideoChoices?.Confirmed?.Target.Id;
    private MediaIdentityDecisionDocument? mapping, manualChoices;

    private MediaIdentityDecisionDocument? VideoChoices => edition?.Choices ?? manualChoices;
    private MediaUserLinks? userLinks;
    private bool loaded;

    public bool SetSource(GameVideoSource? source)
    {
        if (pendingPage.Closed) return false;
        bool changed = !(Source?.SameLookup(source) ?? source is null);
        Source = source;
        if (!changed) return false;
        edition = null;
        Candidates = [];
        Videos = [];
        mapping = manualChoices = null;
        userLinks = null;
        Message = "";
        Complete = loaded = false;
        if (!pendingPage.Cancel()) return false;
        Changed(null);
        return true;
    }

    public Task LoadAsync(bool refresh = false, string? search = null)
    {
        if (!pendingPage.Idle || Source is not { } source || loaded && !refresh && search is null)
            return Task.CompletedTask;
        return pendingPage.RunAsync(async token =>
        {
            Message = "正在读取游戏影像…";
            NotifyReading(token);
            var context = source.Context;
            var choices = await decisions.ReadAsync(context, token);
            var manual = await decisions.ReadLinksAsync(context, token);
            var personal = await decisions.ReadAsync(source.VideoContext(0), token);
            token.ThrowIfCancellationRequested();
            userLinks = manual;
            manualChoices = personal;
            bool conflict = source.ExplicitIds.Length > 1 && choices.Confirmed is null && search is null;
            if (conflict || mapping?.Revision != choices.Revision)
                DiscardMatch(choices);
            else Rebuild(); // Cancellation during lookup must leave the local links and their cards together.
            if (conflict)
            {
                Message = "已有多个互相冲突的 IGDB 编号，请手动核对对应游戏。";
                return;
            }

            var (result, game, installed, stale) = await reader.FindAsync(source, choices, search, refresh, token);
            token.ThrowIfCancellationRequested();
            (IgdbGame, bool, MediaIdentityDecisionDocument)? selected = game is null ? null
                : (game, installed, await decisions.ReadAsync(source.VideoContext(game.Id), token));
            var latest = await decisions.ReadAsync(context, token);
            token.ThrowIfCancellationRequested();
            if (latest.Revision != choices.Revision)
            {
                DiscardMatch(latest);
                Message = "游戏对应已被另一项操作修改，请刷新影像后重试。";
                return;
            }

            Candidates = result.Games;
            Complete = result.Complete;
            edition = selected;
            loaded = true;
            Rebuild();
            if (game is null)
                Message = Candidates.Length == 0 ? "未找到对应游戏，可更换标题或添加视频。" : Complete ? "请选择对应的游戏版本。" : "候选未读全，请手动核对。";
            else if (stale)
                Message = "在线影像暂不可用，已显示缓存。";
            else if (Videos.Length > 0)
                Message = "";
            else Message = game.Videos.Length > 0 ? "此游戏的影像已被排除，可在选项中恢复。" : "本次未读取到可用影像，可稍后刷新。";
        }, error =>
        {
            if (error is OperationCanceledException)
                Message = "已取消读取，可以重试。";
            else if (error is not null)
                Message = error is GameVideoException issue ? issue.UserMessage : "游戏影像资料暂不可用，可以重试。";
            Changed(null);
        }, handles: static e => e is IOException or InvalidDataException or UnauthorizedAccessException);
    }

    public async Task ConfirmAsync(IgdbGame candidate)
    {
        if (Source is not { } source || mapping is null || !Candidates.Contains(candidate) || Busy)
            return;
        var decision = Choice(source, candidate, MediaIdentityDecisionKind.Confirmed, "用户确认 IGDB 游戏对应；作品级，未确认本地发行版本");
        var revision = mapping.Revision;
        var committed = false;
        await Mutate(token => decisions.ApplyAsync(decision, revision, token), saved =>
        {
            ClearGame(saved);
            committed = true;
        });
        if (committed && source.SameLookup(Source))
        {
            loaded = false;
            await LoadAsync();
        }
    }

    private static MediaIdentityDecision Choice(GameVideoSource source, IgdbGame game,
        MediaIdentityDecisionKind kind, string evidence)
        => new(new("IGDB", "Game", game.Id.ToString()), kind, source.Context, GameVideos.IdentityFormat(game),
            game.VersionParent?.ToString(), DateTimeOffset.UtcNow, MediaIdentityDecisionOrigin.User, evidence);

    public Task RejectGameAsync(IgdbGame candidate)
    {
        if (Source is not { } source || mapping is null || !Candidates.Contains(candidate) || Busy)
            return Task.CompletedTask;
        var decision = Choice(source, candidate, MediaIdentityDecisionKind.Rejected, "用户排除 IGDB 游戏对应");
        var revision = mapping.Revision;
        return Mutate(token => decisions.ApplyAsync(decision, revision, token), ClearGame);
    }

    private void ClearGame(MediaIdentityDecisionDocument saved)
    {
        mapping = saved;
        edition = null;
        Rebuild();
    }

    private void DiscardMatch(MediaIdentityDecisionDocument current)
    {
        Candidates = [];
        loaded = Complete = false;
        ClearGame(current);
    }

    public Task WithdrawAsync()
    {
        if (Source is not { } source || mapping is null || Game is not { } game || Busy)
            return Task.CompletedTask;
        var chosen = mapping.Confirmed ?? Choice(source, game, MediaIdentityDecisionKind.Confirmed, "用户撤销已有 IGDB 编号对应");
        var withdrawal = chosen with
        {
            Kind = MediaIdentityDecisionKind.Withdrawn,
            Context = source.Context,
            DecidedAtUtc = DateTimeOffset.UtcNow
        };
        var revision = mapping.Revision;
        return Mutate(token => decisions.ApplyAsync(withdrawal, revision, token), saved =>
        {
            ClearGame(saved);
            loaded = false;
        });
    }

    public Task ChooseVideoAsync(GameVideoItem item, bool reject)
    {
        if (Source is not { } source || !Videos.Contains(item) || Busy) return Task.CompletedTask;
        var context = source.VideoContext(Game?.Id ?? 0);
        return Mutate(async token =>
        {
            var current = VideoChoices ?? await decisions.ReadAsync(context, token);
            token.ThrowIfCancellationRequested();
            return await decisions.ApplyAsync(new(new("YouTube", "Video", item.VideoId), reject
                ? MediaIdentityDecisionKind.Rejected
                : MediaIdentityDecisionKind.Confirmed,
                context, item.UserProvided
                    ? "UserProvided"
                    : "IGDB", null, DateTimeOffset.UtcNow, MediaIdentityDecisionOrigin.User,
                (item.UserProvided
                    ? "用户提供；未核验："
                    : "IGDB video records: " + string.Join(",", item.Relations.Select(x => x.Id)) + "; ") + item.Name),
                current.Revision, token);
        }, ApplyVideoChoices);
    }

    public Task AddManualAsync(string url)
    {
        if (Source is not { } source || Busy) return Task.CompletedTask;
        if (!GameVideos.TryYouTube(url, out var id))
        {
            Message = "请输入有效的 HTTPS YouTube 视频地址。";
            Changed(null);
            return Task.CompletedTask;
        }
        var target = new MediaIdentityReference("YouTube", "Video", id);
        var context = source.Context;
        return Mutate(async token =>
        {
            var current = userLinks ?? await decisions.ReadLinksAsync(context, token);
            token.ThrowIfCancellationRequested();
            return await decisions.ChangeLinkAsync(context, new(context, target, MediaUserLinkState.Related,
                "用户提供的视频", "YouTube", "RELATED", "用户提供；未核验", DateTimeOffset.UtcNow), target, current.Revision, token);
        }, saved =>
        {
            userLinks = saved;
            Rebuild();
        });
    }

    public Task RemoveManualAsync(GameVideoItem item)
    {
        if (Source is not { } source || !item.UserProvided || !Videos.Contains(item) || userLinks is null || Busy)
            return Task.CompletedTask;
        var revision = userLinks.Revision;
        return Mutate(token => decisions.ChangeLinkAsync(source.Context, null, new("YouTube", "Video", item.VideoId),
            revision, token),
            saved =>
            {
                userLinks = saved;
                Rebuild();
            });
    }

    public Task ResetVideoChoicesAsync()
    {
        if (Source is not { } source || Busy || VideoChoices is not { } choices)
            return Task.CompletedTask;
        var context = source.VideoContext(Game?.Id ?? 0);
        return Mutate(token => decisions.ResetAsync(context, choices.Revision, token), ApplyVideoChoices);
    }

    private void ApplyVideoChoices(MediaIdentityDecisionDocument saved)
    {
        if (edition is { } match)
            edition = (match.Game, match.Installed, saved);
        else manualChoices = saved;
        Rebuild();
    }

    private Task Mutate<T>(Func<CancellationToken, Task<T>> action, Action<T> publish) =>
        pendingPage.RunAsync(async token =>
        {
            NotifyReading(token);
            var saved = await action(token);
            token.ThrowIfCancellationRequested();
            publish(saved);
            Message = "已保存你的选择。";
        }, error =>
        {
            if (error is not (null or OperationCanceledException)) Message = "保存失败或选择已改变，请刷新后重试；原记录保留。";
            Changed(null);
        }, handles: static e => e is IOException or InvalidDataException or UnauthorizedAccessException);

    private void Rebuild()
    {
        var data = (Game?.Videos ?? []).GroupBy(x => x.VideoId)
            .Select(g => new GameVideoItem(g.Key, g.First().Name, g.ToArray(), false));
        var fingerprint = userLinks?.Items.Length > 0 ? Source?.Fingerprint : null;
        var manual = (userLinks?.Items ?? []).Where(x => x.Source.Fingerprint == fingerprint)
            .Select(x => new GameVideoItem(x.Target.Id, x.Title, [], true));
        var preferred = DefaultVideo;
        Videos = data.Concat(manual).DistinctBy(x => x.VideoId)
            .Where(x => VideoChoices?.Rejects(new("YouTube", "Video", x.VideoId)) != true)
            .OrderByDescending(x => x.VideoId == preferred).ThenBy(x => x.Classification.StartsWith("宣传片")
                ? 0
                : x.Classification.StartsWith("OP") ? 1 : 2).ThenBy(x => x.Name).ToArray();
    }

    public void Cancel() => Cancel(false);

    private void Cancel(bool close)
    {
        var busy = Busy;
        if (pendingPage.Cancel(close) && busy)
        {
            loaded = false;
            Message = "已取消读取，可以重试。";
            Changed(null);
        }
    }

    public void Dispose()
    {
        Cancel(true);
        Source = null;
    }
}
