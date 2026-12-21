namespace TheOrder.Presentation;

public sealed partial class MusicAlbumViewModel
{
    // The synthetic scrolling reader supplies an album without a personal link store.
    private readonly MediaUserLinkService? choices = music as MediaUserLinkService;

    public MediaUserLinks? UserLinks { get; private set; }
    public MusicBrainzReference? PendingReference { get; private set; }
    private bool CanEditLinks => CanLoad && Source is not null && choices is not null;
    public bool CanAddRelated => CanEditLinks && Preview is not null;
    public bool CanSavePending => CanEditLinks && PendingReference is not null && Preview is null;
    public bool CanRestoreAutomatic => CanEditLinks && Match?.Decisions?.HasOverrides() == true;

    public Task SavePendingAsync()
    {
        if (!CanSavePending) return Task.CompletedTask;
        return Request(async token =>
        {
            var reference = PendingReference!;
            string kind = reference.Kind == MusicBrainzEntityKind.Release ? "Release" : "ReleaseGroup";
            var target = new MediaIdentityReference("MusicBrainz", kind, reference.Id);
            await SaveUserLinkAsync(new(MediaIdentityContext.From(Source!), target, MediaUserLinkState.Pending,
                reference.Url, "", "RELATED", "", DateTimeOffset.UtcNow), token);
            if (token.IsCancellationRequested) return;
            State = MusicAlbumState.Choosing;
            Message = "已保存待核验选择；重试取得资料后仍需明确确认。";
        });
    }

    public Task AddRelatedAsync()
    {
        if (!CanAddRelated) return Task.CompletedTask;
        return Request(async token =>
        {
            var selected = Preview!;
            var release = selected.Album.Release;
            var sameGroup = Album?.Album.Release is { } prior && prior.Id != release.Id &&
                prior.ReleaseGroupId == release.ReleaseGroupId;
            await SaveUserLinkAsync(new(MediaIdentityContext.From(Source!), MediaIdentityDecisionRules.Target(release.Id),
                MediaUserLinkState.Related,
                release.Title, "Release", sameGroup ? "OTHER_EDITION" : "RELATED", "", DateTimeOffset.UtcNow), token);
            if (token.IsCancellationRequested) return;
            Select(selected, Origin.Related);
            Message = "已保存相关发行版，原来的发行版选择没有改变。";
        });
    }

    private async Task SaveUserLinkAsync(MediaUserLink value, CancellationToken token)
    {
        var saved = await choices!.ChangeUserLinkAsync(value.Source, value, value.Target,
            UserLinks?.Revision ?? 0, token);
        if (!token.IsCancellationRequested) UserLinks = saved;
    }

    public Task UnlinkAsync() => RelatedSelection && Displayed is { } selected
        ? RemoveUserLinkAsync(MediaIdentityDecisionRules.Target(selected.Album.Release.Id))
        : CanRemoveDisplayed ? RejectAsync() : RevokeAsync();

    public Task RemoveUserLinkAsync(MediaIdentityReference target)
    {
        if (!CanEditLinks) return Task.CompletedTask;
        return Request(async token =>
        {
            var saved = await choices!.ChangeUserLinkAsync(MediaIdentityContext.From(Source!), null,
                target, UserLinks?.Revision ?? 0, token);
            if (token.IsCancellationRequested) return;
            UserLinks = saved;
            if (target.Resource == "Release" && selection is { Origin: Origin.Related } related &&
                related.Result.Album.Release.Id == target.Id)
            {
                Preview ??= related.Result;
                selection = null;
                State = MusicAlbumState.Preview;
            }
            Message = "已移除相关发行版，作品资料保留。";
        });
    }

    public Task OpenUserLinkAsync(MediaUserLink link)
    {
        if (!CanLoad || Source is null || UserLinks?.Items.Contains(link) != true)
            return Task.CompletedTask;
        if (link.Target.Resource == "ReleaseGroup")
            return EditionsAsync(link.Target.Id, true, default);
        return Request(async token =>
        {
            State = MusicAlbumState.LoadingAlbum;
            PendingReference = new(MusicBrainzEntityKind.Release, link.Target.Id);
            NotifyAll();
            var result = await ReadReleaseAsync(link.Target.Id, false, token);
            token.ThrowIfCancellationRequested();
            if (link.State == MediaUserLinkState.Related)
                Select(result, Origin.Related);
            else
            {
                Preview = result;
                Match = new(new([result.Album.Release], 1, false, null, null), null, Match?.Decisions,
                    false, false, null);
                State = MusicAlbumState.Preview;
            }
            Message = result.Warning ?? "";
        });
    }

    public Task RestoreAutomaticAsync()
    {
        if (!CanRestoreAutomatic) return Task.CompletedTask;
        return Request(async token =>
        {
            var saved = await choices!.RestoreAutomaticAsync(MediaIdentityContext.From(Source!), Revision, token);
            if (token.IsCancellationRequested) return;
            ClearSelection();
            ApplyDecisions(saved);
            State = MusicAlbumState.Choosing;
            Message = "已恢复原有自动选择规则，可刷新重新匹配。";
        });
    }
}
