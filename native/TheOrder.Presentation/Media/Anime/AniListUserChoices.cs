namespace TheOrder.Presentation;

public sealed partial class AniListDetailsViewModel
{
    public MediaUserLinks? UserLinks { get; private set; }
    public AniListReference? PendingReference { get; private set; }
    public bool CanAddRelated => CanEditBridge && Displayed is not null;
    public bool CanSavePending => CanEditBridge && PendingReference is not null && Displayed is null;
    public bool CanRestoreAutomatic => CanEditBridge && Match.Decisions?.HasOverrides() == true;

    public Task SavePendingAsync()
    {
        if (!CanSavePending) return Task.CompletedTask;
        return RunAsync(async token =>
        {
            var reference = PendingReference!;
            var target = new MediaIdentityReference(
                reference.MyAnimeList ? "MyAnimeList" : "AniList",
                reference.Kind == AniListMediaKind.Anime ? "Anime" : "Manga",
                reference.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await SaveUserLinkAsync(target, MediaUserLinkState.Pending, reference.Url, "", token);
            State = AniListDetailState.Choosing;
            Message = "已保存待核验选择。取得资料后仍需你确认，不会自动合并。";
        });
    }

    public Task AddRelatedAsync(string note = "")
    {
        if (!CanAddRelated) return Task.CompletedTask;
        return RunAsync(async token =>
        {
            var media = Displayed!.Details.Media;
            await SaveUserLinkAsync(MediaIdentityDecisionRules.Target(media), MediaUserLinkState.Related,
                media.Title, media.Format, token, note);
            Select(Selection.Related);
            SelectionReason = "相关作品 · 用户添加（独立条目）";
            Message = "已添加相关作品；原条目与此作品的身份及资料分别保留。";
        });
    }

    private async Task SaveUserLinkAsync(MediaIdentityReference target, MediaUserLinkState state,
        string title, string format, CancellationToken token, string note = "")
    {
        var context = MediaIdentityContext.From(Source!);
        var link = new MediaUserLink(context, target, state, title, format, "RELATED", note, DateTimeOffset.UtcNow);
        var saved = await reader.ChangeUserLinkAsync(context, link, target, UserLinks?.Revision ?? 0, token);
        token.ThrowIfCancellationRequested();
        UserLinks = saved;
    }

    public Task UnlinkAsync() => RelatedSelection && Media is { } media
        ? RemoveUserLinkAsync(MediaIdentityDecisionRules.Target(media))
        : CanRemoveDisplayed ? RejectAsync() : RevokeAsync();

    public Task RemoveUserLinkAsync(MediaIdentityReference target)
    {
        if (!CanLoad || Source is null) return Task.CompletedTask;
        return RunAsync(async token =>
        {
            var saved = await reader.ChangeUserLinkAsync(MediaIdentityContext.From(Source!), null, target,
                UserLinks?.Revision ?? 0, token);
            token.ThrowIfCancellationRequested();
            UserLinks = saved;
            if (Media is { } media && MediaIdentityDecisionRules.Target(media) == target && RelatedSelection)
            {
                Select(Selection.Preview);
                SelectionReason = "条目预览 · 尚未确认";
            }
            Message = "已移除这条用户关联，作品资料保留。";
        });
    }

    public Task OpenUserLinkAsync(MediaUserLink link)
    {
        if (!CanLoad || Source is null || UserLinks?.Items.Contains(link) != true) return Task.CompletedTask;
        return RunAsync(async token =>
        {
            var kind = link.Target.Resource == "Anime" ? AniListMediaKind.Anime : AniListMediaKind.Manga;
            var id = int.Parse(link.Target.Id, System.Globalization.CultureInfo.InvariantCulture);
            PendingReference = new(id, kind, link.Target.Provider == "MyAnimeList");
            if (PendingReference.MyAnimeList)
            {
                ClearDisplay();
                await MatchCoreAsync(PendingReference.Url, true, token);
                return;
            }
            var result = await reader.LoadAsync(id, kind, false, 1, token);
            token.ThrowIfCancellationRequested();
            Display(result, link.State == MediaUserLinkState.Related ? Selection.Related : Selection.Preview);
            SelectionReason = RelatedSelection ? "相关作品 · 用户添加（独立条目）" : "待核验选择 · 请确认对应或添加相关作品";
            Message = result.Warning ?? (RelatedSelection ? "相关作品独立展示，原条目资料保持。" : PreviewGuidance);
        });
    }

    public Task RestoreAutomaticAsync()
    {
        if (!CanRestoreAutomatic) return Task.CompletedTask;
        return RunAsync(async token =>
        {
            var saved = await reader.RestoreAutomaticAsync(MediaIdentityContext.From(Source!), Revision, token);
            token.ThrowIfCancellationRequested();
            ApplyDecisions(saved);
            ClearDisplay();
            await MatchCoreAsync(null, false, token);
            Message = "已撤销人工对应及排除决定，恢复原有自动选择规则。";
        });
    }
}
