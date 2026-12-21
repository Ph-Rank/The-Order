namespace TheOrder.Presentation;

// Independent on-demand operation: a failed link lookup never clears the album or track page.
public sealed class MusicListeningViewModel(IMusicListeningReader reader) : ObservableState, IDisposable
{
    private readonly PageRequest pendingPage = new();

    public MusicBrainzReference? Reference { get; private set; }
    public MusicOutletResult? Current { get; private set; }
    public MusicDigitalOutletResult? Digital { get; private set; }
    public AppleCatalogResult? Apple { get; private set; }
    public MediaUserLinks? Choices { get; private set; }
    public string Message { get; private set; } = "展开后读取已收录的入口。";
    // Routine success and bounded-search notes belong in source details. Actual
    // failures, offline fallback and empty results must remain visible.
    public bool NeedsAttention { get; private set; }
    public bool Busy => pendingPage.Pending;
    public bool CanLoad => pendingPage.Idle && Reference is not null;
    public bool CanFindDigital => CanLoad && HasDigitalContext;
    public bool CanFindApple => CanLoad && Current?.Snapshot.Entity.Kind == MusicBrainzEntityKind.Release;

    public void SetContext(MusicBrainzReference? reference)
    {
        if (Reference == reference || !pendingPage.Cancel()) return;
        Reference = MusicOutlets.Reference(reference) ? reference : null;
        Current = null;
        Digital = null;
        Apple = null;
        Choices = null;
        Message = "展开后读取已收录的入口；平台存在不代表当前地区或订阅可播放。";
        NeedsAttention = false;
        Changed(null);
    }

    private bool HasDigitalContext => Current?.Snapshot is
    {
        Entity.Kind: MusicBrainzEntityKind.Release,
        GroupId: not null
    };

    // One operation owns both stages. A collapse, navigation or cancellation
    // cannot let a late first-stage result start a second request for a new page.
    public Task ExpandAsync(bool refresh = false)
    {
        if (!CanLoad) return Task.CompletedTask;
        if (!refresh && Current is not null && (Digital is not null || !HasDigitalContext))
            return Task.CompletedTask;
        return Run(async (reference, token) =>
        {
            if (refresh || Current is null) await ReadCurrentAsync(reference, refresh, token);
            if (token.IsCancellationRequested || !HasDigitalContext || !refresh && Digital is not null)
                return;
            Message = "正在读取数字版入口…";
            NotifyReading(token);
            await ReadDigitalAsync(Current!.Snapshot, token);
        });
    }

    public Task LoadAsync(bool refresh = false) => !CanLoad
        ? Task.CompletedTask
        : Run((reference, token) => ReadCurrentAsync(reference, refresh, token));

    private async Task ReadCurrentAsync(MusicBrainzReference reference, bool refresh, CancellationToken token)
    {
        var result = await reader.LoadOutletsAsync(reference, refresh, token);
        if (token.IsCancellationRequested) return;
        if (!MusicOutlets.Valid(result.Snapshot) || result.Snapshot.Entity != reference)
            throw new InvalidDataException();
        if (Current?.Snapshot.GroupId != result.Snapshot.GroupId) Digital = null;
        Current = result;
        Message = result.Warning ?? (result.Snapshot.Links.Length == 0
            ? "MusicBrainz 暂未收录可核对的直达入口。"
            : "收听、购买及资料关系由 MusicBrainz 收录，当前可用性以平台为准。");
        NeedsAttention = result.Warning is not null;
        if (reference.Kind == MusicBrainzEntityKind.Release)
        {
            try
            {
                var values = await reader.ReadAppleChoicesAsync(reference, token);
                if (!token.IsCancellationRequested) Choices = values;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (!token.IsCancellationRequested)
                {
                    Message += " 已保存的商店页面暂时无法读取，原记录保留。";
                    NeedsAttention = true;
                }
            }
        }
    }

    public Task FindDigitalAsync() => !CanFindDigital
        ? Task.CompletedTask
        : Run((_, token) => ReadDigitalAsync(Current!.Snapshot, token));

    private async Task ReadDigitalAsync(MusicOutletSnapshot current, CancellationToken token)
    {
        var result = await reader.LoadDigitalOutletsAsync(current, token);
        if (token.IsCancellationRequested) return;
        if (result.Editions.Length > 2 || result.Editions.Any(x => !MusicOutlets.Valid(x.Snapshot)
            || !MusicOutlets.OtherDigitalRelease(current, x.Snapshot)))
            throw new InvalidDataException();
        Digital = result;
        Message = Current?.Warning ?? result.Warning ?? (result.Editions.Length == 0
            ? "未找到其他数字发行版入口。"
            : "以下属于同组的其他数字版本，没有更换当前发行版。");
        NeedsAttention = result.Editions.Length == 0 || Current?.Warning is not null;
    }

    public Task FindAppleAsync(string country, bool refresh = false)
    {
        if (!CanFindApple || !MusicOutlets.Country(country)) return Task.CompletedTask;
        return Run(async (reference, token) =>
        {
            var result = await reader.SearchAppleAsync(Current!.Snapshot, country, refresh, token);
            if (token.IsCancellationRequested) return;
            if (!result.IsValid || result.Query.Release != reference || result.Query.Country != country)
                throw new InvalidDataException();
            Apple = result;
            Message = result.Warning ?? (result.Candidates.Length == 0
                ? "未找到可核对的 iTunes 商店专辑页面；这不代表没有正版资源。"
                : "请核对专辑、音乐人和版本后保存商店页面；未核验 Apple Music 订阅可听。");
        });
    }

    private bool CanEditStore => CanLoad && Reference?.Kind == MusicBrainzEntityKind.Release;

    public Task SaveAppleAsync(AppleAlbumCandidate candidate)
    {
        if (!CanEditStore || Apple is not { } result || result.Query.Release != Reference
            || !result.Candidates.Contains(candidate))
            return Task.CompletedTask;
        return ChangeAppleChoiceAsync(candidate.Target, candidate);
    }

    public Task RemoveAppleAsync(MediaUserLink choice)
    {
        if (!CanEditStore || Choices?.Items.Contains(choice) != true) return Task.CompletedTask;
        return ChangeAppleChoiceAsync(choice.Target, null);
    }

    private Task ChangeAppleChoiceAsync(MediaIdentityReference target, AppleAlbumCandidate? candidate)
    {
        return Run(async (reference, token) =>
        {
            var saved = await reader.ChangeAppleChoiceAsync(reference, candidate, target, Choices?.Revision ?? 0, token);
            if (token.IsCancellationRequested) return;
            Choices = saved;
            Message = candidate is null
                ? "已移除商店页面，当前发行版及其他资料保持。"
                : "已保存这个 iTunes 商店页面；这是独立关联，未更换 MusicBrainz 发行版。";
        });
    }

    private Task Run(Func<MusicBrainzReference, CancellationToken, Task> action)
    {
        var reference = Reference!;
        return pendingPage.RunAsync(token =>
        {
            Message = "正在读取音乐入口…";
            NeedsAttention = false;
            NotifyReading(token);
            return action(reference, token);
        }, error =>
        {
            if (error is OperationCanceledException)
            {
                Message = "已取消读取，已有资料保持。";
                NeedsAttention = true;
            }
            else if (error is not null)
            {
                Message = error is MusicBrainzException or NotSupportedException
                    ? error.Message
                    : "入口或本地选择暂时无法处理，原资料与选择保持。请重试。";
                NeedsAttention = true;
            }
            Changed(null);
        }, handles: static error => error is MusicBrainzException or IOException or UnauthorizedAccessException or
            InvalidDataException or NotSupportedException);
    }

    public void Cancel()
    {
        if (!pendingPage.Cancel()) return;
        Message = "已取消读取，已有资料保持。";
        NeedsAttention = true;
        Changed(null);
    }

    public void Dispose()
    {
        pendingPage.Cancel(close: true);
        Reference = null;
    }
}
